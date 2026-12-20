using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuseLauncher.Core;

public enum MuseNodeConnectionState
{
    Stopped = 0,
    Connecting = 1,
    Registered = 2,
    Reconnecting = 3,
    Unpaired = 4,
    Failed = 5,
}

public sealed record MuseNodeInvokeEnvelope(
    string InvokeId,
    string Command,
    JsonObject Args,
    int? ServerTimeoutMs);

/// <summary>
/// 复刻 Muse.Core.Node.EventLineBuffer：从 /chat/subscribe 长连接字节流安全切分 NDJSON（亦兼容 SSE data: 前缀）。
/// </summary>
public sealed class MuseEventLineBuffer
{
    public const int MaxEventBytes = 16 * 1024 * 1024;
    public const int MaxLinesPerChunk = 4096;

    private readonly MemoryStream lineBuf = new();
    private bool discarding;

    public List<JsonObject> Append(ReadOnlySpan<byte> chunk)
    {
        var events = new List<JsonObject>();
        var linesInChunk = 0;
        for (var i = 0; i < chunk.Length; i++)
        {
            var b = chunk[i];
            if (b == (byte)'\n')
            {
                linesInChunk++;
                if (linesInChunk > MaxLinesPerChunk)
                {
                    Reset();
                    break;
                }
                TryEmitLine(events);
                lineBuf.SetLength(0);
                discarding = false;
                continue;
            }
            if (discarding) continue;
            if (lineBuf.Length >= MaxEventBytes)
            {
                discarding = true;
                lineBuf.SetLength(0);
                continue;
            }
            lineBuf.WriteByte(b);
        }
        return events;
    }

    public void Reset()
    {
        lineBuf.SetLength(0);
        discarding = false;
    }

    private void TryEmitLine(List<JsonObject> output)
    {
        if (discarding || lineBuf.Length == 0) return;
        var text = Encoding.UTF8.GetString(lineBuf.GetBuffer(), 0, (int)lineBuf.Length).Trim();
        if (text.Length == 0) return;
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            text = text[5..].Trim();
        if (text.Length < 2 || text[0] != '{' || text[^1] != '}') return;
        try
        {
            if (JsonNode.Parse(text) is JsonObject obj)
                output.Add(obj);
        }
        catch { }
    }
}

/// <summary>
/// 复刻 Muse_6.20.0.0-Windows (Muse.Core.Node.NodeProtocol) 的官方节点协议帧构造与解析器。
/// </summary>
public static class MuseNodeProtocol
{
    public const string PlatformWindows = "windows";
    public const string PlatformAndroid = "android";
    public const string ClientVersion = "6.20.0.0";
    public const int MaxInvokeIdLength = 256;
    public const int MaxResultBytes = 16_711_680;

    public const string PathChatSubscribe = "/chat/subscribe";
    public const string PathRegisterCapabilities = "/client/register-capabilities";
    public const string PathInvokeResult = "/client/invoke-result";
    public const string PathPing = "/api/ping";
    public const string PathUnpair = "/nodes/unpair";

    private static readonly HashSet<string> EnvelopeKeys = new(StringComparer.Ordinal)
    {
        "request_id", "invoke_id", "command_id", "node_id", "client_id", "idempotency_key", "timeout_ms", "command",
    };

    public static JsonObject BuildRegisterCapabilitiesPayload(
        string clientId,
        string displayName,
        string platform = PlatformWindows,
        string version = ClientVersion,
        string? homeHint = null,
        bool allowlistOnly = false,
        IReadOnlyList<string>? allowedFolders = null,
        JsonObject? extraDeviceCommands = null)
    {
        var deviceCommands = LocalFilesCommandEngine.BuildOfficialDeviceCommandsJson(homeHint, allowlistOnly, allowedFolders);
        if (extraDeviceCommands != null)
        {
            foreach (var kv in extraDeviceCommands)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    deviceCommands[kv.Key] = kv.Value.DeepClone();
            }
        }

