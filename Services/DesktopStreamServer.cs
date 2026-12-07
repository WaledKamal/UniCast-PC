using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UniCastPC.Models;

namespace UniCastPC.Services;

public enum VideoEncoderKind
{
    Nvenc,
    Amf,
    Qsv,
    SoftwareX264
}

public sealed record EncoderProbeResult(
    VideoEncoderKind Kind,
    string CodecName,
    string DisplayName,
    bool IsHardware
);

/// <summary>
/// Ultra-low-latency desktop & WASAPI system audio streamer for Smart TVs (Google Cast Default Media Receiver).
/// Features:
/// - Auto-probed hardware H.264 encoder (NVENC / AMF / QuickSync) with automatic libx264 low-CPU fallback
/// - Strict VBV rate control & CFR/async audio clock sync to prevent decoder freezes on 2.4GHz Wi-Fi
/// - 200ms fragmented MP4 with a drop-frame keyframe-aware ring buffer (drops stale fragments >400ms lag)
/// </summary>
public sealed class DesktopStreamServer : IAsyncDisposable
{
    private const int RingCapacity = 16;
    private const int MaxLagFragmentsBeforeDrop = 2; // >400ms at 200ms fragments -> jump directly to latest keyframe

    private static EncoderProbeResult? _cachedEncoderProbe;
    private static readonly SemaphoreSlim ProbeLock = new(1, 1);

    public string StreamUrl { get; private set; } = string.Empty;
    public string ContentType => "video/mp4";
    public string CaptureBackend { get; private set; } = "DXGI (ddagrab)";
    public string ActiveEncoderName { get; private set; } = "x264 Low-Latency";
    public bool AudioEnabled { get; private set; }
    public bool IsRunning { get; private set; }
    public long DroppedFragmentCount => Interlocked.Read(ref _droppedFragmentCount);

    private TcpListener? _listener;
    private Process? _ffmpegProcess;
    private WasapiLoopbackCapturer? _audioCapturer;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _muxReadTask;

    private readonly object _ringLock = new();
    private byte[]? _initSegment;
    private readonly Mp4Fragment?[] _ring = new Mp4Fragment?[RingCapacity];
    private long _headSeq;
    private long _latestKeyframeSeq;
    private long _droppedFragmentCount;
    private TaskCompletionSource<bool> _fragmentNotify = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _initReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _lastFfmpegError = string.Empty;

    private sealed record Mp4Fragment(long Sequence, byte[] Bytes, bool IsKeyframe);

