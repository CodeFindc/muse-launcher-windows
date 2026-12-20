using System.Text;
using System.Text.Json.Nodes;

namespace MuseLauncher.Core;

/// <summary>
/// 专用于「本地浏览器」的官方 Chrome 扩展风格 Noise XX 节点客户端（browser.endpoint.v1）：
/// - 独立于 MuseFilesNodeClient（即使未开启本地文件节点也能独立工作，且 100% 匹配官方 Chrome 扩展的
///   app_id="muse-chrome-extension"、platform="chrome_extension" 与 device_metadata.metadata）；
/// - 严格遵循账号 Fail-Closed 代理策略（经 NativeNoiseClient -> ProxyTransportLease 走该账号独立代理）；
/// - 每次重连单调递增 connection_generation，同步更新 BrowserEndpointV1Engine 并重推 /client/register-capabilities；
/// - 将 VM 下发的 client.invoke (browser.endpoint.v1) 路由至 BrowserEndpointV1Engine 并按官方格式回传 /client/invoke-result。
/// </summary>
public sealed class BrowserEndpointNodeClient : IAsyncDisposable
{
    private const int KeepaliveIntervalMs = 20_000;
    private const int MaxInvocationsInFlight = 16;
    private const int RememberedInvokeIds = 256;
    private const int MaxResultBytes = 8 * 1024 * 1024;
    private const string PathClientRuntimeState = "/api/client/runtime-state";

    private sealed class SessionTracker
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cts = new();
        private readonly TaskCompletionSource<bool> drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int activeWorkers = 1; // 主 SupervisorLoop
        private bool stopping;

        public CancellationToken Token => cts.Token;

        public bool TryAcquireWorker()
        {
            lock (gate)
            {
                if (stopping) return false;
                activeWorkers++;
                return true;
            }
        }

        public void ReleaseWorker()
        {
            var disposeNow = false;
            lock (gate)
            {
                activeWorkers--;
                if (activeWorkers <= 0)
                {
                    drained.TrySetResult(true);
                    if (stopping) disposeNow = true;
                }
            }
            if (disposeNow)
            {
                try { cts.Dispose(); } catch { }
            }
        }

