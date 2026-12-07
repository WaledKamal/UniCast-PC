using System;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace UniCastPC.Services;

/// <summary>
/// Captures Windows system audio directly via native Core Audio WASAPI Loopback
/// (zero third-party drivers required) and feeds continuous wall-clock-paced PCM
/// into a Named Pipe consumed by FFmpeg so A/V timestamps never stall or drift.
/// </summary>
public sealed class WasapiLoopbackCapturer : IDisposable
{
    public string PipeName { get; }
    public string FullPipePath => $@"\\.\pipe\{PipeName}";
    public int SampleRate { get; private set; } = 48000;
    public int Channels { get; private set; } = 2;
    public string FfmpegInputFormat { get; private set; } = "f32le";
    public bool IsAvailable { get; private set; }

    private CancellationTokenSource? _cts;
    private Task? _pumpTask;
    private NamedPipeServerStream? _pipeServer;
    private bool _disposed;

    public WasapiLoopbackCapturer()
    {
        PipeName = $"unicastpc_audio_{Guid.NewGuid():N}";
        ProbeDefaultAudioFormat();
    }

    private void ProbeDefaultAudioFormat()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IntPtr formatPtr = IntPtr.Zero;

        try
        {
            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator)!;
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
            int hr = enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device);
            if (hr != 0 || device == null)
            {
                IsAvailable = false;
                return;
            }

            Guid iidAudioClient = typeof(IAudioClient).GUID;
            hr = device.Activate(ref iidAudioClient, 0x17, IntPtr.Zero, out object clientObj);
            if (hr != 0 || clientObj is not IAudioClient ac)
            {
                IsAvailable = false;
                return;
            }
            client = ac;

            hr = client.GetMixFormat(out formatPtr);
            if (hr != 0 || formatPtr == IntPtr.Zero)
            {
                IsAvailable = false;
                return;
            }

            var wf = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);
            SampleRate = (int)wf.nSamplesPerSec;
            Channels = wf.nChannels;
            FfmpegInputFormat = ResolveFfmpegPcmFormat(formatPtr, wf);
            IsAvailable = SampleRate > 0 && Channels > 0;
        }
        catch
        {
            IsAvailable = false;
        }
        finally
        {
            if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
            ReleaseCom(client);
            ReleaseCom(device);
            ReleaseCom(enumerator);
        }
    }

    public void Start()
    {
        if (!IsAvailable || _pumpTask != null) return;

        _cts = new CancellationTokenSource();
        _pipeServer = new NamedPipeServerStream(
            PipeName,
            PipeDirection.Out,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            65536);

        var ct = _cts.Token;
        _pumpTask = Task.Factory.StartNew(
            () => RunCaptureThread(ct),
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void RunCaptureThread(CancellationToken ct)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? captureClientAudio = null;
        IAudioCaptureClient? captureClient = null;
        IAudioClient? silenceRenderAudio = null;
        IAudioRenderClient? silenceRenderClient = null;
        IntPtr formatPtr = IntPtr.Zero;

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            _pipeServer!.WaitForConnectionAsync(connectCts.Token).GetAwaiter().GetResult();

            var type = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator)!;
            enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(type)!;
            if (enumerator.GetDefaultAudioEndpoint(0, 0, out device) != 0 || device == null)
            {
                return;
            }

            Guid iidAudioClient = typeof(IAudioClient).GUID;
            if (device.Activate(ref iidAudioClient, 0x17, IntPtr.Zero, out object capObj) != 0 || capObj is not IAudioClient capAc)
            {
                return;
            }
            captureClientAudio = capAc;

            if (captureClientAudio.GetMixFormat(out formatPtr) != 0 || formatPtr == IntPtr.Zero)
            {
                return;
            }

            var wf = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);
            int blockAlign = wf.nBlockAlign;
            int sampleRate = (int)wf.nSamplesPerSec;

            // Silent render stream keeps Windows' audio engine clock running continuously
            // even during total desktop silence, preventing WASAPI loopback stalls.
            try
            {
                if (device.Activate(ref iidAudioClient, 0x17, IntPtr.Zero, out object renObj) == 0 && renObj is IAudioClient renAc)
                {
                    silenceRenderAudio = renAc;
                    if (silenceRenderAudio.Initialize(0 /* SHARED */, 0, 500000 /* 50ms */, 0, formatPtr, IntPtr.Zero) == 0)
                    {
                        Guid iidRenderClient = typeof(IAudioRenderClient).GUID;
                        if (silenceRenderAudio.GetService(ref iidRenderClient, out object rcObj) == 0 && rcObj is IAudioRenderClient rc)
                        {
                            silenceRenderClient = rc;
                            silenceRenderAudio.GetBufferSize(out uint renBufFrames);
                            if (silenceRenderClient.GetBuffer(renBufFrames, out _) == 0)
                            {
                                silenceRenderClient.ReleaseBuffer(renBufFrames, 0x2 /* SILENT */);
                            }
                            silenceRenderAudio.Start();
                        }
                    }
                }
            }
            catch { }

            const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
            const long hnsBufferDuration = 500000; // 50ms low-latency capture buffer
            if (captureClientAudio.Initialize(0 /* SHARED */, AUDCLNT_STREAMFLAGS_LOOPBACK, hnsBufferDuration, 0, formatPtr, IntPtr.Zero) != 0)
            {
                return;
            }

            Guid iidCaptureClient = typeof(IAudioCaptureClient).GUID;
            if (captureClientAudio.GetService(ref iidCaptureClient, out object ccObj) != 0 || ccObj is not IAudioCaptureClient cc)
            {
                return;
            }
            captureClient = cc;

            if (captureClientAudio.Start() != 0)
            {
                return;
            }

            byte[] transferBuf = new byte[Math.Max(16384, blockAlign * (sampleRate / 10))];
            byte[] silentChunk = new byte[blockAlign * Math.Max(1, sampleRate / 100)]; // exact 10ms silence chunk
            var wallClock = Stopwatch.StartNew();
            long totalFramesSent = 0;

            while (!ct.IsCancellationRequested && _pipeServer!.IsConnected)
            {
                if (silenceRenderAudio != null && silenceRenderClient != null)
                {
                    try
                    {
                        if (silenceRenderAudio.GetBufferSize(out uint totalFrames) == 0 &&
                            silenceRenderAudio.GetCurrentPadding(out uint padFrames) == 0)
                        {
                            uint avail = totalFrames > padFrames ? totalFrames - padFrames : 0;
                            if (avail > 0 && silenceRenderClient.GetBuffer(avail, out _) == 0)
                            {
                                silenceRenderClient.ReleaseBuffer(avail, 0x2);
                            }
                        }
                    }
                    catch { }
                }

                bool wroteReal = false;
                while (!ct.IsCancellationRequested)
                {
                    int hr = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hr != 0 || packetFrames == 0) break;

                    hr = captureClient.GetBuffer(out IntPtr dataPtr, out uint framesToRead, out uint flags, out _, out _);
                    if (hr != 0) break;

                    try
                    {
                        int byteCount = checked((int)framesToRead * blockAlign);
                        if (byteCount > 0)
                        {
                            if (transferBuf.Length < byteCount)
                            {
                                transferBuf = new byte[byteCount];
                            }

                            bool isSilent = (flags & 0x2) != 0 || dataPtr == IntPtr.Zero;
                            if (isSilent)
                            {
                                Array.Clear(transferBuf, 0, byteCount);
                            }
                            else
                            {
                                Marshal.Copy(dataPtr, transferBuf, 0, byteCount);
                            }

                            _pipeServer.Write(transferBuf, 0, byteCount);
                            totalFramesSent += framesToRead;
                            wroteReal = true;
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(framesToRead);
                    }
                }

                // Wall-clock guard: if WASAPI lags behind wall time by >30ms (e.g. endpoint reset),
                // inject exact silence frames so FFmpeg's audio input clock stays locked to CFR video.
                if (!wroteReal)
                {
                    long expectedFrames = (long)(wallClock.Elapsed.TotalSeconds * sampleRate);
                    if (expectedFrames - totalFramesSent >= sampleRate / 33) // >= ~30ms behind
                    {
                        _pipeServer.Write(silentChunk, 0, silentChunk.Length);
                        totalFramesSent += silentChunk.Length / blockAlign;
                    }
                }

                Thread.Sleep(8);
            }
        }
        catch
        {
            // Pipe closed cleanly on stop
        }
        finally
        {
            try { captureClientAudio?.Stop(); } catch { }
            try { silenceRenderAudio?.Stop(); } catch { }
            if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
            ReleaseCom(captureClient);
            ReleaseCom(captureClientAudio);
            ReleaseCom(silenceRenderClient);
            ReleaseCom(silenceRenderAudio);
            ReleaseCom(device);
            ReleaseCom(enumerator);
        }
    }

    private static string ResolveFfmpegPcmFormat(IntPtr formatPtr, WAVEFORMATEX wf)
    {
        if (wf.wFormatTag == 3) return "f32le";
        if (wf.wFormatTag == 1)
        {
            return wf.wBitsPerSample switch
            {
                16 => "s16le",
                24 => "s24le",
                32 => "s32le",
                _ => "s16le"
            };
        }
        if (wf.wFormatTag == 0xFFFE && wf.cbSize >= 22)
        {
            Guid subFormat = Marshal.PtrToStructure<Guid>(IntPtr.Add(formatPtr, 24));
            if (subFormat == SubFormatIeeeFloat) return "f32le";
            if (subFormat == SubFormatPcm)
            {
                return wf.wBitsPerSample switch
                {
                    16 => "s16le",
                    24 => "s24le",
                    32 => "s32le",
                    _ => "s16le"
                };
            }
        }
        return "f32le";
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _pipeServer?.Dispose(); } catch { }
        try { _pumpTask?.Wait(500); } catch { }
        try { _cts?.Dispose(); } catch { }
    }

    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid SubFormatPcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubFormatIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }
}