    public static string? ResolveFfmpegPath()
    {
        string sideBySide = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(sideBySide)) return sideBySide;

        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string wingetLink = Path.Combine(localApp, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        if (File.Exists(wingetLink)) return wingetLink;

        try
        {
            string pkgRoot = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(pkgRoot))
            {
                foreach (string dir in Directory.EnumerateDirectories(pkgRoot, "*FFmpeg*"))
                {
                    string? found = Directory.EnumerateFiles(dir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }
        }
        catch { }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string entry in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(entry.Trim(), "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }

        string[] common =
        {
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
            @"C:\ProgramData\chocolatey\bin\ffmpeg.exe"
        };
        return common.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Auto-probes GPU hardware H.264 encoders (NVENC, AMF, Intel QuickSync) using a tiny 150ms synthetic test frame,
    /// falling back cleanly to low-CPU libx264 on older/WDDM 1.3 integrated GPUs.
    /// </summary>
    public static async Task<EncoderProbeResult> ProbeBestEncoderAsync(CancellationToken cancellationToken = default)
    {
        if (_cachedEncoderProbe != null) return _cachedEncoderProbe;

        await ProbeLock.WaitAsync(cancellationToken);
        try
        {
            if (_cachedEncoderProbe != null) return _cachedEncoderProbe;

            string? ffmpeg = ResolveFfmpegPath();
            if (string.IsNullOrWhiteSpace(ffmpeg))
            {
                return new EncoderProbeResult(VideoEncoderKind.SoftwareX264, "libx264", "CPU x264 (FFmpeg missing)", false);
            }

            var candidates = new (VideoEncoderKind Kind, string Codec, string Label, string Args)[]
            {
                (VideoEncoderKind.Nvenc, "h264_nvenc", "NVIDIA NVENC (Hardware)",
                    "-c:v h264_nvenc -preset p1 -tune ull -zerolatency 1 -pix_fmt yuv420p"),
                (VideoEncoderKind.Amf, "h264_amf", "AMD AMF (Hardware)",
                    "-c:v h264_amf -usage ultralowlatency -pix_fmt yuv420p"),
                (VideoEncoderKind.Qsv, "h264_qsv", "Intel QuickSync (Hardware)",
                    "-c:v h264_qsv -preset veryfast -pix_fmt nv12")
            };

            foreach (var c in candidates)
            {
                if (await TestEncoderWorksAsync(ffmpeg, c.Args, cancellationToken))
                {
                    _cachedEncoderProbe = new EncoderProbeResult(c.Kind, c.Codec, c.Label, true);
                    return _cachedEncoderProbe;
                }
            }

            _cachedEncoderProbe = new EncoderProbeResult(
                VideoEncoderKind.SoftwareX264,
                "libx264",
                "x264 Ultrafast (Low-CPU 2-Thread Fallback)",
                false);
            return _cachedEncoderProbe;
        }
        finally
        {
            ProbeLock.Release();
        }
    }

    private static async Task<bool> TestEncoderWorksAsync(string ffmpegPath, string encoderArgs, CancellationToken ct)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=320x180:r=30:d=0.15 {encoderArgs} -f null -",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                }
            };
            proc.Start();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(2500));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
                return proc.ExitCode == 0;
            }
            catch
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public async Task StartAsync(string localBindIp, AppConfig config, CancellationToken cancellationToken)
    {
        string? ffmpegPath = ResolveFfmpegPath();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            throw new InvalidOperationException("FFmpeg was not found. Open Setup Wizard or install FFmpeg (winget install Gyan.FFmpeg.Essentials).");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Server.NoDelay = true;
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        StreamUrl = $"http://{localBindIp}:{port}/stream.mp4";
        _acceptTask = Task.Run(() => AcceptHttpClientsLoopAsync(_cts.Token));

        var bestEncoder = await ProbeBestEncoderAsync(_cts.Token);

        // Build clean ordered fallback pipeline:
        // 1. Best probed encoder + DXGI ddagrab
        // 2. If HW encoder failed -> libx264 + DXGI ddagrab
        // 3. Best probed encoder (or libx264) + GDI gdigrab
        var attempts = new System.Collections.Generic.List<(bool UseDda, EncoderProbeResult Encoder)>
        {
            (true, bestEncoder)
        };
        if (bestEncoder.IsHardware)
        {
            var swFallback = new EncoderProbeResult(VideoEncoderKind.SoftwareX264, "libx264", "x264 Ultrafast (Fallback)", false);
            attempts.Add((true, swFallback));
            attempts.Add((false, bestEncoder));
            attempts.Add((false, swFallback));
        }
        else
        {
            attempts.Add((false, bestEncoder));
        }

        bool started = false;
        foreach (var (useDda, enc) in attempts)
        {
            if (_cts.IsCancellationRequested) break;
            CleanupFfmpegOnly();
            started = await TryStartFfmpegPipelineAsync(ffmpegPath, useDda, enc, config, _cts.Token);
            if (started) break;
        }

        if (!started)
        {
            string detail = string.IsNullOrWhiteSpace(_lastFfmpegError)
                ? "FFmpeg failed to start screen capture."
                : $"Screen capture failed: {_lastFfmpegError}";
            throw new InvalidOperationException(detail);
        }

        IsRunning = true;
    }