        return new JsonObject
        {
            ["client_id"] = clientId,
            ["platform"] = platform,
            ["display_name"] = string.IsNullOrWhiteSpace(displayName) ? "Windows PC" : displayName.Trim(),
            ["version"] = version,
            ["device_metadata"] = new JsonObject
            {
                ["device_family"] = "PC",
                ["model_id"] = "PC",
                ["is_wakeup_supported"] = false,
                ["delivery_app"] = "hatch",
            },
            ["enabled_permissions"] = new JsonArray(),
            ["capabilities"] = new JsonObject
            {
                ["data_sources"] = new JsonObject(),
                ["device_commands"] = deviceCommands,
                ["hatch_app_commands"] = new JsonObject(),
            },
        };
    }

    /// <summary>
    /// 解析 /client/register-capabilities 响应体中的 rejected_ids（兼容根级与 result 子对象），
    /// 准确计算服务端实际接受的 device_commands 列表与被拒命令集合。
    /// </summary>
    public static (IReadOnlyList<string> AcceptedIds, IReadOnlyList<string> RejectedIds) ParseRegisterCapabilitiesResponse(
        string? responseText,
        IEnumerable<string> advertisedCommandIds)
    {
        var advertised = advertisedCommandIds?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? new List<string>();
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(responseText))
        {
            try
            {
                if (JsonNode.Parse(responseText) is JsonObject root)
                {
                    var src = root["result"] as JsonObject ?? root;
                    if (src["rejected_ids"] is JsonArray rejArr)
                    {
                        foreach (var item in rejArr)
                        {
                            if (item is JsonValue jv && jv.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
                                rejected.Add(id.Trim());
                        }
                    }
                }
            }
            catch { }
        }
        var accepted = advertised.Where(id => !rejected.Contains(id)).ToList();
        return (accepted, rejected.ToList());
    }

    public static MuseNodeInvokeEnvelope? TryParseClientInvoke(JsonObject evt)
    {
        if (evt == null) return null;
        var type = GetStr(evt, "type");
        var eventName = GetStr(evt, "event");
        var methodName = GetStr(evt, "method");

        JsonObject? payload = null;
        if (string.Equals(eventName, "client.invoke", StringComparison.Ordinal))
            payload = evt["payload"] as JsonObject ?? evt["params"] as JsonObject;
        else if (string.Equals(methodName, "client.invoke", StringComparison.Ordinal))
            payload = evt["params"] as JsonObject ?? evt["payload"] as JsonObject;
        else if (string.Equals(type, "event", StringComparison.Ordinal) && string.Equals(eventName, "client.invoke", StringComparison.Ordinal))
            payload = evt["payload"] as JsonObject;

        if (payload == null) return null;

        var invokeId = FirstNonEmpty(GetStr(payload, "invoke_id"), GetStr(payload, "request_id"), GetStr(evt, "id"));
        var command = FirstNonEmpty(GetStr(payload, "command"), GetStr(payload, "command_id"));
        if (string.IsNullOrWhiteSpace(invokeId) || invokeId.Length > MaxInvokeIdLength || string.IsNullOrWhiteSpace(command))
            return null;

        var args = new JsonObject();
        var paramsJsonStr = GetStr(payload, "params_json");
        if (!string.IsNullOrWhiteSpace(paramsJsonStr))
        {
            try
            {
                if (JsonNode.Parse(paramsJsonStr) is JsonObject parsed)
                {
                    foreach (var kv in parsed)
                        args[kv.Key] = kv.Value?.DeepClone();
                }
            }
            catch { }
        }
        else if (payload["params"] is JsonObject nestedParams)
        {
            foreach (var kv in nestedParams)
                args[kv.Key] = kv.Value?.DeepClone();
        }
        else
        {
            foreach (var kv in payload)
            {
                if (!EnvelopeKeys.Contains(kv.Key))
                    args[kv.Key] = kv.Value?.DeepClone();
            }
        }

        int? timeoutMs = null;
        if (payload["timeout_ms"] is JsonValue tv && tv.TryGetValue<int>(out var tm) && tm > 0)
            timeoutMs = tm;

        return new MuseNodeInvokeEnvelope(invokeId, command, args, timeoutMs);
    }

    public static bool IsUnpairedEvent(JsonObject evt, string ownClientId)
    {
        if (evt == null) return false;
        if (!string.Equals(GetStr(evt, "event"), "node.unpaired", StringComparison.Ordinal)) return false;
        var payload = evt["payload"] as JsonObject;
        var targetId = payload != null ? GetStr(payload, "node_id") : "";
        return string.IsNullOrEmpty(targetId) || string.Equals(targetId, ownClientId, StringComparison.OrdinalIgnoreCase);
    }

    public static int? TryGetServiceNoticeCode(JsonObject evt)
    {
        if (evt == null || !string.Equals(GetStr(evt, "event"), "service.notice", StringComparison.Ordinal)) return null;
        if (evt["payload"] is JsonObject p && p["code"] is JsonValue v && v.TryGetValue<int>(out var code))
            return code;
        return null;
    }

    public static JsonObject BuildInvokeResultPayload(
        string clientId,
        string invokeId,
        string command,
        LocalFileCommandResult result)
    {
        var env = new JsonObject
        {
            ["client_id"] = clientId,
            ["invoke_id"] = invokeId,
            ["command"] = command,
            ["ok"] = result.Ok,
        };

        if (result.Ok)
        {
            var payload = result.Payload ?? new JsonObject { ["ok"] = true };
            env["payload_json"] = payload.ToJsonString();
            if (result.Files != null && result.Files.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var f in result.Files)
                {
                    arr.Add(new JsonObject
                    {
                        ["name"] = f.Name,
                        ["mime_type"] = f.MimeType,
                        ["data_base64"] = Convert.ToBase64String(f.Data),
                    });
                }
                env["files"] = arr;
            }
        }
        else
        {
            env["error"] = new JsonObject
            {
                ["code"] = string.IsNullOrWhiteSpace(result.ErrorCode) ? "internal_error" : result.ErrorCode,
                ["message"] = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "The command failed." : result.ErrorMessage,
            };
        }

        if (Encoding.UTF8.GetByteCount(env.ToJsonString()) > MaxResultBytes)
        {
            return new JsonObject
            {
                ["client_id"] = clientId,
                ["invoke_id"] = invokeId,
                ["command"] = command,
                ["ok"] = false,
                ["error"] = new JsonObject
                {
                    ["code"] = "too_large",
                    ["message"] = "The result was too large to send.",
                },
            };
        }
        return env;
    }

    private static string GetStr(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<string>(out var s) ? (s ?? "") : "";

    private static string FirstNonEmpty(params string[] vals)
        => vals.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
}

/// <summary>
/// 复用活跃的 NativeNoiseClient 隧道执行 files.upload (/fs/upload) 与 files.download (/fs/stat + /fs/raw Range) 双向文件传输。
/// </summary>
internal sealed class NoiseVmFileTransferBridge : IVmFileTransferBridge
{
    private const int DownloadRangeBytes = 8 * 1024 * 1024;
    private readonly NativeNoiseClient noise;
    private readonly string bearerJwt;

    public NoiseVmFileTransferBridge(NativeNoiseClient noise, string bearerJwt)
    {
        this.noise = noise;
        this.bearerJwt = bearerJwt;
    }

