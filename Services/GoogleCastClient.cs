using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UniCastPC.Services;

/// <summary>
/// Zero-dependency native Google Cast v2 client (TLS + Protobuf CastMessage on TCP port 8009).
/// Launches the TV's built-in Default Media Receiver (CC1AD845) and loads a live low-latency HTTP stream.
/// </summary>
public sealed class GoogleCastClient : IAsyncDisposable
{
    public const string DefaultMediaReceiverAppId = "CC1AD845";

    private const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    private const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    private const string NsMedia = "urn:x-cast:com.google.cast.media";

    private readonly string _senderId = $"unicast-{Guid.NewGuid():N}"[..16];
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pendingRequests = new();

    private TcpClient? _tcp;
    private SslStream? _ssl;
    private CancellationTokenSource? _sessionCts;
    private Task? _readerTask;
    private Task? _heartbeatTask;
    private int _nextRequestId;

    public string? ActiveSessionId { get; private set; }
    public string? ActiveTransportId { get; private set; }
    public string? ActiveAppId { get; private set; }
    public string? LastPlayerState { get; private set; }
    public bool IsConnected => _tcp?.Connected == true && _ssl != null && _sessionCts is { IsCancellationRequested: false };

    public event Action<string>? SessionEnded;
    public event Action<string>? PlayerStateChanged;

    public async Task ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        _tcp = new TcpClient { NoDelay = true };
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectCts.CancelAfter(TimeSpan.FromSeconds(6));
        await _tcp.ConnectAsync(host, port, connectCts.Token);