        public Task BeginStopAsync()
        {
            var disposeNow = false;
            lock (gate)
            {
                stopping = true;
                if (activeWorkers <= 0)
                {
                    drained.TrySetResult(true);
                    disposeNow = true;
                }
            }
            try { cts.Cancel(); } catch { }
            if (disposeNow)
            {
                try { cts.Dispose(); } catch { }
            }
            return drained.Task;
        }
    }

    private readonly BrowserEndpointV1Engine engine;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly object stateLock = new();
    private readonly HashSet<string> seenInvokeIds = new(StringComparer.Ordinal);
    private readonly Queue<string> seenInvokeOrder = new();

    private SessionTracker? activeSession;
    private NativeNoiseClient? activeNoise;
    private long subscribeStreamId;
    private int inFlightCount;
    private long sessionGeneration;
    private int connectionGeneration;
    private int stateCode = (int)MuseNodeConnectionState.Stopped;
    private int invocationsServed;
    private volatile bool endpointAccepted;
    private volatile bool disposed;
    private MuseNodeEndpointConfig? currentEndpoint;

    public MuseNodeConnectionState State => (MuseNodeConnectionState)Volatile.Read(ref stateCode);
    public bool IsBrowserEndpointReady => State == MuseNodeConnectionState.Registered && endpointAccepted;
    public string StatusMessage { get; private set; } = "未连接 Muse 浏览器节点";
    public long ActiveAccountId => currentEndpoint?.AccountId ?? -1;
    public string ActiveProxy => currentEndpoint?.RawProxy ?? "";
    public string ActiveClientId => currentEndpoint?.ClientId ?? "";
    public int InvocationsServed => Volatile.Read(ref invocationsServed);

    public bool MatchesEndpoint(MuseNodeEndpointConfig ep)
    {
        var cur = currentEndpoint;
        if (cur == null || ep == null) return false;
        return cur.AccountId == ep.AccountId
               && string.Equals(cur.ClientId, ep.ClientId, StringComparison.Ordinal)
               && string.Equals(cur.EdgeBaseUrl, ep.EdgeBaseUrl, StringComparison.Ordinal)
               && string.Equals(cur.VmId, ep.VmId, StringComparison.Ordinal)
               && string.Equals(cur.Jwt, ep.Jwt, StringComparison.Ordinal)
               && string.Equals(cur.NotaryToken, ep.NotaryToken, StringComparison.Ordinal)
               && string.Equals(cur.RawProxy, ep.RawProxy, StringComparison.Ordinal)
               && string.Equals(cur.AcceptLanguage, ep.AcceptLanguage, StringComparison.Ordinal);
    }

    public event Action<MuseNodeConnectionState, string>? StateChanged;

    public BrowserEndpointNodeClient(BrowserEndpointV1Engine engine)
    {
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public async Task StartAsync(
        MuseNodeEndpointConfig endpoint,
        Func<CancellationToken, Task<MuseNodeEndpointConfig?>>? endpointRefresher = null,
        Func<bool>? canStart = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (disposed || (canStart != null && !canStart())) return;

        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed || (canStart != null && !canStart())) return;
            await StopCoreAsync(resetEngine: false).ConfigureAwait(false);
            if (disposed || (canStart != null && !canStart())) return;

            if (string.IsNullOrWhiteSpace(endpoint.VmId) || string.IsNullOrWhiteSpace(endpoint.Jwt))
            {
                SetState(MuseNodeConnectionState.Failed, "等待 Muse 对话页捕获 VM 凭据");
                return;
            }

            currentEndpoint = endpoint;
            endpointAccepted = false;
            var myGen = Interlocked.Increment(ref sessionGeneration);
            var tracker = new SessionTracker();
            activeSession = tracker;
            SetState(MuseNodeConnectionState.Connecting, "正在向 Muse 注册本地浏览器节点…");
            _ = Task.Run(() => SupervisorLoopAsync(endpoint, endpointRefresher, myGen, tracker), CancellationToken.None);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task StopAsync(bool resetEngine = false)
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync(resetEngine).ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync(bool resetEngine)
    {
        Interlocked.Increment(ref sessionGeneration);
        endpointAccepted = false;
        var tracker = Interlocked.Exchange(ref activeSession, null);
        var drainedTask = tracker != null ? tracker.BeginStopAsync() : Task.CompletedTask;
        var n = Interlocked.Exchange(ref activeNoise, null);
        var sid = Interlocked.Exchange(ref subscribeStreamId, 0);
        if (n != null)
        {
            try { if (sid > 0) await n.UnsubscribeStreamAsync(sid, CancellationToken.None).ConfigureAwait(false); } catch { }
            try { await n.CloseAsync().ConfigureAwait(false); } catch { }
        }
        if (tracker != null)
        {
            try { await drainedTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
        currentEndpoint = null;
        if (resetEngine) engine.ResetState();
        SetState(MuseNodeConnectionState.Stopped, "未连接 Muse 浏览器节点");
    }

    private async Task SupervisorLoopAsync(
        MuseNodeEndpointConfig initialEp,
        Func<CancellationToken, Task<MuseNodeEndpointConfig?>>? endpointRefresher,
        long myGen,
        SessionTracker tracker)
    {
        var ct = tracker.Token;
        try
        {
            var ep = initialEp;
            var backoffSeconds = 2;
            var attempt = 0;
            while (!ct.IsCancellationRequested && Volatile.Read(ref sessionGeneration) == myGen)
            {
                try
                {
                    if (attempt > 0 && endpointRefresher != null)
                    {
                        var refreshed = await endpointRefresher(ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || Volatile.Read(ref sessionGeneration) != myGen) return;
                        if (refreshed == null || string.IsNullOrWhiteSpace(refreshed.VmId) || string.IsNullOrWhiteSpace(refreshed.Jwt))
                        {
                            currentEndpoint = null;
                            endpointAccepted = false;
                            SetState(MuseNodeConnectionState.Stopped, "账号凭据或浏览器连接已变化，已停止浏览器节点");
                            return;
                        }
                        ep = refreshed;
                        currentEndpoint = refreshed;
                    }
                    attempt++;

                    var (outcome, detail) = await RunSingleSessionAsync(ep, myGen, tracker).ConfigureAwait(false);
                    if (outcome == SessionEndReason.Unpaired)
                    {
                        if (Volatile.Read(ref sessionGeneration) == myGen)
                        {
                            currentEndpoint = null;
                            endpointAccepted = false;
                            SetState(MuseNodeConnectionState.Unpaired, "服务端已解除浏览器节点配对");
                        }
                        return;
                    }
                    if (ct.IsCancellationRequested || Volatile.Read(ref sessionGeneration) != myGen) return;
                    endpointAccepted = false;
                    backoffSeconds = outcome == SessionEndReason.WasRegistered ? 2 : Math.Min(30, backoffSeconds * 2);
                    var reason = string.IsNullOrWhiteSpace(detail) ? "浏览器节点已断开" : detail;
                    SetState(MuseNodeConnectionState.Reconnecting, $"{reason}，{backoffSeconds}s 后自动重连…");
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref sessionGeneration) != myGen) return;
                    endpointAccepted = false;
                    backoffSeconds = Math.Min(30, backoffSeconds * 2);
                    SetState(MuseNodeConnectionState.Reconnecting, $"浏览器节点异常（{ex.Message}），{backoffSeconds}s 后重试…");
                }

                try { await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally
        {
            tracker.ReleaseWorker();
        }
    }

    private enum SessionEndReason { Disconnected, WasRegistered, Unpaired }

    private async Task<(SessionEndReason Reason, string? Detail)> RunSingleSessionAsync(
        MuseNodeEndpointConfig ep,
        long myGen,
        SessionTracker tracker)
    {
        var ct = tracker.Token;
        if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
            return (SessionEndReason.Disconnected, null);

        SetState(MuseNodeConnectionState.Connecting, "正在建立浏览器 Noise XX 隧道…");
        await using var noise = new NativeNoiseClient(
            ep.EdgeBaseUrl, ep.VmId, ep.Jwt, ep.NotaryToken, ep.UserAgent, ep.RawProxy, ep.AcceptLanguage,
            timeoutMs: 120_000,
            appId: BrowserEndpointV1Engine.OfficialAppId,
            appVersion: BrowserEndpointV1Engine.OfficialExtensionVersion);

        if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
            return (SessionEndReason.Disconnected, null);

        activeNoise = noise;
        var connGen = Interlocked.Increment(ref connectionGeneration);
        engine.UpdateConnectionGeneration(connGen);

        var streamClosedTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unpairedFlag = 0;
        var lineBuffer = new MuseEventLineBuffer();

        try
        {
            await noise.ConnectAsync(ct).ConfigureAwait(false);
            if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
                return (SessionEndReason.Disconnected, null);

            var regPayloadBytes = Encoding.UTF8.GetBytes(
                engine.BuildRegisterCapabilitiesPayload(ep.ClientId, ep.DisplayName, connGen).ToJsonString());

            // 严格对齐官方 Chrome 扩展 5 步注册序列：
            // 1. POST /client/register-capabilities（首次声明节点身份）
            var preRegResp = await noise.RequestOnOpenAsync(
                "POST",
                MuseNodeProtocol.PathRegisterCapabilities,
                "application/json",
                regPayloadBytes,
                ct,
                allowReconnect: false).ConfigureAwait(false);
            if (!preRegResp.Ok)
            {
                var err = $"初始注册浏览器端点失败: {preRegResp.Error ?? ("HTTP " + preRegResp.Status)}";
                if (Volatile.Read(ref sessionGeneration) == myGen)
                    SetState(MuseNodeConnectionState.Failed, err);
                return (SessionEndReason.Disconnected, err);
            }

            // 2. POST /api/client/runtime-state { app_visibility: "foreground" }（告知 VM 浏览器处于前台可接单）
            var rtResp = await noise.RequestOnOpenAsync(
                "POST",
                PathClientRuntimeState,
                "application/json",
                Encoding.UTF8.GetBytes("{\"app_visibility\":\"foreground\"}"),
                ct,
                allowReconnect: false).ConfigureAwait(false);
            if (!rtResp.Ok)
            {
                var err = $"上报浏览器前台状态失败: {rtResp.Error ?? ("HTTP " + rtResp.Status)}";
                if (Volatile.Read(ref sessionGeneration) == myGen)
                    SetState(MuseNodeConnectionState.Failed, err);
                return (SessionEndReason.Disconnected, err);
            }

            // 3. POST /api/ping { presence: "away" }（与官方 Chrome 扩展一致，避免与前台 muse.ai 网页抢占对话焦点）
            var initPing = await noise.RequestOnOpenAsync(
                "POST",
                MuseNodeProtocol.PathPing,
                "application/json",
                Encoding.UTF8.GetBytes("{\"presence\":\"away\"}"),
                ct,
                allowReconnect: false).ConfigureAwait(false);
            if (!initPing.Ok)
            {
                var err = $"浏览器节点初始心跳失败: {initPing.Error ?? ("HTTP " + initPing.Status)}";
                if (Volatile.Read(ref sessionGeneration) == myGen)
                    SetState(MuseNodeConnectionState.Failed, err);
                return (SessionEndReason.Disconnected, err);
            }

            // 4. POST /chat/subscribe 订阅事件流
            var (subRes, sid) = await noise.SubscribeStreamAsync(
                MuseNodeProtocol.PathChatSubscribe,
                Encoding.UTF8.GetBytes("{}"),
                chunk =>
                {
                    if (Volatile.Read(ref sessionGeneration) != myGen) return;
                    var events = lineBuffer.Append(chunk);
                    foreach (var evt in events)
                    {
                        if (MuseNodeProtocol.IsUnpairedEvent(evt, ep.ClientId))
                        {
                            Interlocked.Exchange(ref unpairedFlag, 1);
                            streamClosedTcs.TrySetResult("unpaired");
                            return;
                        }
                        var notice = MuseNodeProtocol.TryGetServiceNoticeCode(evt);
                        if (notice is 1001 or 1006 or 1012)
                        {
                            streamClosedTcs.TrySetResult("vm_restart_" + notice);
                            return;
                        }
                        var invoke = MuseNodeProtocol.TryParseClientInvoke(evt);
                        if (invoke != null && tracker.TryAcquireWorker())
                        {
                            _ = Task.Run(async () =>
                            {
                                try { await HandleInvokeAsync(noise, ep, invoke, myGen, connGen, ct).ConfigureAwait(false); }
                                finally { tracker.ReleaseWorker(); }
                            }, CancellationToken.None);
                        }
                    }
                },
                endReason => streamClosedTcs.TrySetResult(endReason ?? "ended"),
                openTimeoutMs: 20_000,
                ct: ct).ConfigureAwait(false);

            if (!subRes.Ok)
            {
                var err = $"浏览器节点订阅失败: {subRes.Error ?? ("HTTP " + subRes.Status)}";
                if (Volatile.Read(ref sessionGeneration) == myGen)
                    SetState(MuseNodeConnectionState.Failed, err);
                return (SessionEndReason.Disconnected, err);
            }
            subscribeStreamId = sid;

            // 5. /chat/subscribe 就绪后二次 POST /client/register-capabilities 认领活跃流（触发 VM 下发 inventory 与策略）
            var regResp = await noise.RequestOnOpenAsync(
                "POST",
                MuseNodeProtocol.PathRegisterCapabilities,
                "application/json",
                regPayloadBytes,
                ct,
                allowReconnect: false).ConfigureAwait(false);

            if (!regResp.Ok)
            {
                var err = $"注册浏览器端点失败: {regResp.Error ?? ("HTTP " + regResp.Status)}";
                if (Volatile.Read(ref sessionGeneration) == myGen)
                    SetState(MuseNodeConnectionState.Failed, err);
                return (SessionEndReason.Disconnected, err);
            }

            if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
                return (SessionEndReason.Disconnected, null);

            var (accepted, rejected) = MuseNodeProtocol.ParseRegisterCapabilitiesResponse(
                regResp.Text(), new[] { BrowserEndpointV1Engine.CommandId });
            var isAccepted = accepted.Contains(BrowserEndpointV1Engine.CommandId, StringComparer.Ordinal)
                && !rejected.Contains(BrowserEndpointV1Engine.CommandId, StringComparer.Ordinal);
            endpointAccepted = isAccepted;

            if (!isAccepted)
            {
                SetState(MuseNodeConnectionState.Failed, "当前账号 VM 拒绝了 browser.endpoint.v1 能力");
                return (SessionEndReason.Disconnected, "rejected");
            }

            SetState(MuseNodeConnectionState.Registered, $"Muse 浏览器节点已在线 (browser.endpoint.v1 · 代理: {noise.ProxyMode})");

            // 3. 心跳与断线监听
            string? disconnectDetail = null;
            while (!ct.IsCancellationRequested && Volatile.Read(ref sessionGeneration) == myGen && !streamClosedTcs.Task.IsCompleted)
            {
                var delayTask = Task.Delay(KeepaliveIntervalMs, ct);
                var done = await Task.WhenAny(streamClosedTcs.Task, delayTask).ConfigureAwait(false);
                if (done == streamClosedTcs.Task)
                {
                    disconnectDetail = await streamClosedTcs.Task.ConfigureAwait(false);
                    break;
                }

                var pingBody = Encoding.UTF8.GetBytes("{\"presence\":\"away\"}");
                var pingResp = await noise.RequestOnOpenAsync("POST", MuseNodeProtocol.PathPing, "application/json", pingBody, ct, allowReconnect: false).ConfigureAwait(false);
                if (!pingResp.Ok)
                {
                    disconnectDetail = $"心跳失败 ({pingResp.Error ?? ("HTTP " + pingResp.Status)})";
                    break;
                }
            }

            if (Volatile.Read(ref unpairedFlag) != 0)
                return (SessionEndReason.Unpaired, "unpaired");
            return (SessionEndReason.WasRegistered, disconnectDetail);
        }
        finally
        {
            Interlocked.CompareExchange(ref activeNoise, null, noise);
            Interlocked.Exchange(ref subscribeStreamId, 0);
        }
    }

    private async Task HandleInvokeAsync(
        NativeNoiseClient noise,
        MuseNodeEndpointConfig ep,
        MuseNodeInvokeEnvelope invoke,
        long myGen,
        int connGen,
        CancellationToken ct)
    {
        if (Volatile.Read(ref sessionGeneration) != myGen) return;
        if (!TryClaimInvokeId(invoke.InvokeId)) return;

        if (!string.Equals(invoke.Command, BrowserEndpointV1Engine.CommandId, StringComparison.Ordinal))
        {
            await DeliverFailureAsync(noise, invoke.InvokeId, "unsupported_command", $"Unsupported command: {invoke.Command}", ct).ConfigureAwait(false);
            return;
        }

        if (Interlocked.Increment(ref inFlightCount) > MaxInvocationsInFlight)
        {
            Interlocked.Decrement(ref inFlightCount);
            await DeliverFailureAsync(noise, invoke.InvokeId, "busy", "The browser is handling other commands. Try again later.", ct).ConfigureAwait(false);
            return;
        }

        try
        {
            var rawParams = !string.IsNullOrWhiteSpace(invoke.RawParamsJson)
                ? invoke.RawParamsJson
                : invoke.Args.ToJsonString();

            var reply = await engine.ExecuteInvokeAsync(rawParams, ep.ClientId, connGen, ct).ConfigureAwait(false);
            Interlocked.Increment(ref invocationsServed);

            if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
                return;

            if (!reply.TransportOk)
            {
                await DeliverFailureAsync(
                    noise,
                    invoke.InvokeId,
                    reply.ErrorCode ?? "invalid_arguments",
                    reply.ErrorMessage ?? "Invalid browser request.",
                    ct).ConfigureAwait(false);
                return;
            }

            if (Encoding.UTF8.GetByteCount(reply.PayloadJson) > MaxResultBytes)
            {
                await DeliverFailureAsync(noise, invoke.InvokeId, "too_large", "Browser result exceeded maximum payload size.", ct).ConfigureAwait(false);
                return;
            }

            await DeliverSuccessAsync(noise, invoke.InvokeId, reply.PayloadJson, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Volatile.Read(ref sessionGeneration) == myGen && !ct.IsCancellationRequested)
                await DeliverFailureAsync(noise, invoke.InvokeId, "result_unavailable", ex.Message, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref inFlightCount);
        }
    }

    private static async Task DeliverSuccessAsync(NativeNoiseClient noise, string invokeId, string payloadJson, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["invoke_id"] = invokeId,
            ["ok"] = true,
            ["payload_json"] = payloadJson,
        };
        await PostInvokeResultWithRetryAsync(noise, body, ct).ConfigureAwait(false);
    }

    private static async Task DeliverFailureAsync(NativeNoiseClient noise, string invokeId, string code, string message, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["invoke_id"] = invokeId,
            ["ok"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        await PostInvokeResultWithRetryAsync(noise, body, ct).ConfigureAwait(false);
    }

    private static async Task PostInvokeResultWithRetryAsync(NativeNoiseClient noise, JsonObject body, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (ct.IsCancellationRequested || !noise.IsConnected) return;
            try
            {
                var resp = await noise.RequestOnOpenAsync("POST", MuseNodeProtocol.PathInvokeResult, "application/json", bytes, ct, allowReconnect: false).ConfigureAwait(false);
                if (resp.Ok) return;
            }
            catch { }
            if (attempt < 3)
            {
                try { await Task.Delay(400 * attempt, ct).ConfigureAwait(false); }
                catch { return; }
            }
        }
    }

    private bool TryClaimInvokeId(string id)
    {
        lock (stateLock)
        {
            if (!seenInvokeIds.Add(id)) return false;
            seenInvokeOrder.Enqueue(id);
            while (seenInvokeOrder.Count > RememberedInvokeIds)
            {
                var old = seenInvokeOrder.Dequeue();
                seenInvokeIds.Remove(old);
            }
            return true;
        }
    }

    private void SetState(MuseNodeConnectionState state, string msg)
    {
        Volatile.Write(ref stateCode, (int)state);
        StatusMessage = msg;
        StateChanged?.Invoke(state, msg);
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await StopAsync(resetEngine: true).ConfigureAwait(false);
    }
}