    public async Task<(bool Ok, string? UploadedPath, long BytesWritten, string? Error)> UploadFileToVmAsync(
        string localFilePath, string originalName, CancellationToken ct)
    {
        var safeName = JarvisFsClient.SanitizeFilename(string.IsNullOrWhiteSpace(originalName) ? "file" : originalName);
        var targetPath = $"uploads/{Guid.NewGuid():N}/{safeName}";

        var r = await noise.UploadMultipartOnOpenAsync("/fs/upload", targetPath, localFilePath, overwrite: false, optimisticForSend: false, null, ct, allowReconnect: false).ConfigureAwait(false);
        if (!r.Ok)
        {
            r = await noise.UploadViaFsWriteOnOpenAsync(targetPath, localFilePath, overwrite: false, null, ct, allowReconnect: false).ConfigureAwait(false);
        }
        if (!r.Ok)
            return (false, null, 0, r.Error ?? $"HTTP {r.Status}");

        var outPath = targetPath;
        var bytesWritten = r.BytesTransferred;
        try
        {
            if (JsonNode.Parse(r.Text()) is JsonObject obj)
            {
                if (obj["path"] is JsonValue pv && pv.TryGetValue<string>(out var p) && !string.IsNullOrWhiteSpace(p))
                    outPath = p;
                else if (obj["result"] is JsonObject resObj && resObj["path"] is JsonValue rpv && rpv.TryGetValue<string>(out var rp) && !string.IsNullOrWhiteSpace(rp))
                    outPath = rp;
                if (obj["bytes_written"] is JsonValue bv && bv.TryGetValue<long>(out var bw))
                    bytesWritten = bw;
            }
        }
        catch { }

        return (true, outPath, bytesWritten, null);
    }

    public async Task<(bool Ok, byte[]? Data, string? ErrorCode, string? ErrorMessage)> DownloadFileFromVmAsync(
        string vmPath, long maxBytes, CancellationToken ct)
    {
        var authHeaders = string.IsNullOrWhiteSpace(bearerJwt)
            ? null
            : new List<(string, string)> { ("Authorization", "Bearer " + bearerJwt) };

        var statBody = Encoding.UTF8.GetBytes(new JsonObject { ["path"] = vmPath }.ToJsonString());
        var statResp = await noise.RequestOnOpenWithHeadersAsync("POST", "/fs/stat", "application/json", statBody, authHeaders, ct, allowReconnect: false).ConfigureAwait(false);
        if (statResp.Status == 404)
            return (false, null, "not_found", "No file at that path on the VM.");
        if (!statResp.Ok)
            return (false, null, "temporarily_unavailable", statResp.Error ?? $"VM stat failed (HTTP {statResp.Status})");

        long size = -1;
        string kind = "";
        try
        {
            if (JsonNode.Parse(statResp.Text()) is JsonObject obj)
            {
                var src = obj["result"] as JsonObject ?? obj;
                if (src["kind"] is JsonValue kv && kv.TryGetValue<string>(out var k)) kind = k ?? "";
                if (src["size"] is JsonValue sv && sv.TryGetValue<long>(out var sz)) size = sz;
            }
        }
        catch { }

        if (!string.Equals(kind, "file", StringComparison.OrdinalIgnoreCase))
            return (false, null, "invalid_params", "That VM path is not a regular file.");
        if (size < 0 || size > maxBytes)
            return (false, null, "invalid_params", $"That file is over {maxBytes / (1024 * 1024)} MB, too large to download.");
        if (size == 0)
            return (true, Array.Empty<byte>(), null, null);

        var escaped = string.Join('/', vmPath.Split('/').Select(Uri.EscapeDataString));
        var rawPath = "/fs/raw/" + escaped;

        var buf = new byte[size];
        long offset = 0;
        while (offset < size)
        {
            var end = Math.Min(size - 1, offset + DownloadRangeBytes - 1);
            var headers = new List<(string, string)> { ("Range", $"bytes={offset}-{end}") };
            if (!string.IsNullOrWhiteSpace(bearerJwt))
                headers.Add(("Authorization", "Bearer " + bearerJwt));

            var resp = await noise.RequestOnOpenWithHeadersAsync("GET", rawPath, null, Array.Empty<byte>(), headers, ct, allowReconnect: false).ConfigureAwait(false);
            if (!resp.Ok && resp.Status != 206)
                return (false, null, "temporarily_unavailable", resp.Error ?? $"VM download failed (HTTP {resp.Status})");
            if (resp.Body == null || resp.Body.Length == 0)
                return (false, null, "temporarily_unavailable", "VM returned empty chunk.");

            // 若服务端忽略 Range 头返回完整 HTTP 200，严禁错位追加写坏文件
            if (resp.Status == 200)
            {
                if (resp.Body.Length != size)
                    return (false, null, "temporarily_unavailable", $"VM ignored Range and returned mismatched size ({resp.Body.Length} vs {size}).");
                Buffer.BlockCopy(resp.Body, 0, buf, 0, (int)size);
                offset = size;
                break;
            }

            var toCopy = (int)Math.Min(resp.Body.Length, size - offset);
            Buffer.BlockCopy(resp.Body, 0, buf, (int)offset, toCopy);
            offset += toCopy;
        }
        return (true, buf, null, null);
    }
}

public sealed record MuseNodeEndpointConfig(
    long AccountId,
    string AccountName,
    string ClientId,
    string EdgeBaseUrl,
    string VmId,
    string Jwt,
    string NotaryToken,
    string UserAgent,
    string RawProxy,
    string AcceptLanguage,
    string DisplayName = "");

/// <summary>
/// Windows 端原生 Muse 文件节点常驻客户端（复刻 Muse.Core.Node.NodeClient + NodeSupervisor）：
/// 经由 Noise XX 隧道订阅 /chat/subscribe、注册 13 项 files.* 能力、维持心跳与自动重连，
/// 实时执行 Muse VM 下发的 client.invoke 并将结果通过 /client/invoke-result 回执。
/// </summary>
public sealed class MuseFilesNodeClient : IAsyncDisposable
{
    private const int KeepaliveIntervalMs = 25_000;
    private const int MaxInvocationsInFlight = 16;
    private const int RememberedInvokeIds = 256;
    private const int MaxAuditEntries = 500;
    private static readonly TimeSpan TaskGrantDuration = TimeSpan.FromMinutes(5);

    private readonly Func<LocalFilesNodeConfig> configProvider;
    private readonly LocalFilesCommandEngine engine;
    private readonly object stateLock = new();
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim reregisterGate = new(1, 1);
    private readonly HashSet<string> seenInvokeIds = new(StringComparer.Ordinal);
    private readonly Queue<string> seenInvokeOrder = new();
    private readonly List<LocalFileAuditEntry> auditLog = new();
    private volatile bool retired;
    private volatile bool pendingReregister;

