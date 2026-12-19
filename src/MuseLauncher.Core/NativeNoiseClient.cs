using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 原生 Noise 第二通道（Windows .NET 8 实现，与 Android NativeNoiseClient.java 协议字节级对齐）：
/// - wss /v1/noise + Noise_XX_25519_AESGCM_SHA256，首帧 payload 为 protobuf 0a 20 + 32 字节随机 nonce；
/// - 严格通过 ProxyTransportLease 走账号代理（Fail-Closed）；
/// - 后台接收循环严格校验 socket == this.ws，杜绝旧连接关闭误杀重连后的新会话；
/// - 流式下载直写目标 Stream（零整文件堆缓冲 + 实时进度 + 动态超时 + lock(p) 原子终态保护）。
/// </summary>
public sealed class NativeNoiseClient : IAsyncDisposable, IDisposable
{
    private const int ChunkBytes = 65489;
    private const int BodyChunkBytes = 48 * 1024;
    private const int FsWriteChunkBytes = 512 * 1024;
    private const int ServiceDaemon = 0;
    private const string DefaultAppId = "hatch-web";
    private const string DefaultAppVersion = "2";
    public const string OfficialNodeAppId = "1831149514895559";
    public const string OfficialNodeAppVersion = "6.20.0.0";

    private const long AssemblyTtlMs = 60_000L;
    private const int MaxAssemblies = 64;
    private const int StreamErrorSnippetLimit = 64 * 1024;
    private const long StreamIdleTimeoutMs = 60_000L;
    private const long StreamMaxTotalTimeoutMs = 30L * 60L * 1000L;

    public sealed class HttpResult
    {
        public int Status { get; set; }
        public byte[] Body { get; set; } = Array.Empty<byte>();
        public long BytesTransferred { get; set; }
        public string? Error { get; set; }
        public bool StreamReset { get; set; }
        public int ResetCode { get; set; }

        public bool Ok => Error == null && Status >= 200 && Status < 300;
        public string Text() => Encoding.UTF8.GetString(Body);
    }

    private sealed class Pending
    {
        public readonly TaskCompletionSource<HttpResult> Done =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HttpResult? Result;
        public readonly MemoryStream Body = new();
        public readonly Stream? StreamOut;
        public readonly JarvisFsClient.ProgressCallback? ProgressCallback;
        public readonly Action<byte[]>? EventChunkCallback;
        public readonly Action<string?>? EventEndCallback;
        public bool IsEventStream => EventChunkCallback != null;
        public bool EventEnded;
        public long ExpectedTotal;
        public long WrittenBytes;
        public long LastActivityAt = Environment.TickCount64;
        public bool GotResponse;
        public int Status;

        public Pending() : this(null, -1L, null, null, null) { }

        public Pending(Stream? streamOut, long expectedTotal, JarvisFsClient.ProgressCallback? progressCallback)
            : this(streamOut, expectedTotal, progressCallback, null, null) { }

        public Pending(
            Stream? streamOut,
            long expectedTotal,
            JarvisFsClient.ProgressCallback? progressCallback,
            Action<byte[]>? eventChunkCallback,
            Action<string?>? eventEndCallback)
        {
            StreamOut = streamOut;
            ExpectedTotal = expectedTotal;
            ProgressCallback = progressCallback;
            EventChunkCallback = eventChunkCallback;
            EventEndCallback = eventEndCallback;
        }
    }

    private sealed class Assembly
    {
        public int Total;
        public int TotalBytes;
        public readonly long CreatedAt = Environment.TickCount64;
        public readonly Dictionary<int, byte[]> Chunks = new();
    }

    private readonly string edgeBaseUrl;
    private readonly string vmId;
    private readonly string jwt;
    private readonly string notaryToken;
    private readonly string userAgent;
    private readonly string rawProxy;
    private readonly string acceptLanguage;
    private readonly int timeoutMs;
    private readonly string appId;
    private readonly string appVersion;

    private readonly object stateLock = new();
    private readonly SemaphoreSlim connectGate = new(1, 1);
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly ConcurrentDictionary<long, Pending> pending = new();
    private readonly Dictionary<long, Assembly> assemblies = new();

    private volatile ClientWebSocket? ws;
    private volatile bool disposed;
    private ProxyTransportLease? proxyLease;
    private CancellationTokenSource? receiveCts;
    private TaskCompletionSource<bool>? handshakeDone;
    private volatile Exception? failure;
    private volatile string stage = "init";
    private volatile string proxyMode = "direct";
    private NoiseXX? noise;
    private NoiseXX.CipherState? sendCs;
    private NoiseXX.CipherState? recvCs;
    private bool handshakeEstablished;
    private long nextStreamId = 1;

    internal int CloseCount;

    public NativeNoiseClient(
        string? edgeBaseUrl,
        string? vmId,
        string? jwt,
        string? notaryToken,
        string? userAgent,
        string? rawProxy = null,
        string? acceptLanguage = null,
        int timeoutMs = 120_000,
        string? appId = null,
        string? appVersion = null)
    {
        this.edgeBaseUrl = string.IsNullOrWhiteSpace(edgeBaseUrl)
            ? "https://hatch.metaaivm.com/" : edgeBaseUrl.Trim();
        this.vmId = (vmId ?? "").Trim();
        this.jwt = (jwt ?? "").Trim();
        this.notaryToken = (notaryToken ?? "").Trim();
        this.userAgent = string.IsNullOrWhiteSpace(userAgent) ? JarvisFsClient.DefaultUserAgent : userAgent.Trim();
        this.rawProxy = (rawProxy ?? "").Trim();
        this.acceptLanguage = string.IsNullOrWhiteSpace(acceptLanguage) ? "zh-CN,zh;q=0.9,en;q=0.8" : acceptLanguage.Trim();
        this.timeoutMs = timeoutMs;
        this.appId = string.IsNullOrWhiteSpace(appId) ? DefaultAppId : appId.Trim();
        this.appVersion = string.IsNullOrWhiteSpace(appVersion) ? DefaultAppVersion : appVersion.Trim();
    }

    public string ProxyMode => proxyMode;

    public bool IsConnected
    {
        get
        {
            lock (stateLock)
            {
                var socket = ws;
                return handshakeEstablished && failure == null && socket != null && socket.State == WebSocketState.Open;
            }
        }
    }

