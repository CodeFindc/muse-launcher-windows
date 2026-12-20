using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// browser.endpoint.v1 底层浏览器宿主接口：解耦核心协议引擎与真实 CDP / UI，便于严格单测与并发控制。
/// </summary>
public interface IBrowserEndpointHost
{
    long ConnectedAccountId { get; }
    string AccountName { get; }
    string BrowserVersion { get; }
    bool IsPausedByUser { get; }

    Task<IReadOnlyList<CdpTabTarget>> ListLiveTabsAsync(CancellationToken ct);
    IReadOnlyList<string> GetSharedTabIds();
    string? GetPreferredSharedTabId();
    Task<CdpTabTarget?> CreateBlankTabAsync(bool background, CancellationToken ct);
    Task<bool> CloseTabAsync(string cdpTabId, CancellationToken ct);
    Task ActivateTabAsync(string cdpTabId, CancellationToken ct) => Task.CompletedTask;
    Task EnsureTabAttachedAsync(string cdpTabId, bool autoAuthorize, CancellationToken ct);
    Task<bool> RequestApprovalIfNeededAsync(
        string commandName,
        string description,
        string argsJson,
        bool isWriteAction,
        CancellationToken ct);

    Task<string> EvaluateJsonAsync(string expression, CancellationToken ct);
    Task<string> EvaluateForRefAsync(string refId, string expression, CancellationToken ct)
        => EvaluateJsonAsync(expression, ct);
    Task<string> ObserveMultiFrameJsonAsync(CancellationToken ct)
        => EvaluateJsonAsync(LocalBrowserCdpSession.ObserveDomScript, ct);
    Task<(double X, double Y)?> LocateRefCenterAsync(string refId, CancellationToken ct)
        => Task.FromResult<(double X, double Y)?>(null);
    Task<LocalBrowserCdpSession.CdpFillOutcome?> FillRefAsync(string refId, string text, bool append, CancellationToken ct)
        => Task.FromResult<LocalBrowserCdpSession.CdpFillOutcome?>(null);
    Task<LocalBrowserCdpSession.CdpFillOutcome?> FillAtAsync(double x, double y, string text, bool append, CancellationToken ct)
        => Task.FromResult<LocalBrowserCdpSession.CdpFillOutcome?>(null);
    Task<string?> ReadPageMultiFrameAsync(string readKind, CancellationToken ct)
        => Task.FromResult<string?>(null);
    Task<bool?> CheckWaitConditionMultiFrameAsync(string waitText, string absentText, string refId, string state, string expectedVal, CancellationToken ct)
        => Task.FromResult<bool?>(null);
    Task<JsonElement> SendCdpAsync(string method, object? parameters, CancellationToken ct);
    Task DispatchKeyChordAsync(string chord, CancellationToken ct);
    Task WaitForDocumentReadyAsync(CancellationToken ct, int timeoutMs = 6000);
    Task WaitForNavigationAsync(string? previousUrl, string? targetUrl, CancellationToken ct, int timeoutMs = 12000)
        => WaitForDocumentReadyAsync(ct, timeoutMs);
    Task<string> EnsureCurrentPageUrlSafeAsync(bool allowAboutBlank, CancellationToken ct);
    void SetControlPaused(bool paused, string? reason);
    void UpdateActiveTabMetadata(string? url, string? title) { }
    void LogActivity(string command, string target, bool ok, string detail);
}

public sealed record BrowserEndpointInvokeReply(
    bool TransportOk,
    string PayloadJson,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string MethodForAudit = "",
    string TargetForAudit = "");

/// <summary>
/// 纯 C# 实现官方 Muse browser.endpoint.v1 (core_sdk v2) 协议引擎：
/// - 完整对齐官方 Chrome 扩展注册元数据（platform=chrome_extension, device_commands["browser.endpoint.v1"]）；
/// - 完整实现 browser.task.* 任务/目标/权限/策略管理与 page.prepare / page.observe / page.perform / page.close；
/// - 全部 ReportView / TypedReceipt / PageCloseReceipt JSON 字段严格对齐 core_sdk v2 线缆契约；
/// - 强制保留 SSRF 公网校验、密码/信用卡脱敏、人工审批横幅与 Esc 紧急接管。
/// </summary>
public sealed class BrowserEndpointV1Engine
{
    public const string CommandId = "browser.endpoint.v1";
    public const string OfficialAppId = "muse-chrome-extension";
    public const string OfficialExtensionVersion = "2.1.106";
    public const int ProtocolRevision = 2;
    public const int HarnessVersion = 2;
    public const int EndpointCapacity = 10;
    public const int MaxTargetsPerTask = 10;
    public const int CommandTimeoutMs = 120_000;
    private const int MaxRememberedMutations = 64;
    private const int MaxRememberedTasks = 64;
    private static readonly TimeSpan TabGrantTtl = TimeSpan.FromMinutes(30);
    private static readonly Regex TabTargetRegex = new(@"^tab:(\d{1,10})$", RegexOptions.Compiled);
    private static readonly HashSet<string> ValidTaskStates = new(StringComparer.Ordinal) { "working", "completed", "failed" };
    private static readonly HashSet<string> ValidControlReasons = new(StringComparer.Ordinal) { "takeover", "explicit", "expiry", "recovery" };
    private static readonly HashSet<string> ReadOnlyPageCommands = new(StringComparer.Ordinal)
    {
        "info", "observe", "readPage", "readElement", "readElementFields", "wait",
    };

    private sealed class EndpointFailureException : Exception
    {
        public string Code { get; }
        public bool AmbiguousMutation { get; }

        public EndpointFailureException(string code, bool ambiguousMutation = false)
            : base("Browser endpoint refused: " + code)
        {
            Code = code;
            AmbiguousMutation = ambiguousMutation;
        }
    }

    private sealed class TaskRecord
    {
        public required string BrowserTaskId { get; init; }
        public required string BindingId { get; init; }
        public int Generation { get; set; }
        public int ControlEpoch { get; set; } = 1;
        public string ControlMode { get; set; } = "agent";
        public string TaskState { get; set; } = "working";
        public bool Retired { get; set; }
        public bool CleanupComplete { get; set; }
        public List<int> TargetNumIds { get; } = new();
        public Dictionary<string, string> SiteAccessDecisions { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class TargetRecord
    {
        public required int NumericId { get; init; }
        public required string CdpTabId { get; init; }
        public required string BindingId { get; set; }
        public required string BrowserTaskId { get; set; }
        public required string PageReference { get; init; }
        public bool WasSharedByUser { get; set; }
        public bool Closed { get; set; }
        public string LastDocumentKey { get; set; } = MakeId("doc_");
        public string LastDocumentUrl { get; set; } = "";
        public string LastViewportScope { get; set; } = MakeId("vp_");
        public string LastRefScope { get; set; } = MakeId("scope_");
    }

    private sealed record TabGrantEntry(string CdpTabId, DateTimeOffset ExpiresAtUtc);

    private readonly IBrowserEndpointHost host;
    private readonly object stateLock = new();
    private readonly SemaphoreSlim cdpExecGate = new(1, 1);

    private readonly Dictionary<string, TaskRecord> tasksByTaskId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskRecord> tasksByBindingId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> cdpIdToNumId = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> numIdToCdpId = new();
    private readonly Dictionary<int, TargetRecord> targetsByNumId = new();
    private readonly Dictionary<string, TargetRecord> targetsByPageRef = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TabGrantEntry> tabGrants = new(StringComparer.Ordinal);
    private readonly List<string> pendingUserSharedTabs = new();
    private readonly Dictionary<string, JsonObject> mutationCache = new(StringComparer.Ordinal);
    private readonly Queue<string> mutationCacheOrder = new();
    private readonly Dictionary<string, JsonObject> closeReceiptCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> blockedPolicyHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> blockedPolicyExemptHosts = new(StringComparer.OrdinalIgnoreCase);

    private int nextNumericTabId = 1;
    private int connectionGeneration;
    private long navPolicyRevision;
    private long blockedPolicyRevision;
    private long headerPolicyRevision;
    private long navOutcomeSequence;
    private bool desktopDefaultsEnabled = true;
    private bool inputParityEnabled = true;

    public string RuntimeIncarnation { get; }
    public string LinkNonce { get; }
    public int ConnectionGeneration { get { lock (stateLock) return connectionGeneration; } }
    public int ActiveTaskCount { get { lock (stateLock) return tasksByTaskId.Values.Count(t => !t.Retired); } }

    public BrowserEndpointV1Engine(IBrowserEndpointHost host, string? runtimeIncarnation = null)
    {
        this.host = host ?? throw new ArgumentNullException(nameof(host));
        RuntimeIncarnation = string.IsNullOrWhiteSpace(runtimeIncarnation)
            ? Guid.NewGuid().ToString("D")
            : runtimeIncarnation.Trim();
        LinkNonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public void UpdateConnectionGeneration(int generation)
    {
        if (generation <= 0) return;
        lock (stateLock)
        {
            if (generation <= connectionGeneration) return;
            connectionGeneration = generation;
            mutationCache.Clear();
            mutationCacheOrder.Clear();
            foreach (var t in tasksByTaskId.Values)
            {
                if (!t.Retired) t.Generation = generation;
            }
        }
    }

    /// <summary>清空全部任务/目标/一次性授权码（切号或断开外部浏览器时调用，严防跨账号串用）。</summary>
    public void ResetState()
    {
        lock (stateLock)
        {
            tasksByTaskId.Clear();
            tasksByBindingId.Clear();
            cdpIdToNumId.Clear();
            numIdToCdpId.Clear();
            targetsByNumId.Clear();
            targetsByPageRef.Clear();
            tabGrants.Clear();
            pendingUserSharedTabs.Clear();
            mutationCache.Clear();
            mutationCacheOrder.Clear();
            closeReceiptCache.Clear();
            blockedPolicyHosts.Clear();
            blockedPolicyExemptHosts.Clear();
        }
    }

    /// <summary>标记用户刚主动共享的标签页（即使当前任务已有其他目标，下次 create_target 仍优先直接接管查看该共享标签）。</summary>
    public void QueueUserSharedTab(string cdpTabId)
    {
        if (string.IsNullOrWhiteSpace(cdpTabId)) return;
        var id = cdpTabId.Trim();
        lock (stateLock)
        {
            pendingUserSharedTabs.RemoveAll(x => string.Equals(x, id, StringComparison.Ordinal));
            pendingUserSharedTabs.Insert(0, id);
            if (pendingUserSharedTabs.Count > 16)
                pendingUserSharedTabs.RemoveRange(16, pendingUserSharedTabs.Count - 16);
        }
    }

    /// <summary>用户取消共享或关闭标签时移除其待接管排队。</summary>
    public void RemoveUserSharedTab(string cdpTabId)
    {
        if (string.IsNullOrWhiteSpace(cdpTabId)) return;
        var id = cdpTabId.Trim();
        lock (stateLock)
        {
            pendingUserSharedTabs.RemoveAll(x => string.Equals(x, id, StringComparison.Ordinal));
        }
    }

    /// <summary>同步已在 Chrome 中被手动关闭的标签页，避免 inventory / list_targets 返回失效标签。</summary>
    public void PruneClosedTabs(IReadOnlyCollection<string> liveTabIds)
    {
        if (liveTabIds == null) return;
        lock (stateLock)
        {
            pendingUserSharedTabs.RemoveAll(id => !liveTabIds.Contains(id));
            var deadNums = targetsByNumId.Values
                .Where(tr => !tr.Closed && !liveTabIds.Contains(tr.CdpTabId))
                .Select(tr => tr.NumericId)
                .ToList();
            foreach (var num in deadNums)
            {
                if (!targetsByNumId.TryGetValue(num, out var tr)) continue;
                tr.Closed = true;
                targetsByNumId.Remove(num);
                targetsByPageRef.Remove(tr.PageReference);
                if (tasksByBindingId.TryGetValue(tr.BindingId, out var t))
                    t.TargetNumIds.Remove(num);
            }
        }
    }

    /// <summary>为指定共享标签页签发一次性 tab_XXXXXX 认领码（30 分钟有效，与官方 Chrome 扩展一致）。</summary>
    public string MintTabGrant(string cdpTabId)
    {
        if (string.IsNullOrWhiteSpace(cdpTabId))
            throw new ArgumentException("cdpTabId is required", nameof(cdpTabId));
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var bytes = RandomNumberGenerator.GetBytes(6);
        var chars = new char[6];
        for (var i = 0; i < 6; i++)
            chars[i] = alphabet[bytes[i] % alphabet.Length];
        var code = "tab_" + new string(chars);
        var now = DateTimeOffset.UtcNow;
        lock (stateLock)
        {
            PruneExpiredGrantsUnlocked(now);
            tabGrants[code] = new TabGrantEntry(cdpTabId.Trim(), now + TabGrantTtl);
        }
        return code;
    }

    public string? RedeemTabGrant(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var now = DateTimeOffset.UtcNow;
        lock (stateLock)
        {
            PruneExpiredGrantsUnlocked(now);
            if (!tabGrants.TryGetValue(code.Trim(), out var entry))
                return null;
            tabGrants.Remove(code.Trim());
            return entry.ExpiresAtUtc > now ? entry.CdpTabId : null;
        }
    }

    private void PruneExpiredGrantsUnlocked(DateTimeOffset now)
    {
        if (tabGrants.Count == 0) return;
        var expired = tabGrants.Where(kv => kv.Value.ExpiresAtUtc <= now).Select(kv => kv.Key).ToList();
        foreach (var k in expired) tabGrants.Remove(k);
    }

    /// <summary>构造 100% 对齐官方 Muse Chrome 扩展的 /client/register-capabilities 载荷。</summary>
    public JsonObject BuildRegisterCapabilitiesPayload(string clientId, string? browserLabel = null, int? generationOverride = null)
    {
        var gen = generationOverride ?? ConnectionGeneration;
        if (gen <= 0) gen = 1;
        var displayName = ResolveBrowserDisplayName(browserLabel);

        return new JsonObject
        {
            ["client_id"] = clientId,
            ["platform"] = "chrome_extension",
            ["display_name"] = displayName,
            ["version"] = OfficialExtensionVersion,
            ["enabled_permissions"] = new JsonArray(),
            ["link_nonce"] = LinkNonce,
            ["device_metadata"] = new JsonObject
            {
                ["device_family"] = "chrome",
                ["model_id"] = displayName,
                ["is_wakeup_supported"] = false,
                ["delivery_app"] = "chrome_extension",
                ["metadata"] = new JsonObject
                {
                    ["browser_endpoint_protocol_revision"] = ProtocolRevision.ToString(CultureInfo.InvariantCulture),
                    ["browser_harness_kind"] = "core_sdk",
                    ["browser_harness_version"] = HarnessVersion.ToString(CultureInfo.InvariantCulture),
                    ["browser_endpoint_runtime_incarnation"] = RuntimeIncarnation,
                    ["browser_endpoint_connection_generation"] = gen.ToString(CultureInfo.InvariantCulture),
                    ["browser_endpoint_capacity"] = EndpointCapacity.ToString(CultureInfo.InvariantCulture),
                    ["browser_endpoint_max_targets_per_task"] = MaxTargetsPerTask.ToString(CultureInfo.InvariantCulture),
                    ["action_boundary_consent_supported"] = "true",
                    ["browser_endpoint_presentation_capture"] = "true",
                    ["browser_endpoint_reregistered_task_ids"] = "true",
                    ["browser_endpoint_client_enabled"] = "true",
                    ["browser_endpoint_client_default"] = "true",
                    ["browser_endpoint_wake_push"] = "false",
                    ["browser_endpoint_web_push_endpoint"] = "",
                    ["browser_endpoint_web_push_status"] = "unsupported",
                },
            },
            ["capabilities"] = new JsonObject
            {
                ["data_sources"] = new JsonObject(),
                ["device_commands"] = new JsonObject
                {
                    [CommandId] = new JsonObject
                    {
                        ["timeout_ms"] = CommandTimeoutMs,
                        ["supports_background_execution"] = true,
                    },
                },
                ["hatch_app_commands"] = new JsonObject(),
            },
        };
    }

    public static string ResolveBrowserDisplayName(string? browserVersionOrLabel)
    {
        var raw = (browserVersionOrLabel ?? "").Trim();
        if (raw.Contains("Edg", StringComparison.OrdinalIgnoreCase) || raw.Contains("Edge", StringComparison.OrdinalIgnoreCase))
            return "Edge on Windows";
        if (raw.Contains("Brave", StringComparison.OrdinalIgnoreCase))
            return "Brave on Windows";
        if (raw.Contains("Opera", StringComparison.OrdinalIgnoreCase))
            return "Opera on Windows";
        return "Chrome on Windows";
    }

    /// <summary>执行一条来自 VM 的 client.invoke (command = browser.endpoint.v1)。</summary>
    public async Task<BrowserEndpointInvokeReply> ExecuteInvokeAsync(
        string rawParamsJson,
        string currentNodeId,
        int currentGeneration,
        CancellationToken ct)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(rawParamsJson) as JsonObject;
        }
        catch
        {
            root = null;
        }

        if (root == null)
        {
            return new BrowserEndpointInvokeReply(false, "", "invalid_arguments", "Invalid browser request.");
        }

        var requestId = TryGetValidId(root, "request_id");
        if (requestId == null)
        {
            return new BrowserEndpointInvokeReply(false, "", "invalid_arguments", "Invalid browser request identity.");
        }

        var method = GetStr(root, "method");
        var auditTarget = "";
        try
        {
            if (root["endpoint"] is not JsonObject endpointObj)
                throw new EndpointFailureException("invalid_arguments");

            if (endpointObj["harness"] is not JsonObject harnessObj
                || !string.Equals(GetStr(harnessObj, "kind"), "core_sdk", StringComparison.Ordinal)
                || GetPosInt(harnessObj, "version") != HarnessVersion)
            {
                throw new EndpointFailureException("unsupported_harness");
            }

            var reqNodeId = TryGetValidId(endpointObj, "node_id");
            var reqIncarnation = TryGetValidId(endpointObj, "runtime_incarnation");
            var reqConnGen = GetPosInt(endpointObj, "connection_generation");
            var reqProtoRev = GetPosInt(endpointObj, "protocol_revision");
            if (reqNodeId == null || !string.Equals(reqNodeId, currentNodeId, StringComparison.Ordinal)
                || reqIncarnation == null || !string.Equals(reqIncarnation, RuntimeIncarnation, StringComparison.Ordinal)
                || reqConnGen != currentGeneration
                || reqConnGen != ConnectionGeneration
                || reqProtoRev != ProtocolRevision)
            {
                throw new EndpointFailureException("stale_connection");
            }

            if (string.IsNullOrWhiteSpace(method) || root["params"] is not JsonObject methodParams)
                throw new EndpointFailureException("invalid_arguments");

            var budgetMs = GetPosInt(root, "remaining_budget_ms");
            var effectiveBudgetMs = budgetMs > 0 ? Math.Clamp(budgetMs, 1000, CommandTimeoutMs) : CommandTimeoutMs;
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budgetCts.CancelAfter(TimeSpan.FromMilliseconds(effectiveBudgetMs));
            var execCt = budgetCts.Token;

            JsonObject resultObj = method switch
            {
                "browser.task.inventory" => HandleInventory(methodParams),
                "browser.desktop_defaults.configure" => HandleToggleConfig(methodParams, isDesktopDefaults: true),
                "browser.input_parity.configure" => HandleToggleConfig(methodParams, isDesktopDefaults: false),
                "browser.task.list_targets" => await HandleListTargetsAsync(methodParams, execCt).ConfigureAwait(false),
                "page.prepare" => await HandlePagePrepareAsync(methodParams, execCt).ConfigureAwait(false),
                "page.observe" => await HandlePageCommandAsync(methodParams, expectObserveOnly: true, execCt).ConfigureAwait(false),
                "page.perform" => await HandlePageCommandAsync(methodParams, expectObserveOnly: false, execCt).ConfigureAwait(false),
                "page.close" => await HandlePageCloseAsync(methodParams, execCt).ConfigureAwait(false),
                _ => await HandleTaskMutationAsync(method, methodParams, currentGeneration, execCt).ConfigureAwait(false),
            };

            auditTarget = ExtractAuditSummary(method, methodParams);
            var okPayload = new JsonObject
            {
                ["id"] = requestId,
                ["result"] = resultObj,
            };
            return new BrowserEndpointInvokeReply(true, okPayload.ToJsonString(), MethodForAudit: method, TargetForAudit: auditTarget);
        }
        catch (EndpointFailureException ef)
        {
            var errPayload = BuildEndpointRefusalPayload(requestId, ef.Code, ef.AmbiguousMutation);
            host.LogActivity(string.IsNullOrEmpty(method) ? CommandId : method, auditTarget, false, ef.Code);
            return new BrowserEndpointInvokeReply(true, errPayload.ToJsonString(), MethodForAudit: method, TargetForAudit: auditTarget);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var errPayload = BuildEndpointRefusalPayload(requestId, "deadline_exceeded", ambiguousMutation: false);
            host.LogActivity(string.IsNullOrEmpty(method) ? CommandId : method, auditTarget, false, "deadline_exceeded");
            return new BrowserEndpointInvokeReply(true, errPayload.ToJsonString(), MethodForAudit: method, TargetForAudit: auditTarget);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errPayload = BuildEndpointRefusalPayload(requestId, "native_failed", ambiguousMutation: true);
            host.LogActivity(string.IsNullOrEmpty(method) ? CommandId : method, auditTarget, false, ex.Message);
            return new BrowserEndpointInvokeReply(true, errPayload.ToJsonString(), MethodForAudit: method, TargetForAudit: auditTarget);
        }
    }