    private async Task<bool> TryStartFfmpegPipelineAsync(
        string ffmpegPath,
        bool useDdagrab,
        EncoderProbeResult encoder,
        AppConfig config,
        CancellationToken ct)
    {
        CaptureBackend = useDdagrab ? "DXGI (ddagrab)" : "GDI (gdigrab)";
        ActiveEncoderName = encoder.DisplayName;
        _lastFfmpegError = string.Empty;

        lock (_ringLock)
        {
            _initSegment = null;
            Array.Clear(_ring, 0, _ring.Length);
            _headSeq = 0;
            _latestKeyframeSeq = 0;
        }

        _audioCapturer = config.CaptureSystemAudio ? new WasapiLoopbackCapturer() : null;
        AudioEnabled = _audioCapturer?.IsAvailable == true;
        if (AudioEnabled)
        {
            _audioCapturer!.Start();
        }

        var spec = QualityPresets.Get(config.QualityPreset);
        int fps = spec.Fps;

        string videoInput = useDdagrab
            ? $"-f lavfi -i \"ddagrab=framerate={fps}:draw_mouse=1,hwdownload,format=bgra\""
            : $"-f gdigrab -framerate {fps} -draw_mouse 1 -i desktop";

        string audioInput = AudioEnabled
            ? $"-thread_queue_size 1024 -f {_audioCapturer!.FfmpegInputFormat} -ar {_audioCapturer.SampleRate} -ac {_audioCapturer.Channels} -i \"{_audioCapturer.FullPipePath}\""
            : "-f lavfi -i anullsrc=r=48000:cl=stereo";

        string pixFmt = encoder.Kind == VideoEncoderKind.Qsv ? "nv12" : "yuv420p";
        string scaleFilter =
            $"scale={spec.Width}:{spec.Height}:force_original_aspect_ratio=decrease:flags=fast_bilinear,scale=trunc(iw/2)*2:trunc(ih/2)*2,format={pixFmt}";

        string encoderFlags = encoder.Kind switch
        {
            VideoEncoderKind.Nvenc =>
                $"-c:v h264_nvenc -preset p1 -tune ull -zerolatency 1 -rc cbr -profile:v main -level 4.1 " +
                $"-b:v {spec.BitrateKbps}k -maxrate {spec.MaxRateKbps}k -bufsize {spec.BufSizeKbps}k -g 15 -bf 0",
            VideoEncoderKind.Amf =>
                $"-c:v h264_amf -usage ultralowlatency -rc cbr -profile:v main " +
                $"-b:v {spec.BitrateKbps}k -maxrate {spec.MaxRateKbps}k -bufsize {spec.BufSizeKbps}k -g 15 -bf 0",
            VideoEncoderKind.Qsv =>
                $"-c:v h264_qsv -preset veryfast -profile:v main " +
                $"-b:v {spec.BitrateKbps}k -maxrate {spec.MaxRateKbps}k -bufsize {spec.BufSizeKbps}k -g 15 -bf 0",
            _ =>
                $"-c:v libx264 -profile:v main -level 4.1 -preset ultrafast -tune zerolatency -threads 2 " +
                $"-b:v {spec.BitrateKbps}k -maxrate {spec.MaxRateKbps}k -bufsize {spec.BufSizeKbps}k " +
                $"-g 15 -keyint_min 15 -sc_threshold 0 -bf 0"
        };

        string args =
            $"-hide_banner -loglevel warning -fflags nobuffer+flush_packets+genpts -flags low_delay " +
            $"{videoInput} {audioInput} " +
            $"-map 0:v:0 -map 1:a:0 " +
            $"-fps_mode cfr -vf \"{scaleFilter}\" " +
            $"{encoderFlags} " +
            $"-af \"aresample=async=1:first_pts=0\" -c:a aac -b:a 96k -ac 2 -ar 48000 " +
            $"-f mp4 -movflags frag_keyframe+empty_moov+default_base_moof+omit_tfhd_offset " +
            $"-frag_duration 200000 -min_frag_duration 200000 -flush_packets 1 pipe:1";

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };

        _ffmpegProcess = Process.Start(psi);
        if (_ffmpegProcess == null) return false;

        _ = Task.Run(async () =>
        {
            try
            {
                while (_ffmpegProcess != null && !_ffmpegProcess.HasExited)
                {
                    string? line = await _ffmpegProcess.StandardError.ReadLineAsync();
                    if (line == null) break;
                    if (!string.IsNullOrWhiteSpace(line)) _lastFfmpegError = line.Trim();
                }
            }
            catch { }
        });