        _ssl = new SslStream(_tcp.GetStream(), false, (_, _, _, _) => true);
        await _ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, connectCts.Token);

        _sessionCts = new CancellationTokenSource();
        _readerTask = Task.Run(() => ReadLoopAsync(_sessionCts.Token));
        _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_sessionCts.Token));

        await SendJsonAsync("receiver-0", NsConnection, new { type = "CONNECT" }, cancellationToken);
    }

    public async Task<string> ProbeReceiverStatusAsync(CancellationToken cancellationToken)
    {
        var resp = await SendRequestAsync("receiver-0", NsReceiver, reqId => new
        {
            type = "GET_STATUS",
            requestId = reqId
        }, TimeSpan.FromSeconds(4), cancellationToken);

        if (resp.TryGetProperty("status", out var status))
        {
            if (status.TryGetProperty("applications", out var apps) && apps.ValueKind == JsonValueKind.Array && apps.GetArrayLength() > 0)
            {
                var first = apps[0];
                string appName = first.TryGetProperty("displayName", out var dn) ? (dn.GetString() ?? "") : "";
                string appId = first.TryGetProperty("appId", out var aid) ? (aid.GetString() ?? "") : "";
                return string.IsNullOrWhiteSpace(appName) ? $"Active ({appId})" : $"{appName} ({appId})";
            }
            return "Idle / Ready";
        }
        return "Connected";
    }

    public async Task LaunchAndLoadLiveStreamAsync(
        string streamUrl,
        string contentType,
        string displayTitle,
        CancellationToken cancellationToken)
    {
        var launchResp = await SendRequestAsync("receiver-0", NsReceiver, reqId => new
        {
            type = "LAUNCH",
            appId = DefaultMediaReceiverAppId,
            requestId = reqId
        }, TimeSpan.FromSeconds(15), cancellationToken);

        ParseReceiverApplications(launchResp);

        if (string.IsNullOrWhiteSpace(ActiveTransportId))
        {
            var waitUntil = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < waitUntil && string.IsNullOrWhiteSpace(ActiveTransportId))
            {
                await Task.Delay(300, cancellationToken);
                var statusResp = await SendRequestAsync("receiver-0", NsReceiver, reqId => new
                {
                    type = "GET_STATUS",
                    requestId = reqId
                }, TimeSpan.FromSeconds(4), cancellationToken);
                ParseReceiverApplications(statusResp);
            }
        }

        if (string.IsNullOrWhiteSpace(ActiveTransportId))
        {
            throw new InvalidOperationException("TV did not start the Default Media Receiver (CC1AD845).");
        }

        await SendJsonAsync(ActiveTransportId, NsConnection, new { type = "CONNECT" }, cancellationToken);

        var loadResp = await SendRequestAsync(ActiveTransportId, NsMedia, reqId => new
        {
            type = "LOAD",
            requestId = reqId,
            autoplay = true,
            currentTime = 0,
            media = new
            {
                contentId = streamUrl,
                streamType = "LIVE",
                contentType,
                metadata = new
                {
                    metadataType = 0,
                    title = displayTitle,
                    subtitle = "UniCast PC"
                }
            }
        }, TimeSpan.FromSeconds(18), cancellationToken);

        if (loadResp.TryGetProperty("type", out var tEl) &&
            string.Equals(tEl.GetString(), "LOAD_FAILED", StringComparison.OrdinalIgnoreCase))
        {
            string reason = loadResp.TryGetProperty("detailedErrorCode", out var codeEl)
                ? $"code {codeEl}"
                : "receiver rejected media stream";
            throw new InvalidOperationException($"TV could not load stream ({reason}).");
        }
    }

    public async Task StopReceiverAppAsync(CancellationToken cancellationToken)
    {
        if (!IsConnected) return;

        try
        {
            if (!string.IsNullOrWhiteSpace(ActiveSessionId))
            {
                await SendJsonAsync("receiver-0", NsReceiver, new
                {
                    type = "STOP",
                    sessionId = ActiveSessionId,
                    requestId = Interlocked.Increment(ref _nextRequestId)
                }, cancellationToken);
                await Task.Delay(220, cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(ActiveTransportId))
            {
                await SendJsonAsync(ActiveTransportId, NsConnection, new { type = "CLOSE" }, cancellationToken);
            }

            await SendJsonAsync("receiver-0", NsConnection, new { type = "CLOSE" }, cancellationToken);
        }
        catch { }
    }

    private async Task<JsonElement> SendRequestAsync(
        string destinationId,
        string ns,
        Func<int, object> payloadFactory,
        TimeSpan timeout,
        CancellationToken ct)
    {
        int reqId = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[reqId] = tcs;

        try
        {
            await SendJsonAsync(destinationId, ns, payloadFactory(reqId), ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            return await tcs.Task;
        }
        finally
        {
            _pendingRequests.TryRemove(reqId, out _);
        }
    }

    private async Task SendJsonAsync(string destinationId, string ns, object payload, CancellationToken ct)
    {
        if (_ssl == null) throw new InvalidOperationException("Cast socket is not connected.");
        string json = JsonSerializer.Serialize(payload);
        byte[] protoBytes = EncodeCastMessage(_senderId, destinationId, ns, json);
        byte[] frame = new byte[4 + protoBytes.Length];
        frame[0] = (byte)((protoBytes.Length >> 24) & 0xFF);
        frame[1] = (byte)((protoBytes.Length >> 16) & 0xFF);
        frame[2] = (byte)((protoBytes.Length >> 8) & 0xFF);
        frame[3] = (byte)(protoBytes.Length & 0xFF);
        Buffer.BlockCopy(protoBytes, 0, frame, 4, protoBytes.Length);

        await _sendLock.WaitAsync(ct);
        try
        {
            await _ssl.WriteAsync(frame, ct);
            await _ssl.FlushAsync(ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                if (!IsConnected) break;
                await SendJsonAsync("receiver-0", NsHeartbeat, new { type = "PING" }, ct);
            }
        }
        catch { }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        string endReason = "Connection closed";
        try
        {
            byte[] lenBuf = new byte[4];
            while (!ct.IsCancellationRequested && _ssl != null)
            {
                if (!await ReadExactAsync(_ssl, lenBuf, 4, ct))
                {
                    endReason = "TV closed Cast connection";
                    break;
                }

                int msgLen = (lenBuf[0] << 24) | (lenBuf[1] << 16) | (lenBuf[2] << 8) | lenBuf[3];
                if (msgLen <= 0 || msgLen > 4 * 1024 * 1024)
                {
                    endReason = "Invalid Cast frame length";
                    break;
                }

                byte[] payloadBuf = new byte[msgLen];
                if (!await ReadExactAsync(_ssl, payloadBuf, msgLen, ct))
                {
                    endReason = "TV disconnected";
                    break;
                }

                var msg = DecodeCastMessage(payloadBuf);
                if (msg.PayloadUtf8 != null)
                {
                    HandleIncomingMessage(msg.Namespace, msg.PayloadUtf8, ct);
                }
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { endReason = ex.Message; }

        foreach (var kv in _pendingRequests) kv.Value.TrySetCanceled();
        SessionEnded?.Invoke(endReason);
    }

    private void HandleIncomingMessage(string ns, string json, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement.Clone();
            string type = root.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";

            if (ns == NsHeartbeat && type == "PING")
            {
                _ = SendJsonAsync("receiver-0", NsHeartbeat, new { type = "PONG" }, ct);
                return;
            }

            if (ns == NsReceiver && type == "RECEIVER_STATUS")
            {
                string? prevApp = ActiveAppId;
                ParseReceiverApplications(root);
                if (prevApp == DefaultMediaReceiverAppId && ActiveAppId != DefaultMediaReceiverAppId)
                {
                    SessionEnded?.Invoke("Stopped on TV");
                }
            }

            if (ns == NsMedia && type == "MEDIA_STATUS")
            {
                if (root.TryGetProperty("status", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                {
                    var st = arr[0];
                    if (st.TryGetProperty("playerState", out var psEl))
                    {
                        string state = psEl.GetString() ?? "";
                        LastPlayerState = state;
                        PlayerStateChanged?.Invoke(state);
                    }
                }
            }

            if (root.TryGetProperty("requestId", out var reqEl) && reqEl.TryGetInt32(out int reqId) && reqId != 0)
            {
                if (_pendingRequests.TryRemove(reqId, out var tcs))
                {
                    tcs.TrySetResult(root);
                }
            }
        }
        catch { }
    }

    private void ParseReceiverApplications(JsonElement root)
    {
        if (!root.TryGetProperty("status", out var status)) return;

        if (!status.TryGetProperty("applications", out var apps) || apps.ValueKind != JsonValueKind.Array)
        {
            ActiveAppId = null;
            ActiveSessionId = null;
            ActiveTransportId = null;
            return;
        }

        foreach (var app in apps.EnumerateArray())
        {
            string appId = app.TryGetProperty("appId", out var aEl) ? (aEl.GetString() ?? "") : "";
            if (appId == DefaultMediaReceiverAppId)
            {
                ActiveAppId = appId;
                ActiveSessionId = app.TryGetProperty("sessionId", out var sEl) ? sEl.GetString() : null;
                ActiveTransportId = app.TryGetProperty("transportId", out var tEl) ? tEl.GetString() : null;
                return;
            }
        }

        ActiveAppId = null;
        ActiveSessionId = null;
        ActiveTransportId = null;
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static byte[] EncodeCastMessage(string sourceId, string destinationId, string ns, string payloadUtf8)
    {
        using var ms = new MemoryStream(256);
        WriteVarintField(ms, 1, 0);
        WriteStringField(ms, 2, sourceId);
        WriteStringField(ms, 3, destinationId);
        WriteStringField(ms, 4, ns);
        WriteVarintField(ms, 5, 0);
        WriteStringField(ms, 6, payloadUtf8);
        return ms.ToArray();
    }

    private static void WriteVarintField(Stream s, int fieldNumber, ulong value)
    {
        WriteVarint(s, (ulong)((fieldNumber << 3) | 0));
        WriteVarint(s, value);
    }

    private static void WriteStringField(Stream s, int fieldNumber, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        WriteVarint(s, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(s, (ulong)utf8.Length);
        s.Write(utf8, 0, utf8.Length);
    }

    private static void WriteVarint(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    private readonly record struct DecodedCastMessage(string SourceId, string DestinationId, string Namespace, string? PayloadUtf8);

    private static DecodedCastMessage DecodeCastMessage(byte[] data)
    {
        string source = "", dest = "", ns = "";
        string? payload = null;
        int pos = 0;

        while (pos < data.Length)
        {
            ulong tag = ReadVarint(data, ref pos);
            int field = (int)(tag >> 3);
            int wire = (int)(tag & 0x07);

            if (wire == 0) _ = ReadVarint(data, ref pos);
            else if (wire == 2)
            {
                int len = (int)ReadVarint(data, ref pos);
                if (len < 0 || pos + len > data.Length) break;
                string str = Encoding.UTF8.GetString(data, pos, len);
                pos += len;
                switch (field)
                {
                    case 2: source = str; break;
                    case 3: dest = str; break;
                    case 4: ns = str; break;
                    case 6: payload = str; break;
                }
            }
            else if (wire == 1) pos += 8;
            else if (wire == 5) pos += 4;
            else break;
        }

        return new DecodedCastMessage(source, dest, ns, payload);
    }

    private static ulong ReadVarint(byte[] data, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        try { _sessionCts?.Cancel(); } catch { }
        try { _ssl?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        if (_readerTask != null) { try { await _readerTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { } }
        if (_heartbeatTask != null) { try { await _heartbeatTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { } }
        _sessionCts?.Dispose();
        _sendLock.Dispose();
    }
}