    // ------------------- browser.task.* 处理器 ------------------- //

    private JsonObject HandleInventory(JsonObject p)
    {
        var expectedGen = GetPosInt(p, "expected_websocket_generation");
        lock (stateLock)
        {
            if (expectedGen != connectionGeneration)
                throw new EndpointFailureException("stale_connection");

            var bindingsArr = new JsonArray();
            var targetsArr = new JsonArray();

            foreach (var t in tasksByTaskId.Values)
            {
                var bindingObj = BuildBindingInventoryJsonUnlocked(t);
                bindingsArr.Add(bindingObj);

                if (!t.Retired && t.Generation == connectionGeneration)
                {
                    foreach (var numId in t.TargetNumIds)
                    {
                        if (!targetsByNumId.TryGetValue(numId, out var tr) || tr.Closed) continue;
                        targetsArr.Add(new JsonObject
                        {
                            ["target_id"] = FormatTargetId(tr.NumericId),
                            ["kind"] = "page",
                            ["classification"] = "task_owned",
                            ["browser_task_id"] = t.BrowserTaskId,
                            ["binding_id"] = t.BindingId,
                            ["storage_mode"] = "shared",
                            ["readiness"] = "ready",
                        });
                    }
                }
            }

            host.LogActivity("browser.task.inventory", $"gen={connectionGeneration}", true, $"bindings={bindingsArr.Count}, targets={targetsArr.Count}");
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["capability_version"] = 3,
                ["action_boundary_consent_supported"] = true,
                ["task_target_listing_supported"] = true,
                ["presentation_resize"] = false,
                ["external_provider_credential_fill_supported"] = false,
                ["input_focus"] = false,
                ["policy_revision"] = navPolicyRevision,
                ["ephemeral_policy_revision"] = 0,
                ["blocked_policy_revision"] = blockedPolicyRevision,
                ["header_policy_revision"] = headerPolicyRevision,
                ["task_state_supported"] = true,
                ["pointer_hold"] = new JsonObject { ["contract_version"] = 1 },
                ["desktop_defaults"] = new JsonObject { ["contract_version"] = 1 },
                ["input_parity"] = new JsonObject { ["contract_version"] = 1 },
                ["control_display_labels"] = new JsonObject { ["contract_version"] = 1 },
                ["image_loads"] = new JsonObject { ["contract_version"] = 2 },
                ["navigation_outcome_sequence"] = navOutcomeSequence,
                ["sdk_hbi_version"] = "3.160.0",
                ["sdk_target"] = "muse-launcher-win-x64",
                ["bindings"] = bindingsArr,
                ["targets"] = targetsArr,
            };
        }
    }

    private JsonObject HandleToggleConfig(JsonObject p, bool isDesktopDefaults)
    {
        if (p["enabled"] is not JsonValue jv || !jv.TryGetValue<bool>(out var enabled))
            throw new EndpointFailureException("invalid_arguments");
        foreach (var kv in p)
        {
            if (!string.Equals(kv.Key, "enabled", StringComparison.Ordinal))
                throw new EndpointFailureException("invalid_arguments");
        }
        lock (stateLock)
        {
            if (isDesktopDefaults) desktopDefaultsEnabled = enabled;
            else inputParityEnabled = enabled;
        }
        return new JsonObject { ["enabled"] = enabled };
    }