        var localInitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _muxReadTask = Task.Run(() => ReadMp4BoxesLoopAsync(_ffmpegProcess.StandardOutput.BaseStream, localInitTcs, ct));

        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waitCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var completed = await Task.WhenAny(localInitTcs.Task, Task.Delay(Timeout.Infinite, waitCts.Token));
            if (completed == localInitTcs.Task && await localInitTcs.Task)
            {
                _initReadyTcs.TrySetResult(true);
                return true;
            }
        }
        catch { }

        return false;
    }

    private async Task ReadMp4BoxesLoopAsync(
        Stream stdout,
        TaskCompletionSource<bool> initSignal,
        CancellationToken ct)
    {
        var initAccum = new MemoryStream();
        byte[]? pendingMoof = null;
        byte[] headerBuf = new byte[8];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stdout, headerBuf, 8, ct)) break;

                uint size32 = (uint)((headerBuf[0] << 24) | (headerBuf[1] << 16) | (headerBuf[2] << 8) | headerBuf[3]);
                string boxType = Encoding.ASCII.GetString(headerBuf, 4, 4);

                long boxSize = size32;
                int headerLen = 8;
                byte[]? extSizeBuf = null;

                if (size32 == 1)
                {
                    extSizeBuf = new byte[8];
                    if (!await ReadExactAsync(stdout, extSizeBuf, 8, ct)) break;
                    boxSize = 0;
                    for (int i = 0; i < 8; i++) boxSize = (boxSize << 8) | extSizeBuf[i];
                    headerLen = 16;
                }

                if (boxSize < headerLen || boxSize > 32 * 1024 * 1024) break;

                byte[] box = new byte[boxSize];
                Buffer.BlockCopy(headerBuf, 0, box, 0, 8);
                if (extSizeBuf != null) Buffer.BlockCopy(extSizeBuf, 0, box, 8, 8);

                int payloadLen = (int)(boxSize - headerLen);
                if (payloadLen > 0 && !await ReadExactAsync(stdout, box, headerLen, payloadLen, ct)) break;

                if (_initSegment == null)
                {
                    if (boxType is "ftyp" or "moov" or "free")
                    {
                        initAccum.Write(box, 0, box.Length);
                        if (boxType == "moov")
                        {
                            lock (_ringLock)
                            {
                                _initSegment = initAccum.ToArray();
                            }
                            initSignal.TrySetResult(true);
                        }
                        continue;
                    }
                }

                if (boxType == "moof")
                {
                    pendingMoof = box;
                }
                else if (boxType == "mdat" && pendingMoof != null)
                {
                    bool isKeyframe = FragmentContainsVideoKeyframe(pendingMoof, box);
                    byte[] fragmentBytes = new byte[pendingMoof.Length + box.Length];
                    Buffer.BlockCopy(pendingMoof, 0, fragmentBytes, 0, pendingMoof.Length);
                    Buffer.BlockCopy(box, 0, fragmentBytes, pendingMoof.Length, box.Length);
                    pendingMoof = null;

                    PushFragmentToRing(fragmentBytes, isKeyframe);
                }
            }
        }
        catch { }
        finally
        {
            initSignal.TrySetResult(false);
            SignalRingWaiters();
        }
    }

    private void PushFragmentToRing(byte[] fragmentBytes, bool isKeyframe)
    {
        TaskCompletionSource<bool> toComplete;
        lock (_ringLock)
        {
            long seq = ++_headSeq;
            // Always treat fragment #1 as a valid start point as well
            bool effectiveKeyframe = isKeyframe || seq == 1;
            _ring[seq % RingCapacity] = new Mp4Fragment(seq, fragmentBytes, effectiveKeyframe);
            if (effectiveKeyframe)
            {
                _latestKeyframeSeq = seq;
            }

            toComplete = _fragmentNotify;
            _fragmentNotify = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        toComplete.TrySetResult(true);
    }

    private void SignalRingWaiters()
    {
        TaskCompletionSource<bool> toComplete;
        lock (_ringLock)
        {
            toComplete = _fragmentNotify;
            _fragmentNotify = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        toComplete.TrySetResult(false);
    }

    /// <summary>
    /// Detects whether an ISO-BMFF moof+mdat fragment starts with a video IDR keyframe.
    /// Checks moof/traf/trun sync sample flags and AVCC NAL unit types inside mdat (NAL type 5 = IDR).
    /// </summary>
    private static bool FragmentContainsVideoKeyframe(byte[] moof, byte[] mdat)
    {
        // Fast check 1: scan mdat AVCC 4-byte length-prefixed H.264 NAL units for IDR slice (type 5) or SPS (type 7)
        int pos = 8;
        int scannedNalus = 0;
        while (pos + 5 <= mdat.Length && scannedNalus < 12)
        {
            int naluLen = (mdat[pos] << 24) | (mdat[pos + 1] << 16) | (mdat[pos + 2] << 8) | mdat[pos + 3];
            if (naluLen <= 0 || pos + 4 + naluLen > mdat.Length) break;
            int nalType = mdat[pos + 4] & 0x1F;
            if (nalType == 5 || nalType == 7) return true; // IDR Slice or SPS
            pos += 4 + naluLen;
            scannedNalus++;
        }

        // Fast check 2: inspect moof -> traf (track 1) -> trun first_sample_flags
        int mpos = 8;
        while (mpos + 8 <= moof.Length)
        {
            int sz = (moof[mpos] << 24) | (moof[mpos + 1] << 16) | (moof[mpos + 2] << 8) | moof[mpos + 3];
            if (sz < 8 || mpos + sz > moof.Length) break;
            if (moof[mpos + 4] == 't' && moof[mpos + 5] == 'r' && moof[mpos + 6] == 'a' && moof[mpos + 7] == 'f')
            {
                if (TrafIndicatesVideoSync(moof, mpos + 8, mpos + sz)) return true;
            }
            mpos += sz;
        }

        return false;
    }

    private static bool TrafIndicatesVideoSync(byte[] buf, int start, int end)
    {
        uint trackId = 0;
        bool hasTrunSync = false;
        int pos = start;

        while (pos + 8 <= end)
        {
            int sz = (buf[pos] << 24) | (buf[pos + 1] << 16) | (buf[pos + 2] << 8) | buf[pos + 3];
            if (sz < 8 || pos + sz > end) break;
            string type = Encoding.ASCII.GetString(buf, pos + 4, 4);

            if (type == "tfhd" && sz >= 16)
            {
                trackId = (uint)((buf[pos + 12] << 24) | (buf[pos + 13] << 16) | (buf[pos + 14] << 8) | buf[pos + 15]);
            }
            else if (type == "trun" && sz >= 20)
            {
                uint trFlags = (uint)((buf[pos + 9] << 16) | (buf[pos + 10] << 8) | buf[pos + 11]);
                int cursor = pos + 16; // after version(1)+flags(3)+sample_count(4)
                if ((trFlags & 0x000001) != 0) cursor += 4; // data_offset
                if ((trFlags & 0x000004) != 0 && cursor + 4 <= pos + sz) // first_sample_flags
                {
                    uint sampleFlags = (uint)((buf[cursor] << 24) | (buf[cursor + 1] << 16) | (buf[cursor + 2] << 8) | buf[cursor + 3]);
                    bool isNonSync = (sampleFlags & 0x00010000) != 0;
                    if (!isNonSync) hasTrunSync = true;
                }
            }
            pos += sz;
        }

        return trackId == 1 && hasTrunSync;
    }

    private async Task AcceptHttpClientsLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleHttpClientAsync(client, ct), ct);
            }
        }
        catch { }
    }

    private async Task HandleHttpClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            client.SendTimeout = 4000;
            using var stream = client.GetStream();

            byte[] reqBuf = new byte[4096];
            using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hdrCts.CancelAfter(TimeSpan.FromSeconds(5));
            int n = await stream.ReadAsync(reqBuf, hdrCts.Token);
            if (n <= 0) return;

            string reqText = Encoding.ASCII.GetString(reqBuf, 0, n);
            string firstLine = reqText.Split("\r\n", 2)[0];
            string method = firstLine.Split(' ', 3)[0].ToUpperInvariant();

            if (method == "OPTIONS")
            {
                byte[] optResp = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 204 No Content\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n" +
                    "Access-Control-Allow-Headers: Range, Content-Type\r\n" +
                    "Connection: close\r\n\r\n");
                await stream.WriteAsync(optResp, ct);
                return;
            }

            byte[] okHeaders = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: video/mp4\r\n" +
                "Accept-Ranges: none\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n" +
                "Access-Control-Allow-Headers: Range, Content-Type\r\n" +
                "Cache-Control: no-cache, no-store, must-revalidate\r\n" +
                "Connection: close\r\n\r\n");
            await stream.WriteAsync(okHeaders, ct);
            await stream.FlushAsync(ct);

            if (method == "HEAD") return;

            if (_initSegment == null)
            {
                await _initReadyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            byte[]? initCopy;
            long nextSeq;
            lock (_ringLock)
            {
                initCopy = _initSegment;
                // Jump cleanly onto the latest keyframe fragment so decoding starts immediately
                nextSeq = _latestKeyframeSeq > 0 ? _latestKeyframeSeq : (_headSeq > 0 ? _headSeq : 1);
            }

            if (initCopy == null) return;

            await stream.WriteAsync(initCopy, ct);
            await stream.FlushAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                Mp4Fragment? fragToSend = null;
                Task<bool>? waitTask = null;

                lock (_ringLock)
                {
                    if (_headSeq >= nextSeq)
                    {
                        long lag = _headSeq - nextSeq;

                        // ZERO-BACKLOG DROP-FRAME RING BUFFER:
                        // If TV lags behind live edge by >2 fragments (>400ms), drop intermediate fragments
                        // and jump directly to the latest keyframe (moof+mdat) so delay never accumulates.
                        if (lag > MaxLagFragmentsBeforeDrop)
                        {
                            if (_latestKeyframeSeq > nextSeq)
                            {
                                long dropped = _latestKeyframeSeq - nextSeq;
                                Interlocked.Add(ref _droppedFragmentCount, dropped);
                                nextSeq = _latestKeyframeSeq;
                            }
                            else
                            {
                                // Wait briefly for the next keyframe (~<=500ms) instead of pushing stale P-frames
                                long skipped = _headSeq - nextSeq + 1;
                                Interlocked.Add(ref _droppedFragmentCount, skipped);
                                nextSeq = _headSeq + 1;
                                waitTask = _fragmentNotify.Task;
                            }
                        }

                        if (waitTask == null)
                        {
                            var slot = _ring[nextSeq % RingCapacity];
                            if (slot != null && slot.Sequence == nextSeq)
                            {
                                fragToSend = slot;
                                nextSeq++;
                            }
                            else
                            {
                                // Slot overwritten due to heavy stall -> snap cleanly to latest keyframe
                                nextSeq = _latestKeyframeSeq > 0 ? _latestKeyframeSeq : _headSeq;
                                var kfSlot = _ring[nextSeq % RingCapacity];
                                if (kfSlot != null && kfSlot.Sequence == nextSeq)
                                {
                                    fragToSend = kfSlot;
                                    nextSeq++;
                                }
                                else
                                {
                                    waitTask = _fragmentNotify.Task;
                                }
                            }
                        }
                    }
                    else
                    {
                        waitTask = _fragmentNotify.Task;
                    }
                }

                if (fragToSend != null)
                {
                    await stream.WriteAsync(fragToSend.Bytes, ct);
                    await stream.FlushAsync(ct);
                }
                else if (waitTask != null)
                {
                    bool alive = await waitTask.WaitAsync(ct);
                    if (!alive) break;
                }
            }
        }
        catch
        {
            // TV closed probe or disconnected
        }
        finally
        {
            try { client.Dispose(); } catch { }
        }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct) =>
        await ReadExactAsync(s, buf, 0, count, ct);

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int offset, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(offset + read, count - read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private void CleanupFfmpegOnly()
    {
        try
        {
            if (_ffmpegProcess != null && !_ffmpegProcess.HasExited)
            {
                try { _ffmpegProcess.StandardInput.Write("q"); _ffmpegProcess.StandardInput.Flush(); } catch { }
                if (!_ffmpegProcess.WaitForExit(800)) _ffmpegProcess.Kill(entireProcessTree: true);
            }
        }
        catch { }

        try { _ffmpegProcess?.Dispose(); } catch { }
        _ffmpegProcess = null;

        try { _audioCapturer?.Dispose(); } catch { }
        _audioCapturer = null;
    }

    public async ValueTask DisposeAsync()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        SignalRingWaiters();
        CleanupFfmpegOnly();

        if (_muxReadTask != null) { try { await _muxReadTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { } }
        if (_acceptTask != null) { try { await _acceptTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { } }
        _cts?.Dispose();
    }
}