    private Uri BuildWsUri()
    {
        var baseStr = edgeBaseUrl;
        if (baseStr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            baseStr = "wss://" + baseStr[8..];
        else if (!baseStr.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            baseStr = "wss://" + baseStr.TrimStart('/');

        var u = new Uri(baseStr, UriKind.Absolute);
        if (string.IsNullOrWhiteSpace(u.Host))
            throw new IOException("edge host missing");

        var authority = u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}";
        var sb = new StringBuilder("wss://").Append(authority).Append("/v1/noise");
        sb.Append("?vm_id=").Append(Uri.EscapeDataString(vmId));
        sb.Append("&auth_token=").Append(Uri.EscapeDataString(jwt));
        if (!string.IsNullOrEmpty(notaryToken))
            sb.Append("&notary_token=").Append(Uri.EscapeDataString(notaryToken));
        sb.Append("&app_id=").Append(Uri.EscapeDataString(appId));
        sb.Append("&app_version=").Append(Uri.EscapeDataString(appVersion));
        sb.Append("&request_id=").Append(Uri.EscapeDataString(Guid.NewGuid().ToString()));
        return new Uri(sb.ToString(), UriKind.Absolute);
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsConnected) return;

            await CloseConnectionOnlyAsync().ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(disposed, this);

            lock (stateLock)
            {
                failure = null;
                stage = "connect";
                handshakeEstablished = false;
                noise = new NoiseXX();
                sendCs?.Dispose();
                recvCs?.Dispose();
                sendCs = null;
                recvCs = null;
                handshakeDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (assemblies) assemblies.Clear();
            }

            var wsUri = BuildWsUri();
            var lease = await ProxyTransportLease.AcquireAsync(rawProxy, ct).ConfigureAwait(false);
            if (disposed)
            {
                try { await lease.DisposeAsync().ConfigureAwait(false); } catch { }
                throw new ObjectDisposedException(nameof(NativeNoiseClient));
            }
            var oldLease = Interlocked.Exchange(ref proxyLease, lease);
            if (oldLease != null)
            {
                try { await oldLease.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            proxyMode = lease.Mode;

            var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
            socket.Options.SetRequestHeader("Origin", "https://muse.ai");
            socket.Options.SetRequestHeader("User-Agent", userAgent);
            socket.Options.SetRequestHeader("Accept-Language", acceptLanguage);
            if (lease.Proxy != null)
                socket.Options.Proxy = lease.Proxy;

            ws = socket;
            var cts = new CancellationTokenSource();
            receiveCts = cts;
            var receiveLoopStarted = false;

            try
            {
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(25));
                await socket.ConnectAsync(wsUri, connectTimeout.Token).ConfigureAwait(false);

                stage = "write-msg1";
                // 首帧 payload：protobuf field 1 (0a), length 32 (20), 32 字节随机 nonce
                var nonce = NoiseXX.RandomBytes(32);
                var msg1Payload = new byte[34];
                msg1Payload[0] = 0x0a;
                msg1Payload[1] = 0x20;
                Array.Copy(nonce, 0, msg1Payload, 2, 32);

                byte[] msg1;
                lock (stateLock) { msg1 = noise!.WriteMessage1(msg1Payload); }
                await socket.SendAsync(msg1, WebSocketMessageType.Binary, true, connectTimeout.Token).ConfigureAwait(false);

                stage = "wait-msg2";
                receiveLoopStarted = true;
                _ = ReceiveLoopAsync(socket, cts);

                using var hsTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hsTimeout.CancelAfter(TimeSpan.FromSeconds(25));
                await handshakeDone!.Task.WaitAsync(hsTimeout.Token).ConfigureAwait(false);
                if (failure != null) throw failure;
                ObjectDisposedException.ThrowIf(disposed, this);
            }
            catch (Exception ex)
            {
                Fail(ex);
                await CloseConnectionOnlyAsync().ConfigureAwait(false);
                if (!receiveLoopStarted)
                {
                    try { cts.Dispose(); } catch { }
                }
                throw;
            }
        }
        finally
        {
            connectGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var buffer = new byte[64 * 1024];
        using var messageBuf = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && ReferenceEquals(socket, ws) && socket.State == WebSocketState.Open)
            {
                messageBuf.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (!ReferenceEquals(socket, ws)) return;
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        Fail(new IOException($"Noise WebSocket closed: {res.CloseStatus} {res.CloseStatusDescription}"));
                        return;
                    }
                    if (res.Count > 0)
                        messageBuf.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType == WebSocketMessageType.Binary && messageBuf.Length > 0)
                {
                    await HandleIncomingAsync(socket, messageBuf.ToArray(), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(socket, ws))
                Fail(ex);
        }
        finally
        {
            try { cts.Dispose(); } catch { }
        }
    }

    private async Task HandleIncomingAsync(ClientWebSocket socket, byte[] raw, CancellationToken ct)
    {
        if (!ReferenceEquals(socket, ws)) return;

        bool needHandshake;
        lock (stateLock) { needHandshake = !handshakeEstablished; }

        if (needHandshake)
        {
            byte[] msg3;
            lock (stateLock)
            {
                if (!ReferenceEquals(socket, ws)) return;
                stage = "read-msg2";
                noise!.ReadMessage2(raw);
                stage = "write-msg3";
                msg3 = noise.WriteMessage3(Array.Empty<byte>());
            }
            await socket.SendAsync(msg3, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            lock (stateLock)
            {
                if (!ReferenceEquals(socket, ws)) return;
                var (sCs, rCs) = noise!.Split();
                sendCs = sCs;
                recvCs = rCs;
                handshakeEstablished = true;
                stage = "handshake-ok";
                handshakeDone?.TrySetResult(true);
            }
            return;
        }

        byte[] plain;
        lock (stateLock)
        {
            if (recvCs == null) throw new IOException("Noise recv cipher not initialized");
            plain = recvCs.DecryptWithAd(Array.Empty<byte>(), raw);
        }

        var frame = Proto.ReadNoiseFrame(plain);
        byte[]? assembled = null;
        lock (assemblies)
        {
            var now = Environment.TickCount64;
            if (assemblies.Count >= MaxAssemblies)
            {
                var staleKeys = assemblies
                    .Where(kv => now - kv.Value.CreatedAt > AssemblyTtlMs)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in staleKeys) assemblies.Remove(k);
                if (assemblies.Count >= MaxAssemblies) assemblies.Clear();
            }

            if (!assemblies.TryGetValue(frame.ChunkId, out var a))
            {
                a = new Assembly { Total = frame.TotalChunks };
                assemblies[frame.ChunkId] = a;
            }
            if (a.Total != frame.TotalChunks)
            {
                assemblies.Remove(frame.ChunkId);
                throw new IOException("NoiseFrame total mismatch");
            }
            if (a.Chunks.ContainsKey(frame.ChunkIndex))
                throw new IOException("NoiseFrame duplicate chunk");
            a.Chunks[frame.ChunkIndex] = frame.Payload;
            a.TotalBytes += frame.Payload.Length;
            if (a.TotalBytes > 32 * 1024 * 1024)
                throw new IOException("NoiseFrame assembly too large");

            if (a.Chunks.Count == a.Total)
            {
                assemblies.Remove(frame.ChunkId);
                var all = new byte[a.TotalBytes];
                var off = 0;
                for (var i = 0; i < a.Total; i++)
                {
                    if (!a.Chunks.TryGetValue(i, out var c))
                        throw new IOException("NoiseFrame missing chunk");
                    Array.Copy(c, 0, all, off, c.Length);
                    off += c.Length;
                }
                assembled = all;
            }
        }
        if (assembled == null) return;

        var sr = Proto.ReadServiceResponse(assembled);
        if (sr.Payload == null || sr.Payload.Length == 0)
            throw new IOException("empty ServiceResponse payload");
        var sf = Proto.ReadServiceFrame(sr.Payload);
        if (!pending.TryGetValue(sf.StreamId, out var p)) return;

        byte[]? eventChunkToDeliver = null;
        string? eventEndReason = null;
        Action<byte[]>? chunkCb = null;
        Action<string?>? endCb = null;

        lock (p)
        {
            if (p.IsEventStream)
            {
                if (p.EventEnded) return;
                if (sf.Response != null)
                {
                    var ar = Proto.ReadApplicationResponse(sf.Response);
                    p.GotResponse = true;
                    p.Status = ar.Status;
                    p.LastActivityAt = Environment.TickCount64;
                    if (ar.Status >= 200 && ar.Status < 300)
                    {
                        var openRes = new HttpResult { Status = ar.Status };
                        p.Result ??= openRes;
                        p.Done.TrySetResult(openRes);
                        if (ar.Body != null && ar.Body.Length > 0)
                        {
                            eventChunkToDeliver = ar.Body;
                            chunkCb = p.EventChunkCallback;
                        }
                        if (ar.EndBody)
                        {
                            p.EventEnded = true;
                            pending.TryRemove(sf.StreamId, out _);
                            eventEndReason = "eof";
                            endCb = p.EventEndCallback;
                        }
                    }
                    else
                    {
                        if (ar.Body != null && ar.Body.Length > 0) p.Body.Write(ar.Body, 0, ar.Body.Length);
                        if (ar.EndBody)
                        {
                            p.EventEnded = true;
                            pending.TryRemove(sf.StreamId, out _);
                            FinishPendingSuccessLocked(p);
                            eventEndReason = "http_" + ar.Status;
                            endCb = p.EventEndCallback;
                        }
                    }
                }
                else if (sf.BodyChunk != null)
                {
                    var bc = Proto.ReadBodyChunk(sf.BodyChunk);
                    p.LastActivityAt = Environment.TickCount64;
                    if (p.Status >= 200 && p.Status < 300)
                    {
                        if (bc.Data != null && bc.Data.Length > 0)
                        {
                            eventChunkToDeliver = bc.Data;
                            chunkCb = p.EventChunkCallback;
                        }
                        if (bc.EndBody)
                        {
                            p.EventEnded = true;
                            pending.TryRemove(sf.StreamId, out _);
                            eventEndReason = "eof";
                            endCb = p.EventEndCallback;
                        }
                    }
                    else
                    {
                        if (bc.Data != null && bc.Data.Length > 0) p.Body.Write(bc.Data, 0, bc.Data.Length);
                        if (bc.EndBody)
                        {
                            p.EventEnded = true;
                            pending.TryRemove(sf.StreamId, out _);
                            FinishPendingSuccessLocked(p);
                            eventEndReason = "http_" + p.Status;
                            endCb = p.EventEndCallback;
                        }
                    }
                }
                else if (sf.Reset != null)
                {
                    var rd = Proto.ReadReset(sf.Reset);
                    p.EventEnded = true;
                    pending.TryRemove(sf.StreamId, out _);
                    var r = new HttpResult
                    {
                        StreamReset = true,
                        ResetCode = rd.Code,
                        Error = "Noise stream reset code=" + rd.Code + (string.IsNullOrEmpty(rd.Reason) ? "" : (" reason=" + rd.Reason)),
                    };
                    p.Result ??= r;
                    p.Done.TrySetResult(r);
                    eventEndReason = r.Error;
                    endCb = p.EventEndCallback;
                }
            }
            else
            {
                if (p.Result != null) return;
                if (sf.Response != null)
                {
                    var ar = Proto.ReadApplicationResponse(sf.Response);
                    p.GotResponse = true;
                    p.Status = ar.Status;
                    p.LastActivityAt = Environment.TickCount64;
                    if (ar.ContentLength > 0) p.ExpectedTotal = ar.ContentLength;
                    if (!AppendResponseBytesLocked(p, ar.Body)) return;
                    if (ar.EndBody) FinishPendingSuccessLocked(p);
                }
                else if (sf.BodyChunk != null)
                {
                    var bc = Proto.ReadBodyChunk(sf.BodyChunk);
                    p.LastActivityAt = Environment.TickCount64;
                    if (!AppendResponseBytesLocked(p, bc.Data)) return;
                    if (bc.EndBody) FinishPendingSuccessLocked(p);
                }
                else if (sf.Reset != null)
                {
                    var rd = Proto.ReadReset(sf.Reset);
                    var r = new HttpResult
                    {
                        StreamReset = true,
                        ResetCode = rd.Code,
                        Error = "Noise stream reset code=" + rd.Code + (string.IsNullOrEmpty(rd.Reason) ? "" : (" reason=" + rd.Reason)),
                    };
                    p.Result = r;
                    p.Done.TrySetResult(r);
                }
            }
        }

        // 在锁外派发事件流回调，杜绝回调重入同一连接时发生死锁
        if (eventChunkToDeliver != null && chunkCb != null)
        {
            try { chunkCb(eventChunkToDeliver); } catch { }
        }
        if (eventEndReason != null && endCb != null)
        {
            try { endCb(eventEndReason); } catch { }
        }
    }

    private static bool AppendResponseBytesLocked(Pending p, byte[]? chunk)
    {
        if (chunk == null || chunk.Length == 0) return true;
        if (p.StreamOut != null)
        {
            if (p.Status >= 200 && p.Status < 300)
            {
                try
                {
                    p.StreamOut.Write(chunk, 0, chunk.Length);
                    p.WrittenBytes += chunk.Length;
                    p.ProgressCallback?.Invoke(p.WrittenBytes, p.ExpectedTotal);
                    return true;
                }
                catch (Exception ex)
                {
                    var r = new HttpResult
                    {
                        Status = p.Status,
                        BytesTransferred = p.WrittenBytes,
                        Error = "流式落盘失败: " + ex.Message,
                    };
                    p.Result = r;
                    p.Done.TrySetResult(r);
                    return false;
                }
            }
            else
            {
                var remain = StreamErrorSnippetLimit - (int)p.Body.Length;
                if (remain > 0)
                    p.Body.Write(chunk, 0, Math.Min(remain, chunk.Length));
                return true;
            }
        }
        p.Body.Write(chunk, 0, chunk.Length);
        return true;
    }

    private static void FinishPendingSuccessLocked(Pending p)
    {
        var r = new HttpResult { Status = p.Status };
        if (p.StreamOut != null)
        {
            if (p.Status >= 200 && p.Status < 300)
            {
                try { p.StreamOut.Flush(); }
                catch (Exception ex) { r.Error = "流式刷新失败: " + ex.Message; }
                r.BytesTransferred = p.WrittenBytes;
                r.Body = Array.Empty<byte>();
                if (r.Error == null && p.WrittenBytes == 0)
                    p.ProgressCallback?.Invoke(0, Math.Max(0, p.ExpectedTotal));
            }
            else
            {
                r.Body = p.Body.ToArray();
            }
        }
        else
        {
            r.Body = p.Body.ToArray();
            r.BytesTransferred = r.Body.Length;
        }
        p.Result = r;
        p.Done.TrySetResult(r);
    }

    private void Fail(Exception ex)
    {
        failure ??= ex;
        handshakeDone?.TrySetException(ex);
        var endedCallbacks = new List<(Action<string?> Cb, string Reason)>();
        foreach (var kv in pending.ToArray())
        {
            var p = kv.Value;
            HttpResult? res = null;
            lock (p)
            {
                if (p.IsEventStream && !p.EventEnded)
                {
                    p.EventEnded = true;
                    pending.TryRemove(kv.Key, out _);
                    var reason = $"Noise 通道断开 [{stage} proxy={proxyMode}] {ex.GetType().Name}: {ex.Message}";
                    if (p.EventEndCallback != null) endedCallbacks.Add((p.EventEndCallback, reason));
                    if (p.Result == null)
                    {
                        res = new HttpResult { Status = p.Status, Error = reason };
                        p.Result = res;
                    }
                }
                else if (p.Result == null)
                {
                    res = new HttpResult
                    {
                        Status = p.Status,
                        BytesTransferred = p.WrittenBytes,
                        Error = $"Noise 通道失败 [{stage} proxy={proxyMode}] {ex.GetType().Name}: {ex.Message}",
                    };
                    p.Result = res;
                }
            }
            if (res != null) p.Done.TrySetResult(res);
        }
        foreach (var (cb, reason) in endedCallbacks)
        {
            try { cb(reason); } catch { }
        }
    }

    private async Task SendServiceFrameAsync(byte[] serviceFrameBytes, CancellationToken ct)
    {
        var serviceReq = Proto.WriteServiceRequest(ServiceDaemon, serviceFrameBytes);
        var total = Math.Max(1, (serviceReq.Length + ChunkBytes - 1) / ChunkBytes);
        if (total > 256)
            throw new IOException($"Noise payload too large for single frame: {serviceReq.Length} bytes ({total} chunks)");

        var rnd = NoiseXX.RandomBytes(8);
        long chunkId = 0;
        for (var i = 0; i < 8; i++) chunkId = (chunkId << 8) | rnd[i];
        chunkId &= 0x7fffffffffffffffL;

        for (var i = 0; i < total; i++)
        {
            var from = i * ChunkBytes;
            var len = Math.Min(serviceReq.Length - from, ChunkBytes);
            var payload = new byte[len];
            Array.Copy(serviceReq, from, payload, 0, len);
            var frame = Proto.WriteNoiseFrame(chunkId, i, total, payload);

            await sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ClientWebSocket socket;
                byte[] ctBytes;
                lock (stateLock)
                {
                    socket = ws ?? throw new IOException("Noise WebSocket 未连接");
                    if (failure != null) throw failure;
                    if (sendCs == null) throw new IOException("Noise send cipher not initialized");
                    ctBytes = sendCs.EncryptWithAd(Array.Empty<byte>(), frame);
                }
                try
                {
                    await socket.SendAsync(ctBytes, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // sendCs 加密后发送失败/取消会导致 AEAD Nonce 与对端永久失步；仅当仍为当前活跃 socket 时作废会话
                    if (ReferenceEquals(socket, ws))
                        Fail(ex);
                    try { socket.Abort(); } catch { }
                    throw;
                }
            }
            finally
            {
                sendGate.Release();
            }
        }
    }

    private async Task<long> StartRequestAsync(
        string verb,
        string path,
        List<(string Key, string Value)> headers,
        byte[]? body,
        bool endBody,
        Pending p,
        CancellationToken ct)
    {
        long streamId;
        lock (stateLock) { streamId = nextStreamId++; }
        pending[streamId] = p;
        try
        {
            var appReq = Proto.WriteApplicationRequest(verb, path, headers, body ?? Array.Empty<byte>(), endBody);
            var sf = Proto.WriteServiceFrameRequest(streamId, appReq);
            await SendServiceFrameAsync(sf, ct).ConfigureAwait(false);
            return streamId;
        }
        catch
        {
            pending.TryRemove(streamId, out _);
            throw;
        }
    }

    private Task SendBodyChunkAsync(long streamId, byte[] data, bool endBody, CancellationToken ct)
    {
        var bc = Proto.WriteBodyChunk(data, endBody);
        var sf = Proto.WriteServiceFrameBodyChunk(streamId, bc);
        return SendServiceFrameAsync(sf, ct);
    }

    private async Task<HttpResult> AwaitPendingAsync(
        Pending p, long streamId, long idleTimeoutMs, long maxTotalTimeoutMs, CancellationToken ct)
    {
        try
        {
            var startMs = Environment.TickCount64;
            var hardDeadline = startMs + Math.Max(timeoutMs, maxTotalTimeoutMs);
            var effIdle = Math.Max(15_000L, idleTimeoutMs);

            while (true)
            {
                var delayTask = Task.Delay(5_000, ct);
                var finished = await Task.WhenAny(p.Done.Task, delayTask).ConfigureAwait(false);
                if (finished == p.Done.Task)
                    return await p.Done.Task.ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                var now = Environment.TickCount64;
                if (now >= hardDeadline || (now - p.LastActivityAt) >= effIdle)
                {
                    lock (p)
                    {
                        if (p.Result != null) return p.Result;
                        var r = new HttpResult
                        {
                            Status = p.Status,
                            BytesTransferred = p.WrittenBytes,
                            Error = $"Noise 请求超时 [{stage}]",
                        };
                        p.Result = r;
                        p.Done.TrySetResult(r);
                        return r;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (p)
            {
                if (p.Result != null) return p.Result;
                var r = new HttpResult
                {
                    Status = p.Status,
                    BytesTransferred = p.WrittenBytes,
                    Error = "Noise 请求被取消",
                };
                p.Result = r;
                p.Done.TrySetResult(r);
                return r;
            }
        }
        finally
        {
            pending.TryRemove(streamId, out _);
        }
    }

    private List<(string Key, string Value)> BuildBaseHeaders(
        string? contentType,
        IReadOnlyList<(string Key, string Value)>? extraHeaders = null)
    {
        var headers = new List<(string, string)>();
        if (!string.IsNullOrEmpty(contentType))
            headers.Add(("Content-Type", contentType));
        headers.Add(("x-request-id", Guid.NewGuid().ToString()));
        headers.Add(("x-app-id", appId));
        headers.Add(("Accept-Language", acceptLanguage));
        headers.Add(("Accept", "application/json, */*"));
        if (extraHeaders != null)
        {
            foreach (var h in extraHeaders)
                headers.Add(h);
        }
        return headers;
    }

    public async Task<HttpResult> RequestOnOpenAsync(
        string verb, string path, string? contentType, byte[]? body, CancellationToken ct = default, bool allowReconnect = true)
        => await RequestOnOpenWithHeadersAsync(verb, path, contentType, body, null, ct, allowReconnect).ConfigureAwait(false);

    public async Task<HttpResult> RequestOnOpenWithHeadersAsync(
        string verb,
        string path,
        string? contentType,
        byte[]? body,
        IReadOnlyList<(string Key, string Value)>? extraHeaders,
        CancellationToken ct = default,
        bool allowReconnect = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!IsConnected)
        {
            if (!allowReconnect)
                return new HttpResult { Error = "Noise 会话已断开" };
            await ConnectAsync(ct).ConfigureAwait(false);
        }
        stage = "request:" + path;
        var p = new Pending();
        var streamId = await StartRequestAsync(verb, path, BuildBaseHeaders(contentType, extraHeaders), body, true, p, ct).ConfigureAwait(false);
        return await AwaitPendingAsync(p, streamId, timeoutMs, timeoutMs, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 订阅长连接事件流（对应官方 GatewayRpc.SubscribeAsync("/chat/subscribe")）：
    /// 收到 2xx ResponseHead 后立即返回 streamId，后续 BodyChunk 持续回调 onChunk，流关闭或断开时触发 onEnded。
    /// </summary>
    public async Task<(HttpResult Result, long StreamId)> SubscribeStreamAsync(
        string path,
        byte[]? body,
        Action<byte[]> onChunk,
        Action<string?> onEnded,
        int openTimeoutMs = 20_000,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onChunk);
        ArgumentNullException.ThrowIfNull(onEnded);
        if (!IsConnected) await ConnectAsync(ct).ConfigureAwait(false);
        stage = "subscribe:" + path;
        var p = new Pending(null, -1L, null, onChunk, onEnded);
        var streamId = await StartRequestAsync("POST", path, BuildBaseHeaders("application/json"), body ?? Encoding.UTF8.GetBytes("{}"), true, p, ct).ConfigureAwait(false);
        try
        {
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openCts.CancelAfter(Math.Max(3_000, openTimeoutMs));
            var res = await p.Done.Task.WaitAsync(openCts.Token).ConfigureAwait(false);
            if (!res.Ok)
                pending.TryRemove(streamId, out _);
            return (res, streamId);
        }
        catch (OperationCanceledException)
        {
            pending.TryRemove(streamId, out _);
            var err = new HttpResult { Error = ct.IsCancellationRequested ? "订阅已取消" : "订阅打开超时" };
            return (err, streamId);
        }
    }

    public async Task UnsubscribeStreamAsync(long streamId, CancellationToken ct = default)
    {
        if (streamId <= 0) return;
        if (pending.TryRemove(streamId, out var p))
        {
            lock (p) { p.EventEnded = true; }
        }
        if (IsConnected)
        {
            try
            {
                var reset = Proto.WriteReset(0, "client_unsubscribe");
                var sf = Proto.WriteServiceFrameReset(streamId, reset);
                await SendServiceFrameAsync(sf, ct).ConfigureAwait(false);
            }
            catch { }
        }
    }

    public async Task<HttpResult> DownloadToStreamOnOpenAsync(
        string path,
        Stream destination,
        long expectedSize,
        JarvisFsClient.ProgressCallback? progressCallback,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!IsConnected) await ConnectAsync(ct).ConfigureAwait(false);
        stage = "download:" + path;
        var p = new Pending(destination, expectedSize > 0 ? expectedSize : -1L, progressCallback);
        var streamId = await StartRequestAsync("GET", path, BuildBaseHeaders(null), Array.Empty<byte>(), true, p, ct).ConfigureAwait(false);
        return await AwaitPendingAsync(p, streamId, StreamIdleTimeoutMs, ComputeStreamTotalTimeoutMs(expectedSize), ct).ConfigureAwait(false);
    }

    public static long ComputeStreamTotalTimeoutMs(long expectedSize)
    {
        if (expectedSize <= 0) return 300_000L;
        var extraMs = (expectedSize / (128L * 1024L)) * 1000L;
        var total = 120_000L + extraMs;
        return Math.Min(StreamMaxTotalTimeoutMs, Math.Max(120_000L, total));
    }

    public async Task<HttpResult> UploadMultipartOnOpenAsync(
        string apiPath,
        string targetPath,
        string localFilePath,
        bool overwrite,
        bool optimisticForSend,
        JarvisFsClient.ProgressCallback? progressCallback,
        CancellationToken ct = default,
        bool allowReconnect = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return new HttpResult { Error = "文件不存在" };
        if (!IsConnected)
        {
            if (!allowReconnect)
                return new HttpResult { Error = "Noise 会话已断开" };
            await ConnectAsync(ct).ConfigureAwait(false);
        }
        stage = "upload:" + apiPath;

        var info = new FileInfo(localFilePath);
        var boundary = "----MuseNoise" + Guid.NewGuid().ToString("N");
        var slash = targetPath.LastIndexOf('/');
        var partFilename = slash >= 0 ? targetPath[(slash + 1)..] : targetPath;
        if (string.IsNullOrWhiteSpace(partFilename))
            partFilename = JarvisFsClient.SanitizeFilename(info.Name);

        var headSb = new StringBuilder();
        AppendFormField(headSb, boundary, "path", targetPath);
        AppendFormField(headSb, boundary, "create_parent", "true");
        AppendFormField(headSb, boundary, "overwrite", overwrite ? "true" : "false");
        if (optimisticForSend)
            AppendFormField(headSb, boundary, "optimistic_upload_for_send", "true");
        headSb.Append("--").Append(boundary).Append("\r\n");
        headSb.Append("Content-Disposition: form-data; name=\"file\"; filename=\"")
              .Append(partFilename.Replace("\"", "_")).Append("\"\r\n");
        headSb.Append("Content-Type: application/octet-stream\r\n\r\n");
        var headBytes = Encoding.UTF8.GetBytes(headSb.ToString());
        var tailBytes = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");

        var headers = BuildBaseHeaders("multipart/form-data; boundary=" + boundary);
        headers.Add(("Content-Length", (headBytes.Length + info.Length + tailBytes.Length).ToString()));

        var p = new Pending();
        var streamId = await StartRequestAsync("POST", apiPath, headers, headBytes, false, p, ct).ConfigureAwait(false);
        try
        {
            var buf = new byte[BodyChunkBytes];
            long sent = 0;
            await using (var fs = new FileStream(
                localFilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, JarvisFsClient.CopyBuffer, useAsync: true))
            {
                while (true)
                {
                    var n = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    var chunk = n == buf.Length ? (byte[])buf.Clone() : buf[..n];
                    await SendBodyChunkAsync(streamId, chunk, false, ct).ConfigureAwait(false);
                    sent += n;
                    p.LastActivityAt = Environment.TickCount64;
                    progressCallback?.Invoke(sent, info.Length);
                }
            }
            await SendBodyChunkAsync(streamId, tailBytes, true, ct).ConfigureAwait(false);
        }
        catch
        {
            pending.TryRemove(streamId, out _);
            throw;
        }
        return await AwaitPendingAsync(p, streamId, StreamIdleTimeoutMs, ComputeStreamTotalTimeoutMs(info.Length), ct).ConfigureAwait(false);
    }

    public async Task<HttpResult> UploadViaFsWriteOnOpenAsync(
        string targetPath,
        string localFilePath,
        bool overwrite,
        JarvisFsClient.ProgressCallback? progressCallback,
        CancellationToken ct = default,
        bool allowReconnect = true)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return new HttpResult { Error = "文件不存在" };
        if (!IsConnected)
        {
            if (!allowReconnect)
                return new HttpResult { Error = "Noise 会话已断开" };
            await ConnectAsync(ct).ConfigureAwait(false);
        }
        stage = "upload-fs-write";

        var info = new FileInfo(localFilePath);
        var fileSize = info.Length;
        var totalChunks = fileSize == 0 ? 0 : (int)((fileSize + FsWriteChunkBytes - 1) / FsWriteChunkBytes);
        var staged = totalChunks > 1;
        var slash = targetPath.LastIndexOf('/');
        var dirPrefix = slash >= 0 ? targetPath[..(slash + 1)] : "";
        var partPath = dirPrefix + ".upload-" + Guid.NewGuid() + ".part";
        var writePath = staged ? partPath : targetPath;

        try
        {
            if (totalChunks == 0)
            {
                var req = JsonSerializer.Serialize(new
                {
                    path = writePath,
                    data_base64 = "",
                    overwrite,
                    append = false,
                    create_parent = true,
                });
                var wr = await RequestOnOpenAsync("POST", "/fs/write", "application/json", Encoding.UTF8.GetBytes(req), ct, allowReconnect: allowReconnect).ConfigureAwait(false);
                if (!wr.Ok) return wr;
                progressCallback?.Invoke(0, 0);
            }
            else
            {
                long sent = 0;
                var buf = new byte[FsWriteChunkBytes];
                await using var fs = new FileStream(
                    localFilePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, JarvisFsClient.CopyBuffer, useAsync: true);
                var idx = 0;
                while (true)
                {
                    var n = await ReadFullChunkAsync(fs, buf, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    var b64 = Convert.ToBase64String(buf, 0, n);
                    var req = JsonSerializer.Serialize(new
                    {
                        path = writePath,
                        data_base64 = b64,
                        overwrite = idx == 0 && (staged || overwrite),
                        append = idx > 0,
                        create_parent = idx == 0,
                    });
                    var wr = await RequestOnOpenAsync("POST", "/fs/write", "application/json", Encoding.UTF8.GetBytes(req), ct, allowReconnect: allowReconnect).ConfigureAwait(false);
                    if (!wr.Ok) return wr;
                    sent += n;
                    idx++;
                    progressCallback?.Invoke(sent, fileSize);
                }
            }

            if (staged)
            {
                var renameReq = JsonSerializer.Serialize(new
                {
                    source = partPath,
                    destination = targetPath,
                    create_parent = true,
                });
                var rr = await RequestOnOpenAsync("POST", "/fs/rename", "application/json", Encoding.UTF8.GetBytes(renameReq), ct, allowReconnect: allowReconnect).ConfigureAwait(false);
                if (!rr.Ok) return rr;
            }
            return new HttpResult { Status = 200, BytesTransferred = fileSize };
        }
        catch
        {
            if (staged)
            {
                try
                {
                    var delReq = JsonSerializer.Serialize(new { path = partPath, recursive = false });
                    await RequestOnOpenAsync("POST", "/fs/delete", "application/json", Encoding.UTF8.GetBytes(delReq), CancellationToken.None, allowReconnect: false).ConfigureAwait(false);
                }
                catch { }
            }
            throw;
        }
    }

    private static async Task<int> ReadFullChunkAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        var total = 0;
        while (total < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static void AppendFormField(StringBuilder sb, string boundary, string name, string value)
    {
        sb.Append("--").Append(boundary).Append("\r\n");
        sb.Append("Content-Disposition: form-data; name=\"").Append(name).Append("\"\r\n\r\n");
        sb.Append(value).Append("\r\n");
    }

    private void WakeAllPendingOnClose(string reason)
    {
        handshakeDone?.TrySetException(new IOException(reason));
        var endedCallbacks = new List<Action<string?>>();
        foreach (var kv in pending.ToArray())
        {
            if (!pending.TryRemove(kv.Key, out var p)) continue;
            HttpResult? res = null;
            lock (p)
            {
                if (p.IsEventStream && !p.EventEnded)
                {
                    p.EventEnded = true;
                    if (p.EventEndCallback != null) endedCallbacks.Add(p.EventEndCallback);
                }
                if (p.Result == null)
                {
                    res = new HttpResult { Status = p.Status, BytesTransferred = p.WrittenBytes, Error = reason };
                    p.Result = res;
                }
            }
            if (res != null) p.Done.TrySetResult(res);
        }
        foreach (var cb in endedCallbacks)
        {
            try { cb(reason); } catch { }
        }
    }

    private async Task CloseConnectionOnlyAsync()
    {
        Interlocked.Increment(ref CloseCount);
        var socket = Interlocked.Exchange(ref ws, null);
        var cts = Interlocked.Exchange(ref receiveCts, null);
        if (cts != null)
        {
            // 仅取消令牌，不在此同步 Dispose，避免并发 ReceiveLoopAsync 观察到 ObjectDisposedException（由 ReceiveLoopAsync finally 统一释放）
            try { cts.Cancel(); } catch { }
        }
        if (socket != null)
        {
            try { socket.Abort(); } catch { }
            try { socket.Dispose(); } catch { }
        }
        var lease = Interlocked.Exchange(ref proxyLease, null);
        if (lease != null)
        {
            try { await lease.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        lock (stateLock)
        {
            handshakeEstablished = false;
            sendCs?.Dispose();
            recvCs?.Dispose();
            sendCs = null;
            recvCs = null;
        }
        WakeAllPendingOnClose("Noise 连接已关闭");
    }

    public void Close()
    {
        disposed = true;
        Interlocked.Increment(ref CloseCount);
        var socket = Interlocked.Exchange(ref ws, null);
        var cts = Interlocked.Exchange(ref receiveCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (socket != null)
        {
            try { socket.Abort(); } catch { }
            try { socket.Dispose(); } catch { }
        }
        var lease = Interlocked.Exchange(ref proxyLease, null);
        if (lease != null)
        {
            _ = Task.Run(async () =>
            {
                try { await lease.DisposeAsync().ConfigureAwait(false); } catch { }
            });
        }
        lock (stateLock)
        {
            handshakeEstablished = false;
            sendCs?.Dispose();
            recvCs?.Dispose();
            sendCs = null;
            recvCs = null;
        }
        WakeAllPendingOnClose("Noise 连接已关闭");
    }

    public async Task CloseAsync()
    {
        disposed = true;
        await CloseConnectionOnlyAsync().ConfigureAwait(false);
    }

    public void Dispose() => Close();
    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    // ------------------- Protobuf 编解码（与 Android 端字节级一致） ------------------- //

    public static class Proto
    {
        private const int WireVarint = 0;
        private const int WireBytes = 2;

        public sealed class NoiseFrameData
        {
            public long ChunkId;
            public int ChunkIndex;
            public int TotalChunks;
            public byte[] Payload = Array.Empty<byte>();
        }

        public sealed class ServiceResponseData
        {
            public byte[]? Payload;
        }

        public sealed class ServiceFrameData
        {
            public long StreamId;
            public byte[]? Request;
            public byte[]? Response;
            public byte[]? BodyChunk;
            public byte[]? Reset;
        }

        public sealed class ApplicationResponseData
        {
            public int Status;
            public long ContentLength = -1;
            public byte[] Body = Array.Empty<byte>();
            public bool EndBody;
        }

        public sealed class BodyChunkData
        {
            public byte[] Data = Array.Empty<byte>();
            public bool EndBody;
        }

        public sealed class ResetData
        {
            public int Code;
            public string Reason = "";
        }

        private sealed class Reader
        {
            private readonly byte[] data;
            private int pos;
            public Reader(byte[] data) => this.data = data;
            public bool Eof => pos >= data.Length;

            public long ReadVarint()
            {
                ulong result = 0;
                var shift = 0;
                while (pos < data.Length)
                {
                    var b = data[pos++];
                    result |= (ulong)(b & 0x7f) << shift;
                    if ((b & 0x80) == 0) return (long)result;
                    shift += 7;
                    if (shift > 63) throw new InvalidDataException("varint too long");
                }
                throw new InvalidDataException("truncated varint");
            }

            public byte[] ReadBytes()
            {
                var len = (int)ReadVarint();
                if (len < 0 || pos + len > data.Length) throw new InvalidDataException("truncated bytes");
                var outBuf = new byte[len];
                Array.Copy(data, pos, outBuf, 0, len);
                pos += len;
                return outBuf;
            }

            public void Skip(int wire)
            {
                if (wire == WireVarint) ReadVarint();
                else if (wire == WireBytes) ReadBytes();
                else if (wire == 5) pos += 4;
                else if (wire == 1) pos += 8;
                else throw new InvalidDataException("unsupported wire " + wire);
            }
        }

        private sealed class Writer
        {
            private readonly MemoryStream outStream = new();

            public void Varint(long v)
            {
                var uv = (ulong)v;
                while ((uv & ~0x7fUL) != 0)
                {
                    outStream.WriteByte((byte)((uv & 0x7f) | 0x80));
                    uv >>= 7;
                }
                outStream.WriteByte((byte)uv);
            }

            public void Tag(int field, int wire) => Varint(((long)field << 3) | (uint)wire);

            public void Bytes(int field, byte[]? b)
            {
                b ??= Array.Empty<byte>();
                Tag(field, WireBytes);
                Varint(b.Length);
                outStream.Write(b, 0, b.Length);
            }

            public void String(int field, string? s) => Bytes(field, Encoding.UTF8.GetBytes(s ?? ""));

            public void VarintField(int field, long v)
            {
                Tag(field, WireVarint);
                Varint(v);
            }

            public byte[] ToArray() => outStream.ToArray();
        }

        public static byte[] WriteNoiseFrame(long chunkId, int chunkIndex, int totalChunks, byte[] payload)
        {
            var w = new Writer();
            w.VarintField(1, chunkId);
            w.VarintField(2, chunkIndex);
            w.VarintField(3, totalChunks);
            w.Bytes(4, payload);
            return w.ToArray();
        }

        public static NoiseFrameData ReadNoiseFrame(byte[] data)
        {
            var f = new NoiseFrameData();
            var r = new Reader(data);
            while (!r.Eof)
            {
                var tag = (ulong)r.ReadVarint();
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1 && wire == WireVarint) f.ChunkId = r.ReadVarint();
                else if (field == 2 && wire == WireVarint) f.ChunkIndex = (int)r.ReadVarint();
                else if (field == 3 && wire == WireVarint) f.TotalChunks = (int)r.ReadVarint();
                else if (field == 4 && wire == WireBytes) f.Payload = r.ReadBytes();
                else r.Skip(wire);
            }
            if (f.TotalChunks <= 0) f.TotalChunks = 1;
            return f;
        }

        public static byte[] WriteServiceRequest(int service, byte[] payload)
        {
            var w = new Writer();
            w.VarintField(1, service);
            w.Bytes(2, payload);
            return w.ToArray();
        }

        public static ServiceResponseData ReadServiceResponse(byte[] data)
        {
            var s = new ServiceResponseData();
            var r = new Reader(data);
            while (!r.Eof)
            {
                var tag = (ulong)r.ReadVarint();
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1 && wire == WireBytes) s.Payload = r.ReadBytes();
                else r.Skip(wire);
            }
            return s;
        }

        private static byte[] WriteHeader(string key, string value)
        {
            var w = new Writer();
            w.String(1, key);
            w.String(2, value);
            return w.ToArray();
        }

        private static (string Key, string Value) ReadHeader(byte[] data)
        {
            var key = "";
            var value = "";
            var r = new Reader(data);
            while (!r.Eof)
            {
                var tag = (ulong)r.ReadVarint();
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1 && wire == WireBytes) key = Encoding.UTF8.GetString(r.ReadBytes());
                else if (field == 2 && wire == WireBytes) value = Encoding.UTF8.GetString(r.ReadBytes());
                else r.Skip(wire);
            }
            return (key, value);
        }

        public static byte[] WriteApplicationRequest(
            string verb, string path, IReadOnlyList<(string Key, string Value)>? headers, byte[] body, bool endBody)
        {
            var w = new Writer();
            w.String(1, verb);
            w.String(2, path);
            if (headers != null)
            {
                foreach (var h in headers) w.Bytes(3, WriteHeader(h.Key, h.Value));
            }
            w.Bytes(4, body);
            w.VarintField(5, endBody ? 1 : 0);
            return w.ToArray();
        }

        public static byte[] WriteApplicationResponse(
            int status, IReadOnlyList<(string Key, string Value)>? headers, byte[] body, bool endBody)
        {
            var w = new Writer();
            w.VarintField(1, status);
            if (headers != null)
            {
                foreach (var h in headers) w.Bytes(2, WriteHeader(h.Key, h.Value));
            }
            w.Bytes(3, body);
            w.VarintField(4, endBody ? 1 : 0);
            return w.ToArray();
        }

        public static ApplicationResponseData ReadApplicationResponse(byte[] data)
        {
            var a = new ApplicationResponseData();
            var r = new Reader(data);
            while (!r.Eof)
            {
                var tag = (ulong)r.ReadVarint();
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1 && wire == WireVarint) a.Status = (int)r.ReadVarint();
                else if (field == 2 && wire == WireBytes)
                {
                    var (k, v) = ReadHeader(r.ReadBytes());
                    if (string.Equals(k.Trim(), "content-length", StringComparison.OrdinalIgnoreCase)
                        && long.TryParse(v.Trim(), out var cl) && cl >= 0)
                    {
                        a.ContentLength = cl;
                    }
                }
                else if (field == 3 && wire == WireBytes) a.Body = r.ReadBytes();
                else if (field == 4 && wire == WireVarint) a.EndBody = r.ReadVarint() != 0;
                else r.Skip(wire);
            }
            return a;
        }

        public static byte[] WriteBodyChunk(byte[] data, bool endBody)
        {
            var w = new Writer();
            w.Bytes(1, data);
            w.VarintField(2, endBody ? 1 : 0);
            return w.ToArray();
        }

        public static BodyChunkData ReadBodyChunk(byte[] data)
        {
            var b = new BodyChunkData();
            var r = new Reader(data);
            while (!r.Eof)
            {
                var tag = (ulong)r.ReadVarint();
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1 && wire == WireBytes) b.Data = r.ReadBytes();
                else if (field == 2 && wire == WireVarint) b.EndBody = r.ReadVarint() != 0;
                else r.Skip(wire);
            }
            return b;
        }

        public static byte[] WriteReset(int code, string? reason)
        {
            var w = new Writer();
            w.VarintField(1, code);
            if (!string.IsNullOrEmpty(reason)) w.String(2, reason);
            return w.ToArray();
        }

        public static ResetData ReadReset(byte[] data)
        {
            var rd = new ResetData();
            var r = new Reader(data);
            while (!r.Eof)
            {
                var tag = (ulong)r.ReadVarint();
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1 && wire == WireVarint) rd.Code = (int)r.ReadVarint();
                else if (field == 2 && wire == WireBytes) rd.Reason = Encoding.UTF8.GetString(r.ReadBytes());
                else r.Skip(wire);
            }
            return rd;
        }

        public static byte[] WriteServiceFrameRequest(long streamId, byte[] appReq)
        {
            var w = new Writer();
            w.VarintField(1, streamId);
            w.Bytes(2, appReq);
            return w.ToArray();
        }

        public static byte[] WriteServiceFrameBodyChunk(long streamId, byte[] bodyChunk)
        {
            var w = new Writer();
            w.VarintField(1, streamId);
            w.Bytes(4, bodyChunk);
            return w.ToArray();
        }

        public static byte[] WriteServiceFrameReset(long streamId, byte[] reset)
        {
            var w = new Writer();
            w.VarintField(1, streamId);
            w.Bytes(5, reset);
            return w.ToArray();
        }

        public static ServiceFrameData ReadServiceFrame(byte[] data)
        {
            var f = new ServiceFrameData();
            var r = new Reader(data);
            while (!r.Eof)
            {
                var tag = (ulong)r.ReadVarint();
                var field = (int)(tag >> 3);
                var wire = (int)(tag & 7);
                if (field == 1 && wire == WireVarint) f.StreamId = r.ReadVarint();
                else if (field == 2 && wire == WireBytes) f.Request = r.ReadBytes();
                else if (field == 3 && wire == WireBytes) f.Response = r.ReadBytes();
                else if (field == 4 && wire == WireBytes) f.BodyChunk = r.ReadBytes();
                else if (field == 5 && wire == WireBytes) f.Reset = r.ReadBytes();
                else r.Skip(wire);
            }
            return f;
        }
    }
}