    /// <summary>
    /// 每会话引用计数跟踪器：锁内先校验未停止再原子递增计数，确保 StopCoreAsync 绝不在任一监控协程或在途
    /// HandleInvokeAsync 退出前提前 Dispose CancellationTokenSource。
    /// </summary>
    private sealed class SessionTracker
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cts = new();
        private readonly TaskCompletionSource<bool> drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int activeWorkers = 1; // 初始 1 归属 SupervisorLoopAsync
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

    private SessionTracker? activeSession;
    private NativeNoiseClient? activeNoise;
    private long subscribeStreamId;
    private int inFlightCount;
    private long sessionGeneration;
    private int stateCode = (int)MuseNodeConnectionState.Stopped;
    private int invocationsServed;
    private DateTimeOffset taskGrantUntilUtc = DateTimeOffset.MinValue;
    private MuseNodeEndpointConfig? currentEndpoint;

    public MuseNodeConnectionState State => (MuseNodeConnectionState)Volatile.Read(ref stateCode);
    public string StatusMessage { get; private set; } = "未连接";
    public int RegisteredCommandCount { get; private set; }
    public int AcceptedBrowserCommandCount { get; private set; }
    public IReadOnlyList<string> RejectedBrowserCommandIds { get; private set; } = Array.Empty<string>();
    public int InvocationsServed => Volatile.Read(ref invocationsServed);
    public long ActiveAccountId => currentEndpoint?.AccountId ?? -1;
    public string ActiveAccountName => currentEndpoint?.AccountName ?? "";
    public string ActiveProxy => currentEndpoint?.RawProxy ?? "";
    public string ActiveClientId => currentEndpoint?.ClientId ?? "";
    public LocalFilesCommandEngine Engine => engine;

    public event Action<MuseNodeConnectionState, string>? StateChanged;
    public event Action<LocalFileAuditEntry>? AuditLogged;
    public event Action? TaskGrantChanged;

    /// <summary>当需要人工审批写/删等操作时由 UI 注入异步审批器；未注入时默认拒绝需审批的操作。</summary>
    public Func<LocalFileApprovalRequest, CancellationToken, Task<LocalFileApprovalDecision>>? ApprovalHandler { get; set; }

    /// <summary>可选的本地外部浏览器桥接器：仅对当前共享了标签页的绑定账号动态注册与执行 browser.* 命令。</summary>
    public IMuseBrowserCommandBridge? BrowserBridge { get; set; }

    public MuseFilesNodeClient(Func<LocalFilesNodeConfig> configProvider, LocalFilesCommandEngine? customEngine = null)
    {
        this.configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        engine = customEngine ?? new LocalFilesCommandEngine(new LocalFilesPolicy(configProvider));
    }

    public IReadOnlyList<LocalFileAuditEntry> GetAuditLog()
    {
        lock (stateLock) return auditLog.ToArray();
    }

    public void ClearAuditLog()
    {
        lock (stateLock) auditLog.Clear();
    }

    public void RevokeTaskGrant()
    {
        bool had;
        lock (stateLock)
        {
            had = DateTimeOffset.UtcNow < taskGrantUntilUtc;
            taskGrantUntilUtc = DateTimeOffset.MinValue;
        }
        if (had) TaskGrantChanged?.Invoke();
    }

    public bool IsTaskGrantActive
    {
        get { lock (stateLock) return DateTimeOffset.UtcNow < taskGrantUntilUtc; }
    }

    public bool IsRetired => retired;