    private async Task<JsonObject> HandleListTargetsAsync(JsonObject p, CancellationToken ct)
    {
        ValidateIdentityParams(p);
        var taskId = RequireValidId(p, "browser_task_id");
        var bindingId = RequireValidId(p, "binding_id");

        List<(int NumId, string CdpId)> owned;
        lock (stateLock)
        {
            var t = RequireActiveTaskUnlocked(taskId, bindingId);
            owned = t.TargetNumIds
                .Where(n => targetsByNumId.TryGetValue(n, out var tr) && !tr.Closed)
                .Select(n => (n, targetsByNumId[n].CdpTabId))
                .ToList();
        }

        var liveTabs = await host.ListLiveTabsAsync(ct).ConfigureAwait(false);
        var liveById = liveTabs.ToDictionary(x => x.Id, StringComparer.Ordinal);
        var arr = new JsonArray();
        foreach (var (numId, cdpId) in owned)
        {
            if (liveById.TryGetValue(cdpId, out var tab))
            {
                arr.Add(new JsonObject
                {
                    ["target_id"] = FormatTargetId(numId),
                    ["url"] = tab.Url ?? "",
                    ["title"] = LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(tab.Title, 160),
                });
            }
        }

        lock (stateLock)
        {
            RequireActiveTaskUnlocked(taskId, bindingId);
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["browser_task_id"] = taskId,
                ["binding_id"] = bindingId,
                ["targets"] = arr,
            };
        }
    }

    private async Task<JsonObject> HandleTaskMutationAsync(string method, JsonObject p, int currentGen, CancellationToken ct)
    {
        ValidateIdentityParams(p);
        var opId = RequireValidId(p, "operation_id");
        var opSeq = GetPosInt(p, "operation_sequence");
        if (opSeq <= 0) throw new EndpointFailureException("invalid_arguments");

        var cacheKey = $"{currentGen}:{method}:{opId}:{opSeq}";
        lock (stateLock)
        {
            if (mutationCache.TryGetValue(cacheKey, out var cached))
                return (JsonObject)cached.DeepClone();
        }

        JsonObject result = method switch
        {
            "browser.task.register" => HandleTaskRegister(p, currentGen),
            "browser.task.create_target" => await HandleCreateTargetAsync(p, ct).ConfigureAwait(false),
            "browser.task.retire" => await HandleTaskRetireAsync(p, ct).ConfigureAwait(false),
            "browser.task.control" => HandleTaskControl(p, opId, opSeq),
            "browser.task.state" => HandleTaskState(p, opId, opSeq),
            "browser.task.policy" => HandleNavigationPolicy(p),
            "browser.task.blocked_policy" => HandleBlockedPolicy(p),
            "browser.task.header_policy" => HandleHeaderPolicy(p),
            "browser.task.site_access" => HandleSiteAccess(p),
            _ => throw new EndpointFailureException("unsupported_operation"),
        };

        lock (stateLock)
        {
            if (connectionGeneration == currentGen)
            {
                mutationCache[cacheKey] = (JsonObject)result.DeepClone();
                mutationCacheOrder.Enqueue(cacheKey);
                while (mutationCacheOrder.Count > MaxRememberedMutations)
                {
                    var old = mutationCacheOrder.Dequeue();
                    mutationCache.Remove(old);
                }
            }
        }
        return result;
    }

    private JsonObject HandleTaskRegister(JsonObject p, int currentGen)
    {
        var taskId = RequireValidId(p, "browser_task_id");
        if (!string.Equals(GetStr(p, "storage_mode"), "shared", StringComparison.Ordinal)
            || !string.Equals(GetStr(p, "navigation_consent_mode"), "enforced", StringComparison.Ordinal))
        {
            throw new EndpointFailureException("unsupported_task_mode");
        }

        lock (stateLock)
        {
            if (tasksByTaskId.TryGetValue(taskId, out var existing))
            {
                if (existing.Retired || existing.Generation != connectionGeneration)
                    throw new EndpointFailureException("stale_task");
                return BuildTaskIdentityJsonUnlocked(existing);
            }

            if (tasksByTaskId.Values.Count(t => !t.Retired) >= EndpointCapacity)
                throw new EndpointFailureException("capacity");

            while (tasksByTaskId.Count >= MaxRememberedTasks)
            {
                var retiredKey = tasksByTaskId.FirstOrDefault(kv => kv.Value.Retired && kv.Value.CleanupComplete).Key;
                if (retiredKey == null) throw new EndpointFailureException("capacity");
                var rem = tasksByTaskId[retiredKey];
                tasksByTaskId.Remove(retiredKey);
                tasksByBindingId.Remove(rem.BindingId);
            }

            var rec = new TaskRecord
            {
                BrowserTaskId = taskId,
                BindingId = Guid.NewGuid().ToString("D"),
                Generation = currentGen,
                ControlEpoch = 1,
                ControlMode = host.IsPausedByUser ? "human" : "agent",
            };
            tasksByTaskId[taskId] = rec;
            tasksByBindingId[rec.BindingId] = rec;
            host.LogActivity("browser.task.register", taskId, true, $"binding={rec.BindingId[..8]}");
            return BuildTaskIdentityJsonUnlocked(rec);
        }
    }

    private async Task<JsonObject> HandleCreateTargetAsync(JsonObject p, CancellationToken ct)
    {
        var bindingId = RequireValidId(p, "binding_id");
        var url = GetStr(p, "url");
        if (!string.Equals(url, "about:blank", StringComparison.Ordinal))
            throw new EndpointFailureException("invalid_target_url");

        string browserTaskId;
        int currentTargetCount;
        lock (stateLock)
        {
            var t = RequireActiveTaskByBindingUnlocked(bindingId);
            browserTaskId = t.BrowserTaskId;
            currentTargetCount = t.TargetNumIds.Count(n => targetsByNumId.TryGetValue(n, out var tr) && !tr.Closed);
            if (currentTargetCount >= MaxTargetsPerTask)
                throw new EndpointFailureException("target_capacity");
        }

        var tabClaimCode = GetStr(p, "tab");
        var background = p["background"] is JsonValue bv && bv.TryGetValue<bool>(out var bg) && bg;
        string? chosenCdpTabId = null;
        var wasSharedByUser = false;

        if (!string.IsNullOrEmpty(tabClaimCode))
        {
            // 官方 Chrome 扩展流：凭一次性 tab_XXXXXX 认领用户显式共享的标签页
            chosenCdpTabId = RedeemTabGrant(tabClaimCode);
            if (string.IsNullOrEmpty(chosenCdpTabId))
                throw new EndpointFailureException("tab_unavailable");
            RemoveUserSharedTab(chosenCdpTabId);
            wasSharedByUser = true;
        }
        else
        {
            // 无认领码时：
            // 1. 若用户刚刚主动点击了「🔗 共享此标签 / 📎 发给当前对话」排队，即使当前任务已有其他目标（currentTargetCount > 0），也优先直接接管该新共享标签！
            // 2. 否则仅在任务首个目标（currentTargetCount == 0）时，接管已有授权但尚未被其他任务占用的共享标签，免开多余空白页。
            List<string> explicitQueued;
            lock (stateLock)
                explicitQueued = pendingUserSharedTabs.ToList();

            var candidates = new List<string>(explicitQueued);
            if (currentTargetCount == 0)
            {
                var preferred = host.GetPreferredSharedTabId();
                var sharedIds = host.GetSharedTabIds();
                if (!string.IsNullOrWhiteSpace(preferred) && !candidates.Contains(preferred, StringComparer.Ordinal))
                    candidates.Add(preferred);
                foreach (var sid in sharedIds)
                {
                    if (!candidates.Contains(sid, StringComparer.Ordinal))
                        candidates.Add(sid);
                }
            }

            if (candidates.Count > 0)
            {
                var liveTabs = await host.ListLiveTabsAsync(ct).ConfigureAwait(false);
                var liveById = liveTabs.ToDictionary(x => x.Id, StringComparer.Ordinal);
                foreach (var cand in candidates)
                {
                    if (!liveById.TryGetValue(cand, out var liveTab))
                    {
                        RemoveUserSharedTab(cand);
                        continue;
                    }
                    var urlSafe = string.Equals(liveTab.Url?.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase)
                        || await ValidateAllowedNavigationUrlAsync(liveTab.Url ?? "", ct).ConfigureAwait(false) != null;
                    if (!urlSafe) continue;

                    bool alreadyOwned;
                    lock (stateLock)
                    {
                        alreadyOwned = cdpIdToNumId.TryGetValue(cand, out var numId)
                            && targetsByNumId.TryGetValue(numId, out var existingTarget)
                            && !existingTarget.Closed
                            && tasksByBindingId.TryGetValue(existingTarget.BindingId, out var ownerTask)
                            && !ownerTask.Retired;
                    }
                    if (!alreadyOwned)
                    {
                        chosenCdpTabId = cand;
                        wasSharedByUser = true;
                        RemoveUserSharedTab(cand);
                        break;
                    }
                }
            }
        }

        var createdNewBlank = false;
        if (string.IsNullOrEmpty(chosenCdpTabId))
        {
            // 若用户已按 Esc 人工接管，拒绝新开标签页；否则直接新建空白容器标签页（与官方 Chrome 扩展一致，不阻塞紧迫的 create_target RPC 预算）
            if (host.IsPausedByUser)
                throw new EndpointFailureException("target_unavailable");

            var created = await host.CreateBlankTabAsync(background, ct).ConfigureAwait(false);
            if (created == null || string.IsNullOrWhiteSpace(created.Id))
                throw new EndpointFailureException("target_unavailable");
            chosenCdpTabId = created.Id;
            wasSharedByUser = false;
            createdNewBlank = true;
        }
        else if (!background)
        {
            try { await host.ActivateTabAsync(chosenCdpTabId, ct).ConfigureAwait(false); } catch { }
        }

        await cdpExecGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await host.EnsureTabAttachedAsync(chosenCdpTabId, autoAuthorize: true, ct).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            if (createdNewBlank) { try { await host.CloseTabAsync(chosenCdpTabId, CancellationToken.None).ConfigureAwait(false); } catch { } }
            throw new EndpointFailureException(wasSharedByUser ? "tab_unavailable" : "target_unavailable");
        }
        catch
        {
            if (createdNewBlank) { try { await host.CloseTabAsync(chosenCdpTabId, CancellationToken.None).ConfigureAwait(false); } catch { } }
            throw new EndpointFailureException(wasSharedByUser ? "tab_unavailable" : "target_unavailable");
        }
        finally
        {
            cdpExecGate.Release();
        }

        int assignedNumId;
        lock (stateLock)
        {
            var t = RequireActiveTaskByBindingUnlocked(bindingId);
            assignedNumId = GetOrAssignNumericTabIdUnlocked(chosenCdpTabId);
            if (!targetsByNumId.TryGetValue(assignedNumId, out var rec) || rec.Closed)
            {
                var pageRef = MakeId("page_");
                rec = new TargetRecord
                {
                    NumericId = assignedNumId,
                    CdpTabId = chosenCdpTabId,
                    BindingId = t.BindingId,
                    BrowserTaskId = t.BrowserTaskId,
                    PageReference = pageRef,
                    WasSharedByUser = wasSharedByUser,
                };
                targetsByNumId[assignedNumId] = rec;
                targetsByPageRef[pageRef] = rec;
            }
            else
            {
                rec.BindingId = t.BindingId;
                rec.BrowserTaskId = t.BrowserTaskId;
                rec.WasSharedByUser = wasSharedByUser;
                rec.Closed = false;
            }
            if (!t.TargetNumIds.Contains(assignedNumId))
                t.TargetNumIds.Add(assignedNumId);

            host.LogActivity(
                "browser.task.create_target",
                FormatTargetId(assignedNumId),
                true,
                wasSharedByUser ? $"adopted shared tab ({chosenCdpTabId[..Math.Min(8, chosenCdpTabId.Length)]})" : "created new tab");

            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["binding_id"] = bindingId,
                ["target_id"] = FormatTargetId(assignedNumId),
            };
        }
    }

    private async Task<JsonObject> HandleTaskRetireAsync(JsonObject p, CancellationToken ct)
    {
        var bindingId = RequireValidId(p, "binding_id");
        List<TargetRecord> targetsToRelease;
        string taskId;
        lock (stateLock)
        {
            if (!tasksByBindingId.TryGetValue(bindingId, out var t) || t.Generation != connectionGeneration)
                throw new EndpointFailureException("stale_task");
            taskId = t.BrowserTaskId;
            t.Retired = true;
            targetsToRelease = t.TargetNumIds
                .Where(n => targetsByNumId.ContainsKey(n))
                .Select(n => targetsByNumId[n])
                .ToList();
            t.TargetNumIds.Clear();
        }

        // 只关闭由 Muse 自己创建的临时标签页，绝不关闭用户主动共享的原有标签页
        foreach (var tr in targetsToRelease)
        {
            if (!tr.WasSharedByUser && !tr.Closed)
            {
                try { await host.CloseTabAsync(tr.CdpTabId, ct).ConfigureAwait(false); } catch { }
            }
            lock (stateLock)
            {
                tr.Closed = true;
                targetsByNumId.Remove(tr.NumericId);
                targetsByPageRef.Remove(tr.PageReference);
            }
        }

        lock (stateLock)
        {
            if (tasksByBindingId.TryGetValue(bindingId, out var t))
                t.CleanupComplete = true;
            host.LogActivity("browser.task.retire", taskId, true, "retired");
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["browser_task_id"] = taskId,
                ["binding_id"] = bindingId,
                ["state"] = "retired",
                ["cleanup_complete"] = true,
            };
        }
    }

    private JsonObject HandleTaskControl(JsonObject p, string opId, int opSeq)
    {
        var bindingId = RequireValidId(p, "binding_id");
        var expectedEpoch = GetPosInt(p, "expected_control_epoch");
        var mode = GetStr(p, "control_mode");
        var reason = GetStr(p, "reason");
        if (mode is not ("agent" or "human") || !ValidControlReasons.Contains(reason))
            throw new EndpointFailureException("invalid_control");

        TaskRecord t;
        int newEpoch;
        lock (stateLock)
        {
            t = RequireActiveTaskByBindingUnlocked(bindingId);
            if (expectedEpoch != t.ControlEpoch)
                throw new EndpointFailureException("stale_control");
            t.ControlEpoch++;
            t.ControlMode = mode;
            newEpoch = t.ControlEpoch;
        }

        host.SetControlPaused(mode == "human", mode == "human" ? "Muse 已交回人工控制" : "Muse 已恢复自动控制");
        host.LogActivity("browser.task.control", t.BrowserTaskId, true, $"{mode} ({reason})");

        lock (stateLock)
        {
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["browser_task_id"] = t.BrowserTaskId,
                ["binding_id"] = t.BindingId,
                ["control_mode"] = mode,
                ["control_epoch"] = newEpoch,
                ["operation_id"] = opId,
                ["operation_sequence"] = opSeq,
                ["operation_generation"] = connectionGeneration,
                ["site_access"] = BuildSiteAccessArrayUnlocked(t),
                ["settled_pending_ids"] = new JsonArray(),
            };
        }
    }

    private JsonObject HandleTaskState(JsonObject p, string opId, int opSeq)
    {
        var bindingId = RequireValidId(p, "binding_id");
        var state = GetStr(p, "state");
        if (!ValidTaskStates.Contains(state))
            throw new EndpointFailureException("invalid_task_state");

        lock (stateLock)
        {
            var t = RequireActiveTaskByBindingUnlocked(bindingId);
            t.TaskState = state;
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["browser_task_id"] = t.BrowserTaskId,
                ["binding_id"] = t.BindingId,
                ["state"] = state,
                ["operation_id"] = opId,
                ["operation_sequence"] = opSeq,
                ["operation_generation"] = connectionGeneration,
            };
        }
    }

    private JsonObject HandleNavigationPolicy(JsonObject p)
    {
        var rev = GetNonNegLong(p, "revision");
        lock (stateLock)
        {
            if (rev < navPolicyRevision) throw new EndpointFailureException("stale_policy");
            navPolicyRevision = rev;
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["revision"] = navPolicyRevision,
            };
        }
    }

    private JsonObject HandleBlockedPolicy(JsonObject p)
    {
        var rev = GetNonNegLong(p, "revision");
        lock (stateLock)
        {
            if (rev < blockedPolicyRevision) throw new EndpointFailureException("stale_policy");
            blockedPolicyRevision = rev;
            blockedPolicyHosts.Clear();
            blockedPolicyExemptHosts.Clear();
            if (p["sites"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is JsonObject so)
                    {
                        var h = GetStr(so, "host").Trim().TrimEnd('.').ToLowerInvariant();
                        if (!string.IsNullOrEmpty(h)) blockedPolicyHosts.Add(h);
                        if (so["domains"] is JsonArray domArr)
                        {
                            foreach (var d in domArr)
                            {
                                if (d is JsonValue djv && djv.TryGetValue<string>(out var ds) && !string.IsNullOrWhiteSpace(ds))
                                    blockedPolicyHosts.Add(ds.Trim().TrimEnd('.').ToLowerInvariant());
                            }
                        }
                        if (so["exempt_domains"] is JsonArray exArr)
                        {
                            foreach (var ex in exArr)
                            {
                                if (ex is JsonValue ejv && ejv.TryGetValue<string>(out var es) && !string.IsNullOrWhiteSpace(es))
                                    blockedPolicyExemptHosts.Add(es.Trim().TrimEnd('.').ToLowerInvariant());
                            }
                        }
                    }
                    else if (item is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    {
                        blockedPolicyHosts.Add(s.Trim().TrimEnd('.').ToLowerInvariant());
                    }
                }
            }
            host.LogActivity("browser.task.blocked_policy", $"rev={rev}", true, $"blocked={blockedPolicyHosts.Count}, exempt={blockedPolicyExemptHosts.Count}");
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["revision"] = blockedPolicyRevision,
            };
        }
    }

    private JsonObject HandleHeaderPolicy(JsonObject p)
    {
        var rev = GetNonNegLong(p, "revision");
        lock (stateLock)
        {
            if (rev < headerPolicyRevision) throw new EndpointFailureException("stale_policy");
            headerPolicyRevision = rev;
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["revision"] = headerPolicyRevision,
            };
        }
    }

    private JsonObject HandleSiteAccess(JsonObject p)
    {
        var bindingId = RequireValidId(p, "binding_id");
        var site = GetStr(p, "site").Trim().ToLowerInvariant();
        var decision = GetStr(p, "decision").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(site) || decision is not ("allow" or "deny"))
            throw new EndpointFailureException("invalid_arguments");
        var pendingId = GetStr(p, "pending_id");

        lock (stateLock)
        {
            var t = RequireActiveTaskByBindingUnlocked(bindingId);
            t.SiteAccessDecisions[site] = decision;
            var settled = new JsonArray();
            if (!string.IsNullOrEmpty(pendingId))
            {
                settled.Add(pendingId);
                navOutcomeSequence++;
            }
            return new JsonObject
            {
                ["browser_instance_id"] = RuntimeIncarnation,
                ["websocket_generation"] = connectionGeneration,
                ["binding_id"] = t.BindingId,
                ["control_epoch"] = t.ControlEpoch,
                ["site_access"] = BuildSiteAccessArrayUnlocked(t),
                ["settled_pending_ids"] = settled,
            };
        }
    }

    // ------------------- page.* (core_sdk v2) 处理器 ------------------- //

    private async Task<JsonObject> HandlePagePrepareAsync(JsonObject p, CancellationToken ct)
    {
        if (GetPosInt(p, "apiVersion") != 2 || p["request"] is not JsonObject req)
            throw new EndpointFailureException("invalid_arguments");

        var opId = RequireValidId(req, "operationId");
        if (req["scope"] is not JsonObject scopeObj
            || scopeObj["task"] is not JsonObject taskObj
            || scopeObj["nativePage"] is not JsonObject nativePageObj)
            throw new EndpointFailureException("invalid_arguments");

        var taskId = RequireValidId(taskObj, "browserTaskId");
        var bindingId = RequireValidId(taskObj, "bindingId");
        var scopeGen = GetPosInt(scopeObj, "generation");
        var storageMode = GetStr(scopeObj, "storageMode");
        var nativeKind = GetStr(nativePageObj, "kind");
        var nativeInst = GetStr(nativePageObj, "browserInstanceId");
        var nativeTargetId = GetStr(nativePageObj, "targetId");
        var numId = ParseTargetNumId(nativeTargetId);

        TargetRecord target;
        TaskRecord task;
        lock (stateLock)
        {
            task = RequireActiveTaskUnlocked(taskId, bindingId);
            if (task.TargetNumIds.Count == 0)
                throw new EndpointFailureException("page_unavailable");
            if (scopeGen != connectionGeneration
                || !string.Equals(storageMode, "shared", StringComparison.Ordinal)
                || !string.Equals(nativeKind, "cdpTarget", StringComparison.Ordinal)
                || !string.Equals(nativeInst, RuntimeIncarnation, StringComparison.Ordinal)
                || numId == null
                || !task.TargetNumIds.Contains(numId.Value)
                || !targetsByNumId.TryGetValue(numId.Value, out target!)
                || target.Closed)
            {
                throw new EndpointFailureException("stale_page");
            }
        }

        var sw = Stopwatch.StartNew();
        await cdpExecGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await host.EnsureTabAttachedAsync(target.CdpTabId, autoAuthorize: false, ct).ConfigureAwait(false);
            var (metaObj, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: true, ct).ConfigureAwait(false);
            sw.Stop();

            var infoReceipt = new JsonObject
            {
                ["kind"] = "info",
                ["metadata"] = metaObj.DeepClone(),
                ["document"] = docKey,
            };
            var reportEnvelope = BuildReportEnvelope(
                opId,
                target.PageReference,
                task.BrowserTaskId,
                task.BindingId,
                outcome: new JsonObject { ["kind"] = "finished" },
                effect: "notStarted",
                receipt: new JsonObject { ["kind"] = "available", ["receipt"] = infoReceipt },
                observation: new JsonObject { ["kind"] = "notRequested" },
                documentKey: docKey,
                pageMetadata: BuildPageMetadataSnapshot(docKey, metaObj),
                capture: null,
                execMs: (int)sw.ElapsedMilliseconds,
                obsMs: 0);

            host.LogActivity("page.prepare", FormatTargetId(target.NumericId), true, GetStr(metaObj, "url"));

            lock (stateLock)
            {
                return new JsonObject
                {
                    ["report"] = reportEnvelope,
                    ["owner"] = BuildOwnerJsonUnlocked(task, selectedNumId: null),
                    ["apiVersion"] = 2,
                    ["page"] = target.PageReference,
                };
            }
        }
        finally
        {
            cdpExecGate.Release();
        }
    }

    private async Task<JsonObject> HandlePageCommandAsync(JsonObject p, bool expectObserveOnly, CancellationToken ct)
    {
        if (GetPosInt(p, "apiVersion") != 2 || p["request"] is not JsonObject req)
            throw new EndpointFailureException("invalid_arguments");

        var opId = RequireValidId(req, "operationId");
        var pageRef = RequireValidId(req, "page");
        if (req["task"] is not JsonObject taskObj || req["command"] is not JsonObject cmdObj)
            throw new EndpointFailureException("invalid_arguments");

        var taskId = RequireValidId(taskObj, "browserTaskId");
        var bindingId = RequireValidId(taskObj, "bindingId");
        var cmdKind = GetStr(cmdObj, "kind");
        if (string.IsNullOrEmpty(cmdKind))
            throw new EndpointFailureException("invalid_arguments");
        if (expectObserveOnly && !string.Equals(cmdKind, "observe", StringComparison.Ordinal))
            throw new EndpointFailureException("invalid_page_command");

        TaskRecord task;
        TargetRecord target;
        lock (stateLock)
        {
            task = RequireActiveTaskUnlocked(taskId, bindingId);
            if (task.TargetNumIds.Count == 0)
                throw new EndpointFailureException("page_unavailable");
            if (!targetsByPageRef.TryGetValue(pageRef, out target!)
                || target.Closed
                || !string.Equals(target.BindingId, task.BindingId, StringComparison.Ordinal))
            {
                var (fCode, fDetail) = target == null
                    ? ("stalePageReference", "unknownPageReference")
                    : target.Closed
                        ? ("pageGone", "removedPage")
                        : ("unauthorized", "wrongTask");
                var rejReport = BuildRejectedReportEnvelope(opId, pageRef, taskId, bindingId, fCode, fDetail, null, 0);
                return new JsonObject
                {
                    ["report"] = rejReport,
                    ["owner"] = BuildOwnerJsonUnlocked(task, null),
                };
            }
        }

        // 若用户按 Esc 接管或任务处于 human 控制模式：拒绝执行并返回 stopped / controlUnavailable
        if (host.IsPausedByUser || string.Equals(task.ControlMode, "human", StringComparison.Ordinal))
        {
            var rejReport = BuildRejectedReportEnvelope(opId, pageRef, taskId, bindingId, "stopped", "controlUnavailable", target.LastDocumentKey, 0);
            lock (stateLock)
            {
                return new JsonObject
                {
                    ["report"] = rejReport,
                    ["owner"] = BuildOwnerJsonUnlocked(task, null),
                };
            }
        }

        // 按用户审批策略（ConfirmWrites / ConfirmAll / AutoAuthorizedTabs + 5m 任务放行）统一把关
        var isWrite = !ReadOnlyPageCommands.Contains(cmdKind);
        {
            var desc = DescribePageCommand(cmdKind, cmdObj);
            var mappedCmd = MapCommandForApproval(cmdKind);
            var approved = await host.RequestApprovalIfNeededAsync(
                mappedCmd,
                desc,
                cmdObj.ToJsonString(),
                isWriteAction: isWrite,
                ct).ConfigureAwait(false);
            if (!approved)
            {
                var rejReport = BuildRejectedReportEnvelope(opId, pageRef, taskId, bindingId, "unauthorized", "policyDenied", target.LastDocumentKey, 0);
                host.LogActivity("page." + cmdKind, desc, false, "user_declined");
                lock (stateLock)
                {
                    return new JsonObject
                    {
                        ["report"] = rejReport,
                        ["owner"] = BuildOwnerJsonUnlocked(task, null),
                    };
                }
            }
        }

        HashSet<string>? tabsBeforeClick = null;
        if (cmdKind is "click" or "clickAt")
        {
            try
            {
                var before = await host.ListLiveTabsAsync(ct).ConfigureAwait(false);
                tabsBeforeClick = new HashSet<string>(before.Select(x => x.Id), StringComparer.Ordinal);
            }
            catch { }
        }

        var observeAfterObj = req["observeAfter"] as JsonObject;
        var swExec = Stopwatch.StartNew();

        await cdpExecGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await host.EnsureTabAttachedAsync(target.CdpTabId, autoAuthorize: false, ct).ConfigureAwait(false);

            var execOutcome = await ExecuteCoreSdkCommandAsync(target, cmdKind, cmdObj, observeAfterObj, ct).ConfigureAwait(false);
            swExec.Stop();

            int? openedTabNumId = null;
            if (execOutcome.Ok && tabsBeforeClick != null)
            {
                try
                {
                    var after = await host.ListLiveTabsAsync(ct).ConfigureAwait(false);
                    var popup = after.FirstOrDefault(x => !tabsBeforeClick.Contains(x.Id));
                    if (popup != null && await ValidateAllowedNavigationUrlAsync(popup.Url, ct).ConfigureAwait(false) != null)
                    {
                        lock (stateLock)
                        {
                            if (!task.Retired && task.TargetNumIds.Count < MaxTargetsPerTask)
                            {
                                var num = GetOrAssignNumericTabIdUnlocked(popup.Id);
                                if (!targetsByNumId.ContainsKey(num))
                                {
                                    var pr = MakeId("page_");
                                    var tr = new TargetRecord
                                    {
                                        NumericId = num,
                                        CdpTabId = popup.Id,
                                        BindingId = task.BindingId,
                                        BrowserTaskId = task.BrowserTaskId,
                                        PageReference = pr,
                                        WasSharedByUser = false,
                                    };
                                    targetsByNumId[num] = tr;
                                    targetsByPageRef[pr] = tr;
                                    task.TargetNumIds.Add(num);
                                    openedTabNumId = num;
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            JsonObject reportEnvelope;
            if (!execOutcome.Ok)
            {
                reportEnvelope = BuildRejectedReportEnvelope(
                    opId, pageRef, taskId, bindingId,
                    execOutcome.FailureCode ?? "unavailable",
                    execOutcome.FailureDetail,
                    execOutcome.DocumentKey ?? target.LastDocumentKey,
                    (int)swExec.ElapsedMilliseconds);
                host.LogActivity("page." + cmdKind, execOutcome.AuditDetail, false, execOutcome.FailureDetail ?? execOutcome.FailureCode ?? "failed");
            }
            else
            {
                var obsNode = execOutcome.ObservationRelease ?? new JsonObject { ["kind"] = "notRequested" };
                var capNode = execOutcome.CaptureRelease;
                var obsMs = execOutcome.ObservationMs;

                if (observeAfterObj != null && !string.Equals(cmdKind, "observe", StringComparison.Ordinal))
                {
                    var swObs = Stopwatch.StartNew();
                    var (obsObj, metaObj, docKey, optCap) = await ObserveCoreAsync(target, observeAfterObj, ct).ConfigureAwait(false);
                    swObs.Stop();
                    obsMs = (int)swObs.ElapsedMilliseconds;
                    obsNode = new JsonObject { ["kind"] = "available", ["observation"] = obsObj };
                    if (optCap != null)
                        capNode = new JsonObject { ["kind"] = "available", ["capture"] = optCap };
                    execOutcome = execOutcome with { DocumentKey = docKey, PageMetadata = metaObj };
                }

                reportEnvelope = BuildReportEnvelope(
                    opId,
                    pageRef,
                    taskId,
                    bindingId,
                    outcome: new JsonObject { ["kind"] = "finished" },
                    effect: execOutcome.Effect,
                    receipt: new JsonObject { ["kind"] = "available", ["receipt"] = execOutcome.TypedReceipt! },
                    observation: obsNode,
                    documentKey: execOutcome.DocumentKey ?? target.LastDocumentKey,
                    pageMetadata: execOutcome.PageMetadata != null
                        ? BuildPageMetadataSnapshot(execOutcome.DocumentKey ?? target.LastDocumentKey, execOutcome.PageMetadata)
                        : null,
                    capture: capNode,
                    execMs: (int)swExec.ElapsedMilliseconds,
                    obsMs: obsMs);
                host.LogActivity("page." + cmdKind, execOutcome.AuditDetail, true, "ok");
            }

            lock (stateLock)
            {
                return new JsonObject
                {
                    ["report"] = reportEnvelope,
                    ["owner"] = BuildOwnerJsonUnlocked(task, selectedNumId: openedTabNumId),
                };
            }
        }
        finally
        {
            cdpExecGate.Release();
        }
    }

    private async Task<JsonObject> HandlePageCloseAsync(JsonObject p, CancellationToken ct)
    {
        if (GetPosInt(p, "apiVersion") != 2 || p["request"] is not JsonObject req)
            throw new EndpointFailureException("invalid_arguments");

        var opId = RequireValidId(req, "operationId");
        var pageRef = RequireValidId(req, "page");
        if (req["task"] is not JsonObject taskObj)
            throw new EndpointFailureException("invalid_arguments");

        var taskId = RequireValidId(taskObj, "browserTaskId");
        var bindingId = RequireValidId(taskObj, "bindingId");

        TargetRecord? target;
        lock (stateLock)
        {
            RequireActiveTaskUnlocked(taskId, bindingId);
            if (closeReceiptCache.TryGetValue(pageRef, out var cachedReceipt))
            {
                var cachedOpId = GetStr(cachedReceipt["receipt"] as JsonObject, "operationId");
                if (!string.Equals(cachedOpId, opId, StringComparison.Ordinal))
                    throw new EndpointFailureException("close_unavailable");
                return (JsonObject)cachedReceipt.DeepClone();
            }
            targetsByPageRef.TryGetValue(pageRef, out target);
        }

        var outcomeKind = "released";
        if (target != null && !target.Closed)
        {
            if (!target.WasSharedByUser)
            {
                try { await host.CloseTabAsync(target.CdpTabId, ct).ConfigureAwait(false); } catch { }
                outcomeKind = "closed";
            }
            lock (stateLock)
            {
                target.Closed = true;
                targetsByNumId.Remove(target.NumericId);
                targetsByPageRef.Remove(pageRef);
                if (tasksByBindingId.TryGetValue(bindingId, out var t))
                    t.TargetNumIds.Remove(target.NumericId);
            }
        }

        var envelope = new JsonObject
        {
            ["apiVersion"] = 2,
            ["receipt"] = new JsonObject
            {
                ["operationId"] = opId,
                ["outcome"] = new JsonObject { ["kind"] = outcomeKind },
                ["settlement"] = "settled",
            },
        };

        lock (stateLock)
        {
            if (closeReceiptCache.Count >= 64)
            {
                var firstKey = closeReceiptCache.Keys.FirstOrDefault();
                if (firstKey != null) closeReceiptCache.Remove(firstKey);
            }
            closeReceiptCache[pageRef] = (JsonObject)envelope.DeepClone();
        }
        host.LogActivity("page.close", pageRef, true, outcomeKind);
        return envelope;
    }

    // ------------------- core_sdk v2 具体页面命令执行 ------------------- //

    private sealed record CommandExecOutcome(
        bool Ok,
        string Effect,
        JsonObject? TypedReceipt,
        string? DocumentKey,
        JsonObject? PageMetadata,
        JsonObject? ObservationRelease = null,
        JsonObject? CaptureRelease = null,
        int ObservationMs = 0,
        string? FailureCode = null,
        string? FailureDetail = null,
        string AuditDetail = "");

    private async Task<CommandExecOutcome> ExecuteCoreSdkCommandAsync(
        TargetRecord target,
        string kind,
        JsonObject cmd,
        JsonObject? observeAfter,
        CancellationToken ct)
    {
        try
        {
            switch (kind)
            {
                case "info":
                {
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: true, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "info",
                        ["metadata"] = meta.DeepClone(),
                        ["document"] = docKey,
                    };
                    return new CommandExecOutcome(true, "notStarted", receipt, docKey, meta, AuditDetail: GetStr(meta, "url"));
                }

                case "observe":
                {
                    var swObs = Stopwatch.StartNew();
                    var opts = cmd["options"] as JsonObject ?? cmd;
                    var (obs, meta, docKey, optCap) = await ObserveCoreAsync(target, opts, ct).ConfigureAwait(false);
                    swObs.Stop();
                    var receipt = new JsonObject
                    {
                        ["kind"] = "observed",
                        ["observation"] = obs.DeepClone(),
                    };
                    return new CommandExecOutcome(
                        true,
                        "notStarted",
                        receipt,
                        docKey,
                        meta,
                        ObservationRelease: new JsonObject { ["kind"] = "available", ["observation"] = obs },
                        CaptureRelease: optCap != null ? new JsonObject { ["kind"] = "available", ["capture"] = optCap } : null,
                        ObservationMs: (int)swObs.ElapsedMilliseconds,
                        AuditDetail: GetStr(meta, "url"));
                }

                case "navigate":
                {
                    var rawUrl = GetStr(cmd, "url");
                    var safeUrl = await ValidateAllowedNavigationUrlAsync(rawUrl, ct).ConfigureAwait(false);
                    if (safeUrl == null)
                        return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "navigationBlocked", AuditDetail: rawUrl);

                    var beforeDoc = target.LastDocumentKey;
                    var beforeUrl = target.LastDocumentUrl;
                    var sw = Stopwatch.StartNew();
                    var navRes = await host.SendCdpAsync("Page.navigate", new { url = safeUrl }, ct).ConfigureAwait(false);
                    if (navRes.ValueKind == JsonValueKind.Object
                        && navRes.TryGetProperty("errorText", out var errEl)
                        && errEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(errEl.GetString()))
                    {
                        var errText = errEl.GetString()!;
                        if (!errText.Contains("ERR_ABORTED", StringComparison.OrdinalIgnoreCase))
                            return new CommandExecOutcome(false, "unknown", null, target.LastDocumentKey, null, FailureCode: "unavailable", AuditDetail: errText);
                    }
                    await host.WaitForNavigationAsync(beforeUrl, safeUrl, ct, timeoutMs: 12000).ConfigureAwait(false);
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();
                    var receipt = new JsonObject
                    {
                        ["kind"] = "navigation",
                        ["transition"] = BuildTransition("navigation", beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, beforeDoc != afterDoc),
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: safeUrl);
                }

                case "reload":
                {
                    var beforeDoc = target.LastDocumentKey;
                    var beforeUrl = target.LastDocumentUrl;
                    var sw = Stopwatch.StartNew();
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    await host.SendCdpAsync("Page.reload", new { ignoreCache = false }, ct).ConfigureAwait(false);
                    await host.WaitForNavigationAsync(beforeUrl, null, ct, timeoutMs: 10000).ConfigureAwait(false);
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();
                    var receipt = new JsonObject
                    {
                        ["kind"] = "navigation",
                        ["transition"] = BuildTransition("navigation", beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, true),
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: GetStr(meta, "url"));
                }

                case "history":
                {
                    var delta = GetSignedInt(cmd, "delta", -1);
                    if (delta == 0)
                        return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "unavailable", FailureDetail: "invalidArgument");

                    var hist = await host.SendCdpAsync("Page.getNavigationHistory", null, ct).ConfigureAwait(false);
                    var curIdx = hist.TryGetProperty("currentIndex", out var cEl) ? cEl.GetInt32() : 0;
                    var entries = hist.TryGetProperty("entries", out var eEl) && eEl.ValueKind == JsonValueKind.Array ? eEl : default;
                    var targetIdx = curIdx + delta;
                    if (entries.ValueKind != JsonValueKind.Array || targetIdx < 0 || targetIdx >= entries.GetArrayLength())
                        return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "unavailable", FailureDetail: "invalidArgument");

                    var targetEntry = entries[targetIdx];
                    var targetUrl = targetEntry.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : "";
                    if (await ValidateAllowedNavigationUrlAsync(targetUrl, ct).ConfigureAwait(false) == null)
                        return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "navigationBlocked", AuditDetail: targetUrl);

                    var beforeDoc = target.LastDocumentKey;
                    var beforeUrl = target.LastDocumentUrl;
                    var sw = Stopwatch.StartNew();
                    var entryId = targetEntry.GetProperty("id").GetInt32();
                    await host.SendCdpAsync("Page.navigateToHistoryEntry", new { entryId }, ct).ConfigureAwait(false);
                    await host.WaitForNavigationAsync(beforeUrl, targetUrl, ct, timeoutMs: 10000).ConfigureAwait(false);
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();
                    var receipt = new JsonObject
                    {
                        ["kind"] = "navigation",
                        ["transition"] = BuildTransition("navigation", beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, beforeDoc != afterDoc),
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: $"delta={delta}");
                }

                case "click":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var button = GetStr(cmd, "button").ToLowerInvariant();
                    if (button is not ("left" or "middle" or "right")) button = "left";
                    var clickCount = Math.Clamp(GetSignedInt(cmd, "clickCount", 1), 1, 3);

                    var (x, y) = await LocateRefCenterCoreAsync(refId, ct).ConfigureAwait(false);
                    var beforeDoc = target.LastDocumentKey;
                    var sw = Stopwatch.StartNew();
                    await DispatchMouseClickCoreAsync(x, y, button, clickCount, ct).ConfigureAwait(false);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    await host.WaitForDocumentReadyAsync(ct, timeoutMs: 4000).ConfigureAwait(false);
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();

                    var trKind = beforeDoc != afterDoc ? "navigation" : "noNavigation";
                    var receipt = new JsonObject
                    {
                        ["kind"] = "action",
                        ["resolution"] = "unchanged",
                        ["transition"] = BuildTransition(trKind, beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, beforeDoc != afterDoc),
                        ["obscuredBy"] = null,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: refId);
                }

                case "clickAt":
                {
                    var (x, y) = ExtractPoint(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var button = GetStr(cmd, "button").ToLowerInvariant();
                    if (button is not ("left" or "middle" or "right")) button = "left";
                    var clickCount = Math.Clamp(GetSignedInt(cmd, "clickCount", 1), 1, 3);

                    var beforeDoc = target.LastDocumentKey;
                    var sw = Stopwatch.StartNew();
                    await DispatchMouseClickCoreAsync(x, y, button, clickCount, ct).ConfigureAwait(false);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    await host.WaitForDocumentReadyAsync(ct, timeoutMs: 4000).ConfigureAwait(false);
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();

                    var trKind = beforeDoc != afterDoc ? "navigation" : "noNavigation";
                    var receipt = new JsonObject
                    {
                        ["kind"] = "action",
                        ["resolution"] = "unchanged",
                        ["transition"] = BuildTransition(trKind, beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, beforeDoc != afterDoc),
                        ["obscuredBy"] = null,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: $"({x:0},{y:0})");
                }

                case "hover":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var (x, y) = await LocateRefCenterCoreAsync(refId, ct).ConfigureAwait(false);
                    var beforeDoc = target.LastDocumentKey;
                    await host.SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "action",
                        ["resolution"] = "unchanged",
                        ["transition"] = BuildTransition("noNavigation", beforeDoc, afterDoc, 10, false),
                        ["obscuredBy"] = null,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: refId);
                }

                case "focus":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var resJson = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildFocusRefJs(refId), ct).ConfigureAwait(false);
                    CheckJsErrorOrStaleRef(resJson);
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "focus",
                        ["resolution"] = "unchanged",
                        ["focused"] = true,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, docKey, meta, AuditDetail: refId);
                }

                case "fill":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var text = cmd.ContainsKey("text") ? GetStr(cmd, "text") : GetStr(cmd, "value");
                    var append = string.Equals(GetStr(cmd, "mode"), "append", StringComparison.OrdinalIgnoreCase);
                    var submitObj = cmd["submit"] as JsonObject;
                    var shouldSubmit = submitObj != null || (cmd["submit"] is JsonValue sbv && sbv.TryGetValue<bool>(out var sb) && sb);

                    var beforeDoc = target.LastDocumentKey;
                    var sw = Stopwatch.StartNew();
                    bool fillSensitive;
                    string verification;
                    string observedValue;

                    var cdpFill = await host.FillRefAsync(refId, text, append, ct).ConfigureAwait(false);
                    if (cdpFill != null)
                    {
                        if (!cdpFill.Ok)
                        {
                            if (cdpFill.StaleRef)
                                throw new StaleElementRefException(cdpFill.Error ?? $"Element not found: {refId}");
                            return new CommandExecOutcome(
                                false, "notStarted", null, target.LastDocumentKey, null,
                                FailureCode: cdpFill.NotActionable ? "notActionable" : "unavailable",
                                AuditDetail: cdpFill.Error ?? refId);
                        }
                        fillSensitive = cdpFill.Sensitive;
                        verification = cdpFill.Verification;
                        observedValue = cdpFill.ObservedValue;
                    }
                    else
                    {
                        var fillJson = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildFillRefJs(refId, text, append), ct).ConfigureAwait(false);
                        CheckJsErrorOrStaleRef(fillJson);
                        fillSensitive = IsJsResultSensitive(fillJson);
                        verification = "exact";
                        observedValue = fillSensitive ? "[REDACTED_PASSWORD]" : text;
                    }

                    var submitState = "notRequested";
                    if (shouldSubmit)
                    {
                        if (string.Equals(verification, "mismatch", StringComparison.Ordinal))
                        {
                            submitState = "suppressedByMismatch";
                        }
                        else
                        {
                            var submitChords = submitObj != null && submitObj["keys"] is JsonArray skArr && skArr.Count > 0
                                ? ExtractPressChords(submitObj)
                                : new List<string> { "Enter" };
                            foreach (var sc in submitChords)
                            {
                                await host.DispatchKeyChordAsync(sc, ct).ConfigureAwait(false);
                                await Task.Delay(40, ct).ConfigureAwait(false);
                            }
                            await Task.Delay(350, ct).ConfigureAwait(false);
                            await host.WaitForDocumentReadyAsync(ct, timeoutMs: 4000).ConfigureAwait(false);
                            submitState = "acknowledged";
                        }
                    }
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();
                    var trKind = beforeDoc != afterDoc ? "navigation" : "noNavigation";
                    var receipt = new JsonObject
                    {
                        ["kind"] = "fill",
                        ["resolution"] = "unchanged",
                        ["verification"] = verification,
                        ["observedValue"] = fillSensitive ? "[REDACTED_PASSWORD]" : observedValue,
                        ["submit"] = submitState,
                        ["transition"] = BuildTransition(trKind, beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, beforeDoc != afterDoc),
                        ["diagnostics"] = null,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: $"{refId} len={text.Length} verify={verification}");
                }

                case "fillAt":
                {
                    var (x, y) = ExtractPoint(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var text = cmd.ContainsKey("text") ? GetStr(cmd, "text") : GetStr(cmd, "value");
                    var append = string.Equals(GetStr(cmd, "mode"), "append", StringComparison.OrdinalIgnoreCase);
                    var beforeDoc = target.LastDocumentKey;
                    var sw = Stopwatch.StartNew();

                    bool fillAtSensitive;
                    string verification;
                    string observedValue;

                    var cdpFillAt = await host.FillAtAsync(x, y, text, append, ct).ConfigureAwait(false);
                    if (cdpFillAt != null)
                    {
                        if (!cdpFillAt.Ok)
                        {
                            return new CommandExecOutcome(
                                false, "notStarted", null, target.LastDocumentKey, null,
                                FailureCode: cdpFillAt.NotActionable ? "notActionable" : "unavailable",
                                AuditDetail: cdpFillAt.Error ?? $"({x:0},{y:0})");
                        }
                        fillAtSensitive = cdpFillAt.Sensitive;
                        verification = cdpFillAt.Verification;
                        observedValue = cdpFillAt.ObservedValue;
                    }
                    else
                    {
                        var resJson = await host.EvaluateJsonAsync(LocalBrowserCdpSession.BuildFillAtJs(x, y, text, append), ct).ConfigureAwait(false);
                        CheckJsErrorOrStaleRef(resJson);
                        fillAtSensitive = IsJsResultSensitive(resJson);
                        verification = "exact";
                        observedValue = fillAtSensitive ? "[REDACTED_PASSWORD]" : text;
                    }

                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();
                    var trKind = beforeDoc != afterDoc ? "navigation" : "noNavigation";
                    var receipt = new JsonObject
                    {
                        ["kind"] = "fill",
                        ["resolution"] = "unchanged",
                        ["verification"] = verification,
                        ["observedValue"] = fillAtSensitive ? "[REDACTED_PASSWORD]" : observedValue,
                        ["submit"] = "notRequested",
                        ["transition"] = BuildTransition(trKind, beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, beforeDoc != afterDoc),
                        ["diagnostics"] = null,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: $"({x:0},{y:0}) len={text.Length} verify={verification}");
                }

                case "select":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var value = cmd.ContainsKey("value") ? GetStr(cmd, "value") : GetStr(cmd, "option");
                    var resJson = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildSelectRefJs(refId, value), ct).ConfigureAwait(false);
                    CheckJsErrorOrStaleRef(resJson);
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "select",
                        ["resolution"] = "unchanged",
                        ["selected"] = true,
                        ["changed"] = true,
                        ["value"] = value,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, docKey, meta, AuditDetail: $"{refId}={value}");
                }

                case "check":
                case "setChecked":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var want = cmd["checked"] is JsonValue cv && cv.TryGetValue<bool>(out var b) && b;
                    var resJson = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildCheckRefJs(refId, want), ct).ConfigureAwait(false);
                    CheckJsErrorOrStaleRef(resJson);
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "setChecked",
                        ["resolution"] = "unchanged",
                        ["changed"] = true,
                        ["checked"] = want,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, docKey, meta, AuditDetail: $"{refId}={want}");
                }

                case "press":
                {
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    if (cmd["target"] is JsonObject targetObj && string.Equals(GetStr(targetObj, "kind"), "element", StringComparison.Ordinal))
                    {
                        var refId = ExtractNormalizedElementRef(targetObj);
                        var focusRes = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildFocusRefJs(refId), ct).ConfigureAwait(false);
                        CheckJsErrorOrStaleRef(focusRes);
                    }
                    var beforeDoc = target.LastDocumentKey;
                    var sw = Stopwatch.StartNew();
                    var chords = ExtractPressChords(cmd);
                    foreach (var chord in chords)
                    {
                        await host.DispatchKeyChordAsync(chord, ct).ConfigureAwait(false);
                        await Task.Delay(40, ct).ConfigureAwait(false);
                    }
                    await Task.Delay(180, ct).ConfigureAwait(false);
                    var (meta, afterDoc) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    sw.Stop();
                    var trKind = beforeDoc != afterDoc ? "navigation" : "noNavigation";
                    var receipt = new JsonObject
                    {
                        ["kind"] = "action",
                        ["resolution"] = "unchanged",
                        ["transition"] = BuildTransition(trKind, beforeDoc, afterDoc, (int)sw.ElapsedMilliseconds, beforeDoc != afterDoc),
                        ["obscuredBy"] = null,
                    };
                    return new CommandExecOutcome(true, "completed", receipt, afterDoc, meta, AuditDetail: string.Join(" ", chords));
                }

                case "scroll":
                {
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var op = cmd["operation"] as JsonObject ?? cmd;
                    var opKind = GetStr(op, "kind");
                    if (string.Equals(opKind, "reveal", StringComparison.Ordinal))
                    {
                        var refId = ExtractNormalizedElementRef(op);
                        var resJson = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildLocateRefJs(refId), ct).ConfigureAwait(false);
                        CheckJsErrorOrStaleRef(resJson);
                    }
                    else if (string.Equals(opKind, "pageToEdge", StringComparison.Ordinal))
                    {
                        var edge = GetStr(op, "edge").ToLowerInvariant();
                        await host.EvaluateJsonAsync(LocalBrowserCdpSession.BuildScrollJs("", "down", 0, edge == "top" ? "top" : "bottom"), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var refId = "";
                        if (op["target"] is JsonObject to && string.Equals(GetStr(to, "kind"), "element", StringComparison.Ordinal))
                            refId = ExtractNormalizedElementRef(to);
                        var dir = GetStr(op, "direction").ToLowerInvariant();
                        if (string.IsNullOrEmpty(dir)) dir = "down";
                        var pixels = Math.Clamp(GetSignedInt(op, "pixels", 600), 50, 8000);
                        if (!string.IsNullOrEmpty(refId))
                            await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildScrollJs(refId, dir, pixels, ""), ct).ConfigureAwait(false);
                        else
                            await host.EvaluateJsonAsync(LocalBrowserCdpSession.BuildScrollJs("", dir, pixels, ""), ct).ConfigureAwait(false);
                    }
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "scroll",
                        ["resolution"] = "unchanged",
                    };
                    return new CommandExecOutcome(true, "completed", receipt, docKey, meta, AuditDetail: opKind);
                }

                case "scrollAt":
                {
                    var (x, y) = ExtractPoint(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var dir = GetStr(cmd, "direction").ToLowerInvariant();
                    if (string.IsNullOrEmpty(dir)) dir = "down";
                    var pixels = Math.Clamp(GetSignedInt(cmd, "pixels", 600), 50, 8000);
                    await host.EvaluateJsonAsync(LocalBrowserCdpSession.BuildScrollAtJs(x, y, dir, pixels), ct).ConfigureAwait(false);
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "scroll",
                        ["resolution"] = "unchanged",
                    };
                    return new CommandExecOutcome(true, "completed", receipt, docKey, meta, AuditDetail: $"({x:0},{y:0}) {dir}");
                }

                case "wait":
                {
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: true, ct).ConfigureAwait(false);
                    var cond = cmd["condition"] as JsonObject ?? new JsonObject();
                    var opts = cmd["options"] as JsonObject;
                    var timeoutMs = Math.Clamp(GetSignedInt(opts, "timeoutMs", 5000), 100, 30_000);
                    var pollMs = Math.Clamp(GetSignedInt(opts, "pollMs", 200), 50, 2000);
                    var condKind = GetStr(cond, "kind");
                    var matched = true;

                    if (string.Equals(condKind, "delay", StringComparison.Ordinal))
                    {
                        var delayMs = Math.Clamp(GetSignedInt(cond, "durationMs", 500), 0, 15_000);
                        if (delayMs > 0) await Task.Delay(delayMs, ct).ConfigureAwait(false);
                        await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: true, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var waitText = condKind == "pageTextPresent" ? GetStr(cond, "text") : "";
                        var absentText = condKind == "pageTextAbsent" ? GetStr(cond, "text") : "";
                        var refId = "";
                        var stateStr = "";
                        var expectedVal = "";
                        if (condKind == "elementState")
                        {
                            refId = ExtractNormalizedElementRef(cond);
                            if (cond["state"] is JsonObject stObj)
                            {
                                var sk = GetStr(stObj, "kind");
                                stateStr = sk switch
                                {
                                    "checked" => (stObj["checked"] is JsonValue bcv && bcv.TryGetValue<bool>(out var cb) && !cb) ? "unchecked" : "checked",
                                    "valueEquals" => "value",
                                    _ => sk.ToLowerInvariant(),
                                };
                                expectedVal = GetStr(stObj, "expected");
                            }
                        }

                        var deadline = Environment.TickCount64 + timeoutMs;
                        matched = false;
                        while (Environment.TickCount64 < deadline)
                        {
                            ct.ThrowIfCancellationRequested();
                            await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: true, ct).ConfigureAwait(false);
                            var multiMatched = await host.CheckWaitConditionMultiFrameAsync(waitText, absentText, refId, stateStr, expectedVal, ct).ConfigureAwait(false);
                            bool isMatched;
                            if (multiMatched.HasValue)
                            {
                                isMatched = multiMatched.Value;
                            }
                            else
                            {
                                var res = await host.EvaluateJsonAsync(
                                    LocalBrowserCdpSession.BuildWaitCheckJs(waitText, absentText, refId, stateStr, expectedVal), ct).ConfigureAwait(false);
                                isMatched = string.Equals(res, "true", StringComparison.OrdinalIgnoreCase);
                            }
                            if (isMatched)
                            {
                                matched = true;
                                break;
                            }
                            await Task.Delay(pollMs, ct).ConfigureAwait(false);
                        }
                    }

                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: true, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "wait",
                        ["matched"] = matched,
                        ["document"] = docKey,
                    };
                    return new CommandExecOutcome(true, "notStarted", receipt, docKey, meta, AuditDetail: $"{condKind} matched={matched}");
                }

                case "readPage":
                {
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var readKind = string.Equals(GetStr(cmd, "read"), "html", StringComparison.OrdinalIgnoreCase) ? "html" : "text";
                    var content = await host.ReadPageMultiFrameAsync(readKind, ct).ConfigureAwait(false);
                    if (content == null)
                    {
                        var raw = await host.EvaluateJsonAsync(LocalBrowserCdpSession.BuildReadPageJs(readKind), ct).ConfigureAwait(false);
                        content = "";
                        try
                        {
                            if (JsonNode.Parse(raw) is JsonObject o)
                                content = GetStr(o, "text");
                        }
                        catch { }
                    }
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "pageRead",
                        ["read"] = readKind,
                        ["text"] = content,
                        ["document"] = docKey,
                    };
                    return new CommandExecOutcome(true, "notStarted", receipt, docKey, meta, AuditDetail: $"{readKind} len={content.Length}");
                }

                case "readElement":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var readSpec = cmd["read"] as JsonObject ?? new JsonObject { ["kind"] = "text" };
                    var valObj = await ReadSingleElementValueAsync(refId, readSpec, ct).ConfigureAwait(false);
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "elementRead",
                        ["resolution"] = "unchanged",
                        ["value"] = valObj,
                    };
                    return new CommandExecOutcome(true, "notStarted", receipt, docKey, meta, AuditDetail: refId);
                }

                case "readElementFields":
                {
                    var refId = ExtractNormalizedElementRef(cmd);
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var valuesArr = new JsonArray();
                    if (cmd["reads"] is JsonArray readsArr)
                    {
                        foreach (var item in readsArr)
                        {
                            if (item is JsonObject spec)
                                valuesArr.Add(await ReadSingleElementValueAsync(refId, spec, ct).ConfigureAwait(false));
                        }
                    }
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var receipt = new JsonObject
                    {
                        ["kind"] = "elementReads",
                        ["resolution"] = "unchanged",
                        ["values"] = valuesArr,
                    };
                    return new CommandExecOutcome(true, "notStarted", receipt, docKey, meta, AuditDetail: refId);
                }

                case "capture":
                {
                    await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: false, ct).ConfigureAwait(false);
                    var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: false, ct).ConfigureAwait(false);
                    var capObj = await CaptureScreenshotCoreAsync(target, meta, docKey, ct).ConfigureAwait(false);
                    var capturedReceipt = (JsonObject)capObj.DeepClone();
                    capturedReceipt["kind"] = "captured";
                    capturedReceipt["challengeProof"] = null;
                    return new CommandExecOutcome(
                        true,
                        "notStarted",
                        capturedReceipt,
                        docKey,
                        meta,
                        CaptureRelease: new JsonObject { ["kind"] = "available", ["capture"] = capObj },
                        AuditDetail: GetStr(meta, "url"));
                }

                default:
                    return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "unsupported", FailureDetail: "unsupportedCommand", AuditDetail: kind);
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "navigationBlocked", AuditDetail: ex.Message);
        }
        catch (StaleElementRefException ex)
        {
            return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "staleRef", AuditDetail: ex.Message);
        }
        catch (ArgumentException ex)
        {
            return new CommandExecOutcome(false, "notStarted", null, target.LastDocumentKey, null, FailureCode: "unavailable", FailureDetail: "invalidArgument", AuditDetail: ex.Message);
        }
        catch (TimeoutException ex)
        {
            return new CommandExecOutcome(false, "unknown", null, target.LastDocumentKey, null, FailureCode: "timeout", AuditDetail: ex.Message);
        }
    }

    private sealed class StaleElementRefException : Exception
    {
        public StaleElementRefException(string msg) : base(msg) { }
    }

    private static bool IsJsResultSensitive(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("sensitive", out var sEl)
                   && sEl.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    private async Task<(JsonObject Observation, JsonObject Metadata, string DocKey, JsonObject? Capture)> ObserveCoreAsync(
        TargetRecord target,
        JsonObject? options,
        CancellationToken ct)
    {
        var href = await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank: true, ct).ConfigureAwait(false);
        var (meta, docKey) = await ReadMetadataSnapshotCoreAsync(target, allowAboutBlank: true, ct).ConfigureAwait(false);

        var scopeId = MakeId("scope_");
        target.LastRefScope = scopeId;
        var textSb = new StringBuilder(4096);
        var controlFacts = new JsonArray();
        var signals = new JsonArray();
        var redactions = new JsonArray();

        if (!string.Equals(href, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            var rawObs = await host.ObserveMultiFrameJsonAsync(ct).ConfigureAwait(false);
            if (JsonNode.Parse(rawObs) is JsonObject obsJson)
            {
                var title = GetStr(obsJson, "title");
                var url = GetStr(obsJson, "url");
                textSb.Append("Page: ").Append(string.IsNullOrEmpty(title) ? "(untitled)" : title)
                    .Append(" (").Append(url).AppendLine(")");

                var passwordCount = 0;
                if (obsJson["elements"] is JsonArray els && els.Count > 0)
                {
                    textSb.AppendLine();
                    textSb.AppendLine("Interactive elements:");
                    foreach (var item in els)
                    {
                        if (item is not JsonObject el) continue;
                        var rawRef = GetStr(el, "ref");
                        var refKey = rawRef.StartsWith('@') ? rawRef[1..] : rawRef;
                        var tag = GetStr(el, "tag");
                        var role = GetStr(el, "role");
                        var type = GetStr(el, "type");
                        var label = GetStr(el, "label");
                        var val = GetStr(el, "value");
                        if (string.IsNullOrEmpty(role))
                            role = MapTagToAriaRole(tag, type);

                        if (label == "[REDACTED_PASSWORD]" || val == "[REDACTED_PASSWORD]" || type == "password")
                            passwordCount++;

                        textSb.Append('[').Append(refKey).Append("] ").Append(role);
                        if (!string.IsNullOrEmpty(label))
                            textSb.Append(" \"").Append(label).Append('"');
                        if (!string.IsNullOrEmpty(val))
                            textSb.Append(" value=\"").Append(val).Append('"');
                        if (el["checked"] is JsonValue cbv && cbv.TryGetValue<bool>(out var isChk))
                            textSb.Append(isChk ? " checked" : " unchecked");
                        if (el["disabled"] is JsonValue dv && dv.TryGetValue<bool>(out var isDis) && isDis)
                            textSb.Append(" disabled");
                        textSb.AppendLine();

                        controlFacts.Add(new JsonObject
                        {
                            ["reference"] = refKey,
                            ["role"] = role,
                            ["name"] = label,
                            ["displayLabel"] = label,
                            ["credentialFillUrl"] = "",
                        });
                    }
                }

                if (passwordCount > 0)
                {
                    signals.Add(new JsonObject { ["signal"] = "passwordInputPresent", ["ruleId"] = "dom.password" });
                    redactions.Add(new JsonObject { ["kind"] = "password", ["items"] = passwordCount });
                }

                var pageText = GetStr(obsJson, "text");
                if (!string.IsNullOrWhiteSpace(pageText))
                {
                    textSb.AppendLine();
                    textSb.AppendLine("Visible text:");
                    textSb.Append(pageText);
                }
            }
        }
        else
        {
            textSb.AppendLine("Page: about:blank (empty tab)");
        }

        JsonObject? optCapture = null;
        if (options != null && options["capture"] is JsonObject && !string.Equals(href, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            try { optCapture = await CaptureScreenshotCoreAsync(target, meta, docKey, ct).ConfigureAwait(false); }
            catch { }
        }

        var observation = new JsonObject
        {
            ["text"] = textSb.ToString(),
            ["scope"] = scopeId,
            ["document"] = docKey,
            ["metadata"] = meta.DeepClone(),
            ["signals"] = signals,
            ["signalDiagnostics"] = null,
            ["controlFacts"] = controlFacts,
            ["blockingLocator"] = null,
            ["redactions"] = redactions,
            ["viewMotion"] = null,
            ["renderFence"] = null,
        };
        return (observation, meta, docKey, optCapture);
    }

    private async Task<(JsonObject Metadata, string DocKey)> ReadMetadataSnapshotCoreAsync(
        TargetRecord target,
        bool allowAboutBlank,
        CancellationToken ct)
    {
        var href = await host.EnsureCurrentPageUrlSafeAsync(allowAboutBlank, ct).ConfigureAwait(false);
        var raw = await host.EvaluateJsonAsync(LocalBrowserCdpSession.BuildDetailedPageInfoJs(), ct).ConfigureAwait(false);
        var info = JsonNode.Parse(raw) as JsonObject ?? new JsonObject();

        var url = GetStr(info, "url");
        if (string.IsNullOrWhiteSpace(url)) url = href;
        var title = LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(GetStr(info, "title"), 160);
        var contentType = GetStr(info, "contentType");
        if (string.IsNullOrWhiteSpace(contentType)) contentType = "text/html";

        var w = GetDouble(info, "width", 1280);
        var h = GetDouble(info, "height", 800);
        var dpr = GetDouble(info, "deviceScaleFactor", 1);
        var scrollX = GetDouble(info, "scrollX", 0);
        var scrollY = GetDouble(info, "scrollY", 0);
        var scrollMaxY = (long)Math.Max(0, GetDouble(info, "scrollMaxY", 0));

        if (!string.Equals(target.LastDocumentUrl, url, StringComparison.Ordinal))
        {
            target.LastDocumentUrl = url;
            target.LastDocumentKey = MakeId("doc_");
        }
        target.LastViewportScope = MakeId("vp_");
        host.UpdateActiveTabMetadata(url, title);

        var meta = new JsonObject
        {
            ["url"] = url,
            ["title"] = title,
            ["viewport"] = new JsonObject
            {
                ["width"] = w,
                ["height"] = h,
                ["deviceScaleFactor"] = dpr,
                ["scope"] = target.LastViewportScope,
                ["scrollX"] = scrollX,
                ["scrollY"] = scrollY,
                ["scrollMaxY"] = scrollMaxY,
            },
            ["contentType"] = contentType,
        };
        return (meta, target.LastDocumentKey);
    }

    private async Task<JsonObject> CaptureScreenshotCoreAsync(
        TargetRecord target,
        JsonObject meta,
        string docKey,
        CancellationToken ct)
    {
        var shot = await host.SendCdpAsync("Page.captureScreenshot", new { format = "jpeg", quality = 80, fromSurface = true }, ct).ConfigureAwait(false);
        var b64 = shot.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "") : "";
        var vp = meta["viewport"] as JsonObject ?? new JsonObject();
        var w = Math.Max(1, (int)Math.Round(GetDouble(vp, "width", 1280)));
        var h = Math.Max(1, (int)Math.Round(GetDouble(vp, "height", 800)));

        return new JsonObject
        {
            ["image"] = new JsonObject
            {
                ["width"] = w,
                ["height"] = h,
                ["encoded"] = new JsonObject
                {
                    ["mimeType"] = "image/jpeg",
                    ["base64"] = b64,
                },
            },
            ["document"] = docKey,
            ["scope"] = new JsonObject
            {
                ["document"] = docKey,
                ["viewport"] = target.LastViewportScope,
            },
            ["viewport"] = vp.DeepClone(),
            ["redactionsPresent"] = false,
            ["region"] = new JsonObject
            {
                ["x"] = 0.0,
                ["y"] = 0.0,
                ["width"] = (double)w,
                ["height"] = (double)h,
            },
            ["imageLoads"] = new JsonObject { ["status"] = "unavailable" },
        };
    }

    private async Task<JsonObject> ReadSingleElementValueAsync(string refId, JsonObject readSpec, CancellationToken ct)
    {
        var kind = GetStr(readSpec, "kind").ToLowerInvariant();
        if (string.IsNullOrEmpty(kind)) kind = "text";
        var attrName = GetStr(readSpec, "name");
        var raw = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildReadRefJs(refId, kind, attrName), ct).ConfigureAwait(false);
        CheckJsErrorOrStaleRef(raw);
        var parsed = JsonNode.Parse(raw) as JsonObject;
        var valNode = parsed?["value"];

        return kind switch
        {
            "html" => new JsonObject { ["kind"] = "html", ["value"] = valNode?.ToString() ?? "" },
            "value" => new JsonObject { ["kind"] = "value", ["value"] = valNode?.ToString() ?? "" },
            "checked" => new JsonObject { ["kind"] = "checked", ["value"] = valNode is JsonValue jv && jv.TryGetValue<bool>(out var b) && b },
            "attribute" => new JsonObject { ["kind"] = "attribute", ["name"] = attrName, ["value"] = valNode == null ? null : valNode.ToString() },
            _ => new JsonObject { ["kind"] = "text", ["value"] = valNode?.ToString() ?? "" },
        };
    }

    private async Task<(double X, double Y)> LocateRefCenterCoreAsync(string refId, CancellationToken ct)
    {
        try
        {
            var direct = await host.LocateRefCenterAsync(refId, ct).ConfigureAwait(false);
            if (direct.HasValue)
                return direct.Value;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            throw new StaleElementRefException(ex.Message);
        }
        var raw = await host.EvaluateForRefAsync(refId, LocalBrowserCdpSession.BuildLocateRefJs(refId), ct).ConfigureAwait(false);
        CheckJsErrorOrStaleRef(raw);
        using var doc = JsonDocument.Parse(raw);
        return (doc.RootElement.GetProperty("x").GetDouble(), doc.RootElement.GetProperty("y").GetDouble());
    }

    private async Task DispatchMouseClickCoreAsync(double x, double y, string button, int clickCount, CancellationToken ct)
    {
        await host.SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
        for (var i = 1; i <= clickCount; i++)
        {
            await host.SendCdpAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = i }, ct).ConfigureAwait(false);
            await host.SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = i }, ct).ConfigureAwait(false);
        }
    }

    private async Task<string?> ValidateAllowedNavigationUrlAsync(string rawUrl, CancellationToken ct)
    {
        var safe = await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(rawUrl, ct).ConfigureAwait(false);
        if (safe == null) return null;
        if (Uri.TryCreate(safe, UriKind.Absolute, out var uri))
        {
            var hostLower = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
            lock (stateLock)
            {
                var isExempt = false;
                foreach (var ex in blockedPolicyExemptHosts)
                {
                    if (hostLower == ex || hostLower.EndsWith("." + ex, StringComparison.Ordinal))
                    {
                        isExempt = true;
                        break;
                    }
                }
                if (!isExempt)
                {
                    foreach (var blocked in blockedPolicyHosts)
                    {
                        if (hostLower == blocked || hostLower.EndsWith("." + blocked, StringComparison.Ordinal))
                            return null;
                    }
                }
            }
        }
        return safe;
    }

    // ------------------- JSON 构造与辅助解析 ------------------- //

    private static JsonObject BuildEndpointRefusalPayload(string requestId, string code, bool ambiguousMutation)
        => new()
        {
            ["id"] = requestId,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = "Browser endpoint refused: " + code,
                ["ambiguous_mutation"] = ambiguousMutation,
            },
        };

    private static JsonObject BuildReportEnvelope(
        string opId,
        string pageRef,
        string taskId,
        string bindingId,
        JsonObject outcome,
        string effect,
        JsonObject receipt,
        JsonObject observation,
        string? documentKey,
        JsonObject? pageMetadata,
        JsonObject? capture,
        int execMs,
        int obsMs)
    {
        var report = new JsonObject
        {
            ["operationId"] = opId,
            ["page"] = pageRef,
            ["task"] = new JsonObject
            {
                ["browserTaskId"] = taskId,
                ["bindingId"] = bindingId,
            },
            ["outcome"] = outcome,
            ["effect"] = effect,
            ["progress"] = null,
            ["settlement"] = "settled",
            ["receipt"] = receipt,
            ["observation"] = observation,
            ["continuation"] = null,
            ["document"] = documentKey,
            ["timings"] = new JsonObject
            {
                ["queuedMs"] = 0,
                ["executionMs"] = Math.Max(0, execMs),
                ["observationMs"] = Math.Max(0, obsMs),
            },
        };
        if (pageMetadata != null) report["pageMetadata"] = pageMetadata;
        if (capture != null) report["capture"] = capture;
        return new JsonObject
        {
            ["apiVersion"] = 2,
            ["report"] = report,
        };
    }

    private static JsonObject BuildRejectedReportEnvelope(
        string opId,
        string pageRef,
        string taskId,
        string bindingId,
        string failureCode,
        string? failureDetail,
        string? documentKey,
        int execMs)
        => BuildReportEnvelope(
            opId, pageRef, taskId, bindingId,
            outcome: new JsonObject
            {
                ["kind"] = "rejected",
                ["failure"] = new JsonObject
                {
                    ["code"] = failureCode,
                    ["detail"] = failureDetail,
                },
            },
            effect: "notStarted",
            receipt: new JsonObject { ["kind"] = "notProduced" },
            observation: new JsonObject { ["kind"] = "unavailable", ["reason"] = "executionFailed" },
            documentKey: documentKey,
            pageMetadata: null,
            capture: null,
            execMs: execMs,
            obsMs: 0);

    private static JsonObject BuildPageMetadataSnapshot(string docKey, JsonObject metaObj)
        => new()
        {
            ["document"] = docKey,
            ["metadata"] = metaObj.DeepClone(),
        };

    private static JsonObject BuildTransition(string kind, string beforeDoc, string afterDoc, int waitedMs, bool changed)
        => new()
        {
            ["kind"] = kind,
            ["waitedMs"] = Math.Max(0, waitedMs),
            ["before"] = beforeDoc,
            ["after"] = afterDoc,
            ["documentChanged"] = changed,
            ["readiness"] = "ready",
        };

    private JsonObject BuildTaskIdentityJsonUnlocked(TaskRecord t)
        => new()
        {
            ["browser_instance_id"] = RuntimeIncarnation,
            ["websocket_generation"] = connectionGeneration,
            ["browser_task_id"] = t.BrowserTaskId,
            ["binding_id"] = t.BindingId,
            ["storage_mode"] = "shared",
            ["navigation_consent_mode"] = "enforced",
        };

    private JsonObject BuildBindingInventoryJsonUnlocked(TaskRecord t)
    {
        var obj = BuildTaskIdentityJsonUnlocked(t);
        obj["state"] = (!t.Retired && t.Generation == connectionGeneration) ? "active" : "retired";
        obj["control_epoch"] = t.ControlEpoch;
        obj["control_mode"] = t.ControlMode;
        obj["site_access"] = BuildSiteAccessArrayUnlocked(t);
        obj["pending_navigations"] = new JsonArray();
        obj["navigation_outcomes"] = new JsonArray();
        var recNumId = t.TargetNumIds.LastOrDefault(n => targetsByNumId.TryGetValue(n, out var tr) && !tr.Closed);
        if (recNumId > 0)
            obj["recovery_target_id"] = FormatTargetId(recNumId);
        return obj;
    }

    private static JsonArray BuildSiteAccessArrayUnlocked(TaskRecord t)
    {
        var arr = new JsonArray();
        foreach (var kv in t.SiteAccessDecisions)
        {
            arr.Add(new JsonObject
            {
                ["site"] = kv.Key,
                ["decision"] = kv.Value,
            });
        }
        return arr;
    }

    private JsonObject BuildOwnerJsonUnlocked(TaskRecord t, int? selectedNumId)
    {
        JsonObject MkTarget(int numId) => new()
        {
            ["kind"] = "cdpTarget",
            ["browserInstanceId"] = RuntimeIncarnation,
            ["targetId"] = FormatTargetId(numId),
        };
        var owned = new JsonArray();
        var ready = new JsonArray();
        foreach (var n in t.TargetNumIds)
        {
            if (!targetsByNumId.TryGetValue(n, out var tr) || tr.Closed) continue;
            owned.Add(MkTarget(n));
            ready.Add(MkTarget(n));
        }
        var controlStr = t.Retired
            ? "stopped"
            : (host.IsPausedByUser || t.ControlMode == "human" ? "human" : "automation");

        return new JsonObject
        {
            ["browserInstanceId"] = RuntimeIncarnation,
            ["generation"] = t.Generation,
            ["task"] = new JsonObject
            {
                ["browserTaskId"] = t.BrowserTaskId,
                ["bindingId"] = t.BindingId,
            },
            ["storageMode"] = "shared",
            ["browserContextId"] = null,
            ["control"] = controlStr,
            ["controlRevision"] = t.ControlEpoch,
            ["ownedTargets"] = owned,
            ["readyTargets"] = ready,
            ["selectedTarget"] = selectedNumId.HasValue ? MkTarget(selectedNumId.Value) : null,
        };
    }

    private void ValidateIdentityParams(JsonObject p)
    {
        var expectedGen = GetPosInt(p, "expected_websocket_generation");
        var expectedInst = TryGetValidId(p, "expected_browser_instance_id");
        lock (stateLock)
        {
            if (expectedGen != connectionGeneration || !string.Equals(expectedInst, RuntimeIncarnation, StringComparison.Ordinal))
                throw new EndpointFailureException("stale_connection");
        }
    }

    private TaskRecord RequireActiveTaskUnlocked(string taskId, string bindingId)
    {
        if (!tasksByTaskId.TryGetValue(taskId, out var t)
            || !string.Equals(t.BindingId, bindingId, StringComparison.Ordinal)
            || t.Retired
            || t.Generation != connectionGeneration)
        {
            throw new EndpointFailureException("stale_task");
        }
        return t;
    }

    private TaskRecord RequireActiveTaskByBindingUnlocked(string bindingId)
    {
        if (!tasksByBindingId.TryGetValue(bindingId, out var t)
            || t.Retired
            || t.Generation != connectionGeneration)
        {
            throw new EndpointFailureException("stale_task");
        }
        return t;
    }

    private int GetOrAssignNumericTabIdUnlocked(string cdpTabId)
    {
        if (cdpIdToNumId.TryGetValue(cdpTabId, out var existing))
            return existing;
        var num = nextNumericTabId++;
        cdpIdToNumId[cdpTabId] = num;
        numIdToCdpId[num] = cdpTabId;
        return num;
    }

    private static string FormatTargetId(int numId) => "tab:" + numId.ToString(CultureInfo.InvariantCulture);

    private static int? ParseTargetNumId(string? targetId)
    {
        if (string.IsNullOrEmpty(targetId)) return null;
        var m = TabTargetRegex.Match(targetId);
        if (!m.Success) return null;
        return int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    private static string ExtractNormalizedElementRef(JsonObject obj)
    {
        string raw = "";
        if (obj["element"] is JsonObject elObj)
            raw = GetStr(elObj, "ref");
        else if (obj["target"] is JsonObject tObj)
            raw = GetStr(tObj, "ref");
        else
            raw = GetStr(obj, "ref");

        return LocalBrowserCdpSession.ValidateRefFormat(raw);
    }

    private static (double X, double Y) ExtractPoint(JsonObject cmd)
    {
        if (cmd["point"] is not JsonObject pt)
            throw new ArgumentException("Missing point");
        return (GetDouble(pt, "x", 0), GetDouble(pt, "y", 0));
    }

    private static List<string> ExtractPressChords(JsonObject cmd)
    {
        var list = new List<string>();
        if (cmd["keys"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject chordObj) continue;
                var mods = new List<string>();
                if (chordObj["modifiers"] is JsonArray mArr)
                {
                    foreach (var m in mArr)
                    {
                        if (m is JsonValue mv && mv.TryGetValue<string>(out var ms) && !string.IsNullOrWhiteSpace(ms))
                            mods.Add(ms.Trim());
                    }
                }
                var keyStr = "";
                if (chordObj["key"] is JsonObject kObj)
                {
                    var kKind = GetStr(kObj, "kind");
                    if (kKind == "named")
                        keyStr = MapNamedKey(GetStr(kObj, "key"));
                    else if (kKind == "character")
                    {
                        // core_sdk v2 官方 Key::Character 字段名为 "value"（保留 "text" 兼容兜底）
                        keyStr = GetStr(kObj, "value");
                        if (string.IsNullOrEmpty(keyStr))
                            keyStr = GetStr(kObj, "text");
                    }
                }
                if (!string.IsNullOrEmpty(keyStr))
                    list.Add(mods.Count > 0 ? string.Join("+", mods) + "+" + keyStr : keyStr);
            }
        }
        if (list.Count == 0)
            throw new ArgumentException("press requires at least one key");
        return list;
    }

    private static string MapNamedKey(string named) => named switch
    {
        "enter" or "numpadEnter" => "Enter",
        "tab" => "Tab",
        "escape" => "Escape",
        "backspace" => "Backspace",
        "delete" => "Delete",
        "arrowUp" => "ArrowUp",
        "arrowDown" => "ArrowDown",
        "arrowLeft" => "ArrowLeft",
        "arrowRight" => "ArrowRight",
        "home" => "Home",
        "end" => "End",
        "pageUp" => "PageUp",
        "pageDown" => "PageDown",
        "space" => "Space",
        "insert" => "Insert",
        _ => named,
    };

    private static string MapTagToAriaRole(string tag, string type) => tag switch
    {
        "a" => "link",
        "button" => "button",
        "textarea" => "textbox",
        "select" => "combobox",
        "input" => type switch
        {
            "checkbox" => "checkbox",
            "radio" => "radio",
            "submit" or "button" or "reset" => "button",
            "search" => "searchbox",
            _ => "textbox",
        },
        _ => string.IsNullOrEmpty(tag) ? "generic" : tag,
    };

    private static string MapCommandForApproval(string coreKind) => coreKind switch
    {
        "navigate" => "browser.navigate",
        "click" or "clickAt" => "browser.click",
        "fill" or "fillAt" => "browser.fill",
        "select" => "browser.select",
        "check" or "setChecked" => "browser.check",
        "press" => "browser.press",
        "scroll" or "scrollAt" => "browser.scroll",
        "hover" => "browser.hover",
        "focus" => "browser.focus",
        "capture" => "browser.screenshot",
        "history" => "browser.history",
        "reload" => "browser.reload",
        _ => "browser." + coreKind,
    };

    private static string DescribePageCommand(string kind, JsonObject cmd) => kind switch
    {
        "navigate" => $"跳转到 {LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(GetStr(cmd, "url"), 140)}",
        "click" => $"点击元素 {GetStr(cmd["element"] as JsonObject, "ref")}",
        "clickAt" => $"点击坐标 ({GetDouble(cmd["point"] as JsonObject, "x", 0):0},{GetDouble(cmd["point"] as JsonObject, "y", 0):0})",
        "fill" => $"输入文本到 {GetStr(cmd["element"] as JsonObject, "ref")}（长度 {(cmd.ContainsKey("text") ? GetStr(cmd, "text") : GetStr(cmd, "value")).Length}）",
        "fillAt" => $"在坐标处输入文本（长度 {(cmd.ContainsKey("text") ? GetStr(cmd, "text") : GetStr(cmd, "value")).Length}）",
        "select" => $"选择下拉项「{LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(GetStr(cmd, "value"), 40)}」",
        "check" or "setChecked" => $"切换勾选状态 {GetStr(cmd["element"] as JsonObject, "ref")}",
        "press" => "在页面发送键盘按键",
        "scroll" or "scrollAt" => "滚动页面",
        "capture" => "截取当前共享标签页画面",
        "reload" => "刷新当前页面",
        "history" => "浏览器历史前进/后退",
        _ => "执行页面操作：" + kind,
    };

    private static string ExtractAuditSummary(string method, JsonObject p)
    {
        if (method.StartsWith("page.", StringComparison.Ordinal) && p["request"] is JsonObject r)
        {
            var cmdKind = GetStr(r["command"] as JsonObject, "kind");
            return string.IsNullOrEmpty(cmdKind) ? GetStr(r, "page") : cmdKind;
        }
        var t = GetStr(p, "browser_task_id");
        if (!string.IsNullOrEmpty(t)) return t;
        var b = GetStr(p, "binding_id");
        return b.Length > 12 ? b[..12] : b;
    }

    private static void CheckJsErrorOrStaleRef(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var errEl)
                && errEl.ValueKind == JsonValueKind.String)
            {
                var msg = errEl.GetString() ?? "Element error";
                if (msg.Contains("not found", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("not visible", StringComparison.OrdinalIgnoreCase))
                    throw new StaleElementRefException(msg);
                throw new InvalidOperationException(msg);
            }
        }
        catch (StaleElementRefException) { throw; }
        catch (InvalidOperationException) { throw; }
        catch { }
    }

    private static string MakeId(string prefix)
        => prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string? TryGetValidId(JsonObject? obj, string key)
    {
        var s = GetStr(obj, key);
        if (string.IsNullOrWhiteSpace(s) || s.Length > 512) return null;
        foreach (var ch in s) if (ch < 32) return null;
        return s;
    }

    private static string RequireValidId(JsonObject? obj, string key)
        => TryGetValidId(obj, key) ?? throw new EndpointFailureException("invalid_arguments");

    private static string GetStr(JsonObject? obj, string key)
        => obj != null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<string>(out var s)
            ? (s ?? "") : "";

    private static int GetPosInt(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return 0;
        if (jv.TryGetValue<int>(out var i) && i > 0) return i;
        if (jv.TryGetValue<long>(out var l) && l > 0 && l <= int.MaxValue) return (int)l;
        return 0;
    }

    private static int GetSignedInt(JsonObject? obj, string key, int def)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return def;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue) return (int)l;
        return def;
    }

    private static long GetNonNegLong(JsonObject? obj, string key)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return 0;
        if (jv.TryGetValue<long>(out var l) && l >= 0) return l;
        if (jv.TryGetValue<int>(out var i) && i >= 0) return i;
        return 0;
    }

    private static double GetDouble(JsonObject? obj, string key, double def)
    {
        if (obj == null || !obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return def;
        if (jv.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
        if (jv.TryGetValue<long>(out var l)) return l;
        return def;
    }
}