    public async Task StartAsync(
        MuseNodeEndpointConfig endpoint,
        Func<CancellationToken, Task<MuseNodeEndpointConfig?>>? endpointRefresher = null,
        Func<bool>? canStart = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        // 获取锁前快速剪枝，避免迟到旧代数请求排队拖慢新连接
        if (retired || (canStart != null && !canStart())) return;
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // 进入 lifecycleGate 后、StopCoreAsync() 之前必先验 canStart，杜绝旧代数请求把新代数活跃连接杀掉
            if (retired || (canStart != null && !canStart())) return;
            await StopCoreAsync().ConfigureAwait(false);
            // StopCoreAsync 最长等待 3s，返回后再次复验 retired 与调用方最新 epoch/ForceProxy/代理一致性
            if (retired || (canStart != null && !canStart()))
                return;
            if (string.IsNullOrWhiteSpace(endpoint.VmId) || string.IsNullOrWhiteSpace(endpoint.Jwt))
            {
                SetState(MuseNodeConnectionState.Failed, "当前账号尚未捕获到 Muse VM 凭据（请在主窗口打开对话页等待就绪）");
                return;
            }
            RevokeTaskGrant();
            pendingReregister = false;
            currentEndpoint = endpoint;
            var myGen = Interlocked.Increment(ref sessionGeneration);
            var tracker = new SessionTracker();
            activeSession = tracker;
            SetState(MuseNodeConnectionState.Connecting, $"正在连接 Muse VM ({endpoint.VmId[..Math.Min(8, endpoint.VmId.Length)]}…)");
            _ = Task.Run(() => SupervisorLoopAsync(endpoint, endpointRefresher, myGen, tracker), CancellationToken.None);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    /// <summary>停机并永久标记退休：阻止任何迟到竞态的 StartAsync 在已被移出连接池的孤立客户端上启动僵尸监督循环。</summary>
    public async Task StopAndRetireAsync()
    {
        retired = true;
        await lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycleGate.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        Interlocked.Increment(ref sessionGeneration);
        RevokeTaskGrant();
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
            try { await drainedTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch { }
        }
        currentEndpoint = null;
        RegisteredCommandCount = 0;
        AcceptedBrowserCommandCount = 0;
        RejectedBrowserCommandIds = Array.Empty<string>();
        SetState(MuseNodeConnectionState.Stopped, "已停止本地文件节点");
    }

    private static string ResolveDisplayName(MuseNodeEndpointConfig ep)
        => !string.IsNullOrWhiteSpace(ep.DisplayName) ? ep.DisplayName.Trim() : $"Windows PC ({Environment.MachineName})";

    /// <summary>串行重推 capabilities（Connecting/Reconnecting 期间自动暂存待注册后补发；内置 15s 超时上限与全异常兜底）。</summary>
    public async Task<bool> ReregisterCapabilitiesAsync(CancellationToken ct = default, int staggerDelayMs = 0)
    {
        if (retired) return false;
        var st = State;
        if (st is MuseNodeConnectionState.Connecting or MuseNodeConnectionState.Reconnecting)
        {
            pendingReregister = true;
            return false;
        }
        if (st != MuseNodeConnectionState.Registered) return false;
        if (staggerDelayMs > 0)
        {
            try { await Task.Delay(staggerDelayMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }

        var entered = false;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await reregisterGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            entered = true;
            if (retired || State != MuseNodeConnectionState.Registered) return false;
            var noise = activeNoise;
            var ep = currentEndpoint;
            if (noise == null || ep == null) return false;
            pendingReregister = false;
            var snap = engine.Policy.CaptureSnapshot();
            var browserCmds = BrowserBridge?.BuildDeviceCommandsForAccount(ep.AccountId);
            var regPayload = MuseNodeProtocol.BuildRegisterCapabilitiesPayload(
                ep.ClientId,
                ResolveDisplayName(ep),
                MuseNodeProtocol.PlatformWindows,
                MuseNodeProtocol.ClientVersion,
                engine.Policy.HomeDirectory,
                snap.ScopeMode == LocalFilesScopeMode.AllowlistOnly,
                snap.DisplayAllowedDirs,
                browserCmds);
            var advertisedIds = (regPayload["capabilities"]?["device_commands"] as JsonObject)?.Select(kv => kv.Key).ToList()
                ?? new List<string>();
            var resp = await noise.RequestOnOpenAsync(
                "POST",
                MuseNodeProtocol.PathRegisterCapabilities,
                "application/json",
                Encoding.UTF8.GetBytes(regPayload.ToJsonString()),
                timeoutCts.Token,
                allowReconnect: false).ConfigureAwait(false);
            if (resp.Ok)
            {
                UpdateCapabilityRegistrationStats(resp.Text(), advertisedIds, noise.ProxyMode);
            }
            return resp.Ok;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (entered) reregisterGate.Release();
        }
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
                            RegisteredCommandCount = 0;
                            AcceptedBrowserCommandCount = 0;
                            RejectedBrowserCommandIds = Array.Empty<string>();
                            RevokeTaskGrant();
                            SetState(MuseNodeConnectionState.Stopped, "账号凭据或代理策略已变化，已停止本地文件节点自动重连");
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
                            RegisteredCommandCount = 0;
                            AcceptedBrowserCommandCount = 0;
                            RejectedBrowserCommandIds = Array.Empty<string>();
                            RevokeTaskGrant();
                            SetState(MuseNodeConnectionState.Unpaired, "服务端已移除此节点配对，需重新手动连接");
                        }
                        return;
                    }
                    if (ct.IsCancellationRequested || Volatile.Read(ref sessionGeneration) != myGen) return;
                    backoffSeconds = outcome == SessionEndReason.WasRegistered ? 2 : Math.Min(30, backoffSeconds * 2);
                    var reasonText = string.IsNullOrWhiteSpace(detail) ? "连接已断开" : detail;
                    SetState(MuseNodeConnectionState.Reconnecting, $"{reasonText}，{backoffSeconds}s 后自动重连…");
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref sessionGeneration) != myGen) return;
                    backoffSeconds = Math.Min(30, backoffSeconds * 2);
                    SetState(MuseNodeConnectionState.Reconnecting, $"连接异常（{ex.Message}），{backoffSeconds}s 后重试…");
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

    private async Task<(SessionEndReason Reason, string? Detail)> RunSingleSessionAsync(MuseNodeEndpointConfig ep, long myGen, SessionTracker tracker)
    {
        var ct = tracker.Token;
        if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
            return (SessionEndReason.Disconnected, null);

        SetState(MuseNodeConnectionState.Connecting, "正在建立 Noise XX 加密隧道…");
        await using var noise = new NativeNoiseClient(
            ep.EdgeBaseUrl, ep.VmId, ep.Jwt, ep.NotaryToken, ep.UserAgent, ep.RawProxy, ep.AcceptLanguage,
            timeoutMs: 120_000,
            appId: NativeNoiseClient.OfficialNodeAppId,
            appVersion: NativeNoiseClient.OfficialNodeAppVersion);

        if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
            return (SessionEndReason.Disconnected, null);
        activeNoise = noise;
        var streamClosedTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unpairedFlag = 0;
        var lineBuffer = new MuseEventLineBuffer();
        var vmBridge = new NoiseVmFileTransferBridge(noise, ep.Jwt);

        try
        {
            await noise.ConnectAsync(ct).ConfigureAwait(false);
            if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
                return (SessionEndReason.Disconnected, null);

            // 1. POST /chat/subscribe 开启长连接事件流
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
                                try { await HandleInvokeAsync(noise, vmBridge, ep, invoke, myGen, ct).ConfigureAwait(false); }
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
                var err = $"订阅 /chat/subscribe 失败: {subRes.Error ?? ("HTTP " + subRes.Status)}";
                if (Volatile.Read(ref sessionGeneration) == myGen)
                    SetState(MuseNodeConnectionState.Failed, err);
                return (SessionEndReason.Disconnected, err);
            }
            subscribeStreamId = sid;

            // 2. POST /client/register-capabilities 注册 files.* 与（若当前账号已共享标签的）browser.* 工具，受 reregisterGate 串行保护
            NativeNoiseClient.HttpResult regResp;
            List<string> advertisedIds;
            await reregisterGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                pendingReregister = false;
                var regSnap = engine.Policy.CaptureSnapshot();
                var browserCmds = BrowserBridge?.BuildDeviceCommandsForAccount(ep.AccountId);
                var regPayload = MuseNodeProtocol.BuildRegisterCapabilitiesPayload(
                    ep.ClientId,
                    ResolveDisplayName(ep),
                    MuseNodeProtocol.PlatformWindows,
                    MuseNodeProtocol.ClientVersion,
                    engine.Policy.HomeDirectory,
                    regSnap.ScopeMode == LocalFilesScopeMode.AllowlistOnly,
                    regSnap.DisplayAllowedDirs,
                    browserCmds);
                advertisedIds = (regPayload["capabilities"]?["device_commands"] as JsonObject)?.Select(kv => kv.Key).ToList()
                    ?? new List<string>();

                regResp = await noise.RequestOnOpenAsync(
                    "POST",
                    MuseNodeProtocol.PathRegisterCapabilities,
                    "application/json",
                    Encoding.UTF8.GetBytes(regPayload.ToJsonString()),
                    ct,
                    allowReconnect: false).ConfigureAwait(false);
            }
            finally
            {
                reregisterGate.Release();
            }

            if (!regResp.Ok)
            {
                var err = $"注册本地文件节点失败: {regResp.Error ?? ("HTTP " + regResp.Status)}";
                if (Volatile.Read(ref sessionGeneration) == myGen)
                    SetState(MuseNodeConnectionState.Failed, err);
                return (SessionEndReason.Disconnected, err);
            }

            if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
                return (SessionEndReason.Disconnected, null);

            UpdateCapabilityRegistrationStats(regResp.Text(), advertisedIds, noise.ProxyMode);
            if (pendingReregister && tracker.TryAcquireWorker())
            {
                _ = Task.Run(async () =>
                {
                    try { await ReregisterCapabilitiesAsync(ct).ConfigureAwait(false); }
                    finally { tracker.ReleaseWorker(); }
                }, CancellationToken.None);
            }

            // 3. 心跳循环 + 等待流关闭（严格 allowReconnect=false，防止绕过 /chat/subscribe 僵尸连接）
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

                var pingBody = Encoding.UTF8.GetBytes("{\"presence\":\"active\"}");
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
        IVmFileTransferBridge vmBridge,
        MuseNodeEndpointConfig ep,
        MuseNodeInvokeEnvelope invoke,
        long myGen,
        CancellationToken ct)
    {
        if (Volatile.Read(ref sessionGeneration) != myGen) return;
        if (!TryClaimInvokeId(invoke.InvokeId)) return;
        if (Interlocked.Increment(ref inFlightCount) > MaxInvocationsInFlight)
        {
            Interlocked.Decrement(ref inFlightCount);
            var busy = LocalFileCommandResult.Fail("temporarily_unavailable", "Too many file operations in flight.");
            await DeliverInvokeResultAsync(noise, ep.ClientId, invoke, busy, ct).ConfigureAwait(false);
            return;
        }

        var sw = Stopwatch.StartNew();
        LocalFileCommandResult result;
        var targetPath = ExtractTargetForAudit(invoke.Args);
        try
        {
            if (LocalBrowserCommandCatalog.IsBrowserCommand(invoke.Command))
            {
                var bBridge = BrowserBridge;
                if (bBridge == null || !bBridge.CanAccountInvoke(ep.AccountId))
                {
                    result = LocalFileCommandResult.Fail(
                        "permission_denied",
                        "No shared local browser tab is connected for this account. Share a browser tab in Muse Launcher first.");
                }
                else
                {
                    result = await bBridge.ExecuteCommandForAccountAsync(
                        ep.AccountId, ep.AccountName, invoke.InvokeId, invoke.Command, invoke.Args, ct).ConfigureAwait(false);
                }
            }
            else
            {
                var cfg = configProvider().Clone();
                var needApproval = LocalFilesPolicy.RequiresApproval(invoke.Command, cfg, IsTaskGrantActive);
                if (needApproval)
                {
                    var handler = ApprovalHandler;
                    if (handler == null)
                    {
                        result = LocalFileCommandResult.Fail("permission_denied", "File operation requires user approval in Muse Launcher.");
                    }
                    else
                    {
                        var req = new LocalFileApprovalRequest(
                            invoke.InvokeId,
                            invoke.Command,
                            engine.DescribeAction(invoke.Command, invoke.Args),
                            invoke.Args.ToJsonString(),
                            invoke.Command == "files.delete",
                            ep.AccountId,
                            ep.AccountName);

                        using var approveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        approveCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp((invoke.ServerTimeoutMs ?? 90_000) / 1000 - 5, 15, 100)));
                        LocalFileApprovalDecision decision;
                        try
                        {
                            decision = await handler(req, approveCts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            decision = LocalFileApprovalDecision.Deny;
                        }

                        // 审批返回后复验 sessionGeneration，防止切号/断连后旧审批弹窗放行
                        if (Volatile.Read(ref sessionGeneration) != myGen || ct.IsCancellationRequested)
                        {
                            result = LocalFileCommandResult.Fail("cancelled", "Session changed before approval completed.");
                        }
                        else if (decision == LocalFileApprovalDecision.Deny)
                        {
                            result = LocalFileCommandResult.Fail("permission_denied", "The user declined this local file operation.");
                        }
                        else
                        {
                            if (decision == LocalFileApprovalDecision.AllowForTask && invoke.Command != "files.delete")
                            {
                                lock (stateLock) taskGrantUntilUtc = DateTimeOffset.UtcNow + TaskGrantDuration;
                                TaskGrantChanged?.Invoke();
                            }
                            result = await engine.ExecuteAsync(invoke.Command, invoke.Args, vmBridge, ct).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    result = await engine.ExecuteAsync(invoke.Command, invoke.Args, vmBridge, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            result = LocalFileCommandResult.Fail("internal_error", ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref inFlightCount);
        }

        sw.Stop();
        Interlocked.Increment(ref invocationsServed);
        var entry = new LocalFileAuditEntry(
            DateTimeOffset.UtcNow,
            invoke.Command,
            targetPath,
            result.Ok,
            result.Ok ? result.Summary : ($"{result.ErrorCode}: {result.ErrorMessage}"),
            sw.ElapsedMilliseconds,
            ep.AccountId,
            ep.AccountName);
        RecordAudit(entry);

        if (Volatile.Read(ref sessionGeneration) == myGen)
            await DeliverInvokeResultAsync(noise, ep.ClientId, invoke, result, ct).ConfigureAwait(false);
    }

    private static async Task DeliverInvokeResultAsync(
        NativeNoiseClient noise,
        string clientId,
        MuseNodeInvokeEnvelope invoke,
        LocalFileCommandResult result,
        CancellationToken ct)
    {
        var bodyObj = MuseNodeProtocol.BuildInvokeResultPayload(clientId, invoke.InvokeId, invoke.Command, result);
        var bytes = Encoding.UTF8.GetBytes(bodyObj.ToJsonString());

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
                try { await Task.Delay(500 * attempt, ct).ConfigureAwait(false); }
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

    private void RecordAudit(LocalFileAuditEntry entry)
    {
        lock (stateLock)
        {
            if (auditLog.Count >= MaxAuditEntries) auditLog.RemoveAt(0);
            auditLog.Add(entry);
        }
        AuditLogged?.Invoke(entry);
    }

    private void SetState(MuseNodeConnectionState state, string msg)
    {
        Volatile.Write(ref stateCode, (int)state);
        StatusMessage = msg;
        StateChanged?.Invoke(state, msg);
    }

    private void UpdateCapabilityRegistrationStats(string? responseText, IReadOnlyList<string> advertisedIds, string proxyMode)
    {
        var (accepted, rejected) = MuseNodeProtocol.ParseRegisterCapabilitiesResponse(responseText, advertisedIds);
        var browserAccepted = accepted.Count(LocalBrowserCommandCatalog.IsBrowserCommand);
        var browserRejected = rejected.Where(LocalBrowserCommandCatalog.IsBrowserCommand).ToList();
        var filesAccepted = accepted.Count(id => id.StartsWith("files.", StringComparison.OrdinalIgnoreCase));

        RegisteredCommandCount = accepted.Count;
        AcceptedBrowserCommandCount = browserAccepted;
        RejectedBrowserCommandIds = browserRejected;

        var summary = browserAccepted > 0
            ? $"已注册原生节点（{filesAccepted} files.* + {browserAccepted} browser.* 在线 · 代理: {proxyMode}）"
            : $"已注册原生文件节点（{filesAccepted} 项 files.* 工具在线 · 代理: {proxyMode}）";
        SetState(MuseNodeConnectionState.Registered, summary);
    }

    private static string ExtractTargetForAudit(JsonObject args)
    {
        foreach (var k in new[] { "path", "from_path", "vm_path", "paths_json", "url", "ref", "tab_id", "session_id" })
        {
            if (args.TryGetPropertyValue(k, out var n) && n is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s.Length > 120 ? s[..120] + "…" : s;
        }
        return "";
    }

    public async ValueTask DisposeAsync() => await StopAndRetireAsync().ConfigureAwait(false);
}

public sealed record MuseAccountNodeSnapshot(
    long AccountId,
    string AccountName,
    MuseNodeConnectionState State,
    string StatusMessage,
    int RegisteredCommandCount,
    bool IsTaskGrantActive,
    string ActiveProxy);

/// <summary>
/// 多账号并行本地文件节点连接池：每个账号拥有独立的 MuseFilesNodeClient（独立 Noise XX 隧道、
/// 独立代理租约、独立 5 分钟任务授权与重连退避），共享同一安全策略引擎与聚合审计流。
/// </summary>
public sealed class MuseFilesNodePool : IAsyncDisposable
{
    private const int MaxAggregatedAuditEntries = 500;

    private readonly Func<LocalFilesNodeConfig> configProvider;
    private readonly LocalFilesCommandEngine engine;
    private readonly object poolGate = new();
    private readonly Dictionary<long, MuseFilesNodeClient> clients = new();
    private readonly object auditGate = new();
    private readonly List<LocalFileAuditEntry> aggregatedAudit = new();
    private volatile bool disposed;

    public LocalFilesCommandEngine Engine => engine;

    /// <summary>统一审批回调（转发每个账号的独立 LocalFileApprovalRequest，携带 AccountId / AccountName）。</summary>
    public Func<LocalFileApprovalRequest, CancellationToken, Task<LocalFileApprovalDecision>>? ApprovalHandler { get; set; }

    private IMuseBrowserCommandBridge? browserBridge;

    /// <summary>可选的本地外部浏览器桥接器（注入给池内每个账号的 MuseFilesNodeClient，严格按 accountId 隔离）。</summary>
    public IMuseBrowserCommandBridge? BrowserBridge
    {
        get => Volatile.Read(ref browserBridge);
        set
        {
            Volatile.Write(ref browserBridge, value);
            lock (poolGate)
            {
                foreach (var c in clients.Values)
                    c.BrowserBridge = value;
            }
        }
    }

    public event Action<long, MuseNodeConnectionState, string>? AccountStateChanged;
    public event Action<LocalFileAuditEntry>? AuditLogged;
    public event Action<long>? AccountTaskGrantChanged;

    public MuseFilesNodePool(Func<LocalFilesNodeConfig> configProvider, LocalFilesCommandEngine? customEngine = null)
    {
        this.configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        engine = customEngine ?? new LocalFilesCommandEngine(new LocalFilesPolicy(configProvider));
    }

    public MuseFilesNodeClient? GetClient(long accountId)
    {
        lock (poolGate)
            return clients.TryGetValue(accountId, out var c) ? c : null;
    }

    public MuseFilesNodeClient GetOrCreateClient(long accountId)
    {
        lock (poolGate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(MuseFilesNodePool));
            if (clients.TryGetValue(accountId, out var existing) && !existing.IsRetired)
                return existing;
            var created = new MuseFilesNodeClient(configProvider, engine)
            {
                ApprovalHandler = (req, ct) =>
                {
                    var h = ApprovalHandler;
                    return h != null ? h(req, ct) : Task.FromResult(LocalFileApprovalDecision.Deny);
                },
                BrowserBridge = BrowserBridge,
            };
            created.StateChanged += (st, msg) => AccountStateChanged?.Invoke(accountId, st, msg);
            created.TaskGrantChanged += () => AccountTaskGrantChanged?.Invoke(accountId);
            created.AuditLogged += entry =>
            {
                lock (auditGate)
                {
                    if (aggregatedAudit.Count >= MaxAggregatedAuditEntries) aggregatedAudit.RemoveAt(0);
                    aggregatedAudit.Add(entry);
                }
                AuditLogged?.Invoke(entry);
            };
            clients[accountId] = created;
            return created;
        }
    }

    public MuseNodeConnectionState GetState(long accountId)
        => GetClient(accountId)?.State ?? MuseNodeConnectionState.Stopped;

    public string GetStatusMessage(long accountId)
        => GetClient(accountId)?.StatusMessage ?? "未连接";

    public string GetActiveProxy(long accountId)
        => GetClient(accountId)?.ActiveProxy ?? "";

    public bool IsAccountActive(long accountId)
        => GetState(accountId) is MuseNodeConnectionState.Registered
            or MuseNodeConnectionState.Connecting
            or MuseNodeConnectionState.Reconnecting;

    public int RegisteredCount
    {
        get
        {
            lock (poolGate)
                return clients.Values.Count(c => c.State == MuseNodeConnectionState.Registered);
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (poolGate)
                return clients.Values.Count(c => c.State is MuseNodeConnectionState.Registered
                    or MuseNodeConnectionState.Connecting
                    or MuseNodeConnectionState.Reconnecting);
        }
    }

    public bool AnyTaskGrantActive
    {
        get
        {
            lock (poolGate)
                return clients.Values.Any(c => c.IsTaskGrantActive);
        }
    }

    public IReadOnlyList<long> GetTrackedAccountIds()
    {
        lock (poolGate) return clients.Keys.ToList();
    }

    public IReadOnlyList<MuseAccountNodeSnapshot> GetSnapshots()
    {
        List<(long Id, MuseFilesNodeClient Client)> snap;
        lock (poolGate)
            snap = clients.Select(kv => (kv.Key, kv.Value)).ToList();
        return snap.Select(x => new MuseAccountNodeSnapshot(
            x.Id,
            x.Client.ActiveAccountName,
            x.Client.State,
            x.Client.StatusMessage,
            x.Client.RegisteredCommandCount,
            x.Client.IsTaskGrantActive,
            x.Client.ActiveProxy)).ToList();
    }

    public IReadOnlyList<LocalFileAuditEntry> GetAuditLog()
    {
        lock (auditGate) return aggregatedAudit.ToList();
    }

    public void ClearAuditLog()
    {
        lock (auditGate) aggregatedAudit.Clear();
        List<MuseFilesNodeClient> snap;
        lock (poolGate) snap = clients.Values.ToList();
        foreach (var c in snap) c.ClearAuditLog();
    }

    public Task StartAccountAsync(
        MuseNodeEndpointConfig ep,
        Func<CancellationToken, Task<MuseNodeEndpointConfig?>>? endpointRefresher = null,
        Func<bool>? canStart = null)
    {
        ArgumentNullException.ThrowIfNull(ep);
        MuseFilesNodeClient? client;
        lock (poolGate)
        {
            if (disposed) return Task.CompletedTask;
            client = GetOrCreateClient(ep.AccountId);
        }
        return client.StartAsync(ep, endpointRefresher, () => !disposed && !client.IsRetired && (canStart == null || canStart()));
    }

    public async Task StopAccountAsync(long accountId, bool remove = false)
    {
        MuseFilesNodeClient? client;
        lock (poolGate)
        {
            if (!clients.TryGetValue(accountId, out client)) return;
            if (remove) clients.Remove(accountId);
        }
        if (remove)
            await client.StopAndRetireAsync().ConfigureAwait(false);
        else
            await client.StopAsync().ConfigureAwait(false);
    }

    public async Task StopAllAsync(bool clear = false)
    {
        List<MuseFilesNodeClient> snap;
        lock (poolGate)
        {
            snap = clients.Values.ToList();
            if (clear) clients.Clear();
        }
        if (snap.Count == 0) return;
        await Task.WhenAll(snap.Select(c => clear ? c.StopAndRetireAsync() : c.StopAsync())).ConfigureAwait(false);
    }

    public void RevokeTaskGrant(long accountId)
        => GetClient(accountId)?.RevokeTaskGrant();

    public void RevokeAllTaskGrants()
    {
        List<MuseFilesNodeClient> snap;
        lock (poolGate) snap = clients.Values.ToList();
        foreach (var c in snap) c.RevokeTaskGrant();
    }

    public int GetAcceptedBrowserCommandCount(long accountId)
        => GetClient(accountId)?.AcceptedBrowserCommandCount ?? 0;

    public IReadOnlyList<string> GetRejectedBrowserCommandIds(long accountId)
        => GetClient(accountId)?.RejectedBrowserCommandIds ?? Array.Empty<string>();

    public Task<bool> ReregisterAccountCapabilitiesAsync(long accountId, CancellationToken ct = default)
    {
        var c = GetClient(accountId);
        if (c == null || c.IsRetired) return Task.FromResult(false);
        return c.ReregisterCapabilitiesAsync(ct);
    }

    public async Task<int> ReregisterAllCapabilitiesAsync(CancellationToken ct = default)
    {
        List<MuseFilesNodeClient> active;
        lock (poolGate)
            active = clients.Values.Where(c => !c.IsRetired && c.State is MuseNodeConnectionState.Registered
                or MuseNodeConnectionState.Connecting or MuseNodeConnectionState.Reconnecting).ToList();
        if (active.Count == 0) return 0;
        var tasks = new List<Task<bool>>(active.Count);
        for (var i = 0; i < active.Count; i++)
        {
            // 多账号错峰 150~1200ms 重推，避免同毫秒齐射形成指纹关联
            var jitter = i == 0 ? 0 : (150 + ((i * 230 + (int)(Environment.TickCount64 & 0xFF)) % 1050));
            tasks.Add(active[i].ReregisterCapabilitiesAsync(ct, jitter));
        }
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Count(ok => ok);
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await StopAllAsync(clear: true).ConfigureAwait(false);
    }
}
