using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuseLauncher.Core;

/// <summary>
/// 纯 .NET 8 Chrome DevTools Protocol (CDP) 本地浏览器控制会话：
/// - 零第三方自动化依赖（不依赖 Playwright/Selenium），直连本机 Chrome / Edge / Brave / Chromium 的 CDP WebSocket；
/// - 完整实现 Muse from Meta 全部 18 项 browser.* 命令 + browser.screenshot + browser.tabs；
/// - 严格隔离授权标签页集合（AuthorizedTabIds），仅允许操作用户显式授权或由代理创建的标签页；
/// - 内置密码/信用卡字段自动脱敏（[REDACTED_PASSWORD]）、一键接管暂停与透明活动审计日志。
/// </summary>
public sealed class LocalBrowserCdpSession : IAsyncDisposable, IDisposable
{
    private const int MaxActivityLogEntries = 500;
    private const int MaxCdpMessageBytes = 16 * 1024 * 1024;

    public sealed record CdpFillOutcome(
        bool Ok,
        bool Sensitive,
        string Verification,
        string ObservedValue,
        string? Error = null,
        bool StaleRef = false,
        bool NotActionable = false);

    private sealed record FrameContextBinding(string FrameId, int? ContextId, double OffsetX, double OffsetY);

    private readonly object stateLock = new();
    private readonly HashSet<string> authorizedTabIds = new(StringComparer.Ordinal);
    private readonly List<BrowserActivityLogEntry> activityLog = new();
    private readonly Dictionary<string, FrameContextBinding> refFrameMap = new(StringComparer.Ordinal);
    private readonly List<FrameContextBinding> lastObservedFrames = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pendingCdp = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly SemaphoreSlim attachGate = new(1, 1);

    private ClientWebSocket? ws;
    private CancellationTokenSource? receiveCts;
    private int nextCommandId = 1;
    private volatile bool pausedByUser;
    private int disposed;
    private bool IsDisposed => Volatile.Read(ref disposed) != 0;

    public int DebugPort { get; private set; }
    public string BrowserLabel { get; private set; } = "";
    public string ActiveTabId { get; private set; } = "";
    public string ActiveTabUrl { get; private set; } = "";
    public string ActiveTabTitle { get; private set; } = "";
    public bool IsConnected => ws?.State == WebSocketState.Open && !string.IsNullOrEmpty(ActiveTabId);
    public bool IsPausedByUser => pausedByUser;

    public event Action<BrowserActivityLogEntry>? ActivityLogged;

    public void PauseForUserTakeover()
    {
        pausedByUser = true;
        _ = TrySetFocusEmulationAsync(false);
    }

    public void ResumeAgentControl()
    {
        pausedByUser = false;
        _ = TrySetFocusEmulationAsync(true);
    }

    private async Task TrySetFocusEmulationAsync(bool enabled)
    {
        if (!IsConnected) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendCdpAsync("Emulation.setFocusEmulationEnabled", new { enabled }, cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    public void AuthorizeTab(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return;
        lock (stateLock) authorizedTabIds.Add(tabId.Trim());
    }

    public void RevokeTab(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return;
        lock (stateLock) authorizedTabIds.Remove(tabId.Trim());
    }

    public bool IsTabAuthorized(string? tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return false;
        lock (stateLock) return authorizedTabIds.Contains(tabId.Trim());
    }

    public IReadOnlyList<string> GetAuthorizedTabIds()
    {
        lock (stateLock) return authorizedTabIds.ToArray();
    }

    public IReadOnlyList<BrowserActivityLogEntry> GetActivityLog()
    {
        lock (stateLock) return activityLog.ToArray();
    }

    public void ClearActivityLog()
    {
        lock (stateLock) activityLog.Clear();
    }

    /// <summary>附着到本机指定端口与标签页的 CDP WebSocket（严格直连 127.0.0.1，串行化防并发互杀，并校验标签页 URL 协议与公网地址）。</summary>
    public async Task AttachToTabAsync(
        int debugPort,
        CdpTabTarget tab,
        string browserLabel,
        bool autoAuthorize = true,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(tab);
        if (!Uri.TryCreate(tab.WebSocketDebuggerUrl, UriKind.Absolute, out var wsUri)
            || (wsUri.Host != "127.0.0.1" && !string.Equals(wsUri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("仅允许连接本机回环 CDP 调试端点 (127.0.0.1)");

        // 禁止附着到 file://、chrome://、edge://、127.0.0.1 等受限或内网标签页（新建标签过渡中的 about:blank 除外）
        if (!string.IsNullOrWhiteSpace(tab.Url)
            && !string.Equals(tab.Url.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase)
            && await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(tab.Url, ct).ConfigureAwait(false) == null)
        {
            throw new UnauthorizedAccessException("目标标签页位于受限协议或内网/本机地址，已阻止附着与读取");
        }

        await attachGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            await DisconnectWebSocketCoreAsync().ConfigureAwait(false);

            var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            try
            {
                await socket.ConnectAsync(wsUri, ct).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            var cts = new CancellationTokenSource();
            lock (stateLock)
            {
                ws = socket;
                receiveCts = cts;
                DebugPort = debugPort;
                BrowserLabel = browserLabel ?? "";
                ActiveTabId = tab.Id;
                ActiveTabUrl = tab.Url ?? "";
                ActiveTabTitle = LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(tab.Title, 160);
                if (autoAuthorize) authorizedTabIds.Add(tab.Id);
            }

            _ = Task.Run(() => ReceiveLoopAsync(socket, cts), CancellationToken.None);

            // 开启基本域以便导航、跨源 iframe 观测与失焦窗口可信输入稳定工作（对齐官方 Chrome 扩展）
            try { await SendCdpAsync("Page.enable", null, ct).ConfigureAwait(false); } catch { }
            try { await SendCdpAsync("Runtime.enable", null, ct).ConfigureAwait(false); } catch { }
            try { await SendCdpAsync("DOM.enable", null, ct).ConfigureAwait(false); } catch { }
            if (!pausedByUser)
            {
                try { await SendCdpAsync("Emulation.setFocusEmulationEnabled", new { enabled = true }, ct).ConfigureAwait(false); } catch { }
            }
        }
        finally
        {
            attachGate.Release();
        }
    }

    public async Task DisconnectWebSocketAsync()
    {
        await attachGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectWebSocketCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            attachGate.Release();
        }
    }

    private async Task DisconnectWebSocketCoreAsync()
    {
        ClientWebSocket? oldWs;
        CancellationTokenSource? oldCts;
        lock (stateLock)
        {
            oldWs = ws;
            oldCts = receiveCts;
            ws = null;
            receiveCts = null;
            ActiveTabId = "";
            ActiveTabUrl = "";
            ActiveTabTitle = "";
            refFrameMap.Clear();
            lastObservedFrames.Clear();
        }
        try { oldCts?.Cancel(); } catch { }
        FailAllPending(new OperationCanceledException("CDP 连接已关闭"));
        if (oldWs != null)
        {
            try
            {
                if (oldWs.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await oldWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "detach", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch { }
            try { oldWs.Dispose(); } catch { }
        }
    }

    /// <summary>执行任意一条 Muse browser.* 标准动作，并自动记录脱敏审计日志。</summary>
    public async Task<BrowserActionResult> ExecuteCommandAsync(
        string command,
        JsonElement args,
        bool bypassPauseCheck = false,
        CancellationToken ct = default)
    {
        var cmd = (command ?? "").Trim().ToLowerInvariant();
        if (!LocalBrowserAgentProtocol.IsSupportedCommand(cmd))
        {
            var res = new BrowserActionResult(false, cmd, "不支持的浏览器指令", "{}", Error: "Unsupported command: " + cmd);
            LogActivity(cmd, "", false, res.Error!);
            return res;
        }

        if (pausedByUser && !bypassPauseCheck && cmd is not ("browser.status" or "browser.tabs"))
        {
            var res = new BrowserActionResult(false, cmd, "用户已接管暂停，AI 动作已中止", "{}", Error: "Paused by user takeover");
            LogActivity(cmd, "user_paused", false, res.Error!);
            return res;
        }

        try
        {
            if (cmd == "browser.status")
            {
                // 严禁向 LLM 暴露本机 debug_port，杜绝配合导航发起回环 CDP SSRF
                var site = "";
                if (Uri.TryCreate(ActiveTabUrl, UriKind.Absolute, out var curUri))
                    site = curUri.Host;
                var statusObj = new
                {
                    connected = IsConnected,
                    available = IsConnected && !pausedByUser && IsTabAuthorized(ActiveTabId),
                    browser = BrowserLabel,
                    session_id = ActiveTabId,
                    tab_id = ActiveTabId,
                    site,
                    url = ActiveTabUrl,
                    title = ActiveTabTitle,
                    control = pausedByUser ? "user" : "agent",
                    control_owner = pausedByUser ? "user" : "agent",
                    paused = pausedByUser,
                    authorized = IsTabAuthorized(ActiveTabId),
                    authorized_tab_count = GetAuthorizedTabIds().Count,
                    shared_tab_ids = GetAuthorizedTabIds(),
                };
                var json = JsonSerializer.Serialize(statusObj);
                var okRes = new BrowserActionResult(true, cmd, pausedByUser ? "用户接管中" : "AI 已就绪", json);
                LogActivity(cmd, ActiveTabUrl, true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.tabs")
            {
                var all = DebugPort > 0
                    ? await LocalBrowserCatalog.ListPageTabsAsync(DebugPort, ct).ConfigureAwait(false)
                    : Array.Empty<CdpTabTarget>();
                var authOnly = all.Where(t => IsTabAuthorized(t.Id))
                    .Select(t => new
                    {
                        id = t.Id,
                        title = LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(t.Title, 160),
                        url = t.Url,
                        active = t.Id == ActiveTabId,
                    })
                    .ToArray();
                var json = JsonSerializer.Serialize(new { tabs = authOnly });
                var okRes = new BrowserActionResult(true, cmd, $"已授权 {authOnly.Length} 个标签页", json);
                LogActivity(cmd, $"{authOnly.Length} tabs", true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.switch_tab")
            {
                if (DebugPort <= 0) throw new InvalidOperationException("尚未连接本地浏览器");
                var targetId = GetStr(args, "tab_id").Trim();
                if (string.IsNullOrEmpty(targetId))
                    throw new ArgumentException("browser.switch_tab 需要 tab_id 参数");
                if (!IsTabAuthorized(targetId))
                    throw new UnauthorizedAccessException("目标标签页未获得用户授权，已阻止切换");
                var all = await LocalBrowserCatalog.ListPageTabsAsync(DebugPort, ct).ConfigureAwait(false);
                var target = all.FirstOrDefault(t => string.Equals(t.Id, targetId, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException("目标标签页不存在或已关闭");
                if (await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(target.Url, ct).ConfigureAwait(false) == null)
                    throw new UnauthorizedAccessException("目标标签页当前位于受限/非公网地址，已阻止访问");
                await LocalBrowserCatalog.ActivateTabAsync(DebugPort, target.Id, ct).ConfigureAwait(false);
                await AttachToTabAsync(DebugPort, target, BrowserLabel, autoAuthorize: false, ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, "已切换到已授权标签页", obs);
                LogActivity(cmd, target.Url, true, $"switched to {target.Id}");
                return okRes;
            }

            // 若调用方传入了 session_id（且不同于当前活跃标签），仅允许切换到另一个已由用户显式授权的共享标签
            var requestedSessionId = GetStr(args, "session_id").Trim();
            if (!string.IsNullOrEmpty(requestedSessionId)
                && !string.Equals(requestedSessionId, ActiveTabId, StringComparison.Ordinal))
            {
                if (!IsTabAuthorized(requestedSessionId))
                    throw new UnauthorizedAccessException("指定的 session_id 未获得用户共享授权，已阻止访问");
                if (DebugPort <= 0)
                    throw new InvalidOperationException("尚未连接本地浏览器");
                var allTabs = await LocalBrowserCatalog.ListPageTabsAsync(DebugPort, ct).ConfigureAwait(false);
                var matchedTab = allTabs.FirstOrDefault(t => string.Equals(t.Id, requestedSessionId, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException("指定的共享标签页不存在或已关闭");
                if (await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(matchedTab.Url, ct).ConfigureAwait(false) == null)
                    throw new UnauthorizedAccessException("目标共享标签页位于受限或内网地址，已阻止访问");
                await LocalBrowserCatalog.ActivateTabAsync(DebugPort, matchedTab.Id, ct).ConfigureAwait(false);
                await AttachToTabAsync(DebugPort, matchedTab, BrowserLabel, autoAuthorize: false, ct).ConfigureAwait(false);
            }

            // 强制连接态 + 至少一个已授权标签页校验：在零标签页授权时绝不允许 browser.open 绕过授权强开新标签
            if (!IsConnected)
                throw new InvalidOperationException("尚未连接本地浏览器标签页");
            if (!IsTabAuthorized(ActiveTabId))
                throw new UnauthorizedAccessException("当前标签页未获得用户授权，已阻止 AI 访问");

            if (cmd == "browser.open")
            {
                var url = await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(GetStr(args, "url"), ct).ConfigureAwait(false)
                    ?? throw new ArgumentException("browser.open 仅允许公网 http:// 或 https:// 绝对网址（已拦截本机/内网/敏感协议）");
                if (DebugPort <= 0) throw new InvalidOperationException("尚未连接本地浏览器");
                var created = await LocalBrowserCatalog.CreateTabAsync(DebugPort, url, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("创建新标签页失败");
                await LocalBrowserCatalog.ActivateTabAsync(DebugPort, created.Id, ct).ConfigureAwait(false);
                await AttachToTabAsync(DebugPort, created, BrowserLabel, autoAuthorize: true, ct).ConfigureAwait(false);
                await WaitForDocumentReadyAsync(ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已打开新标签 {url}", obs);
                LogActivity(cmd, url, true, "opened authorized tab");
                return okRes;
            }

            if (cmd == "browser.close")
            {
                var closingId = ActiveTabId;
                var closingUrl = ActiveTabUrl;
                await DisconnectWebSocketAsync().ConfigureAwait(false);
                lock (stateLock)
                {
                    ActiveTabId = "";
                    ActiveTabUrl = "";
                    ActiveTabTitle = "";
                }
                var closed = DebugPort > 0 && await LocalBrowserCatalog.CloseTabAsync(DebugPort, closingId, ct).ConfigureAwait(false);
                RevokeTab(closingId);
                var json = JsonSerializer.Serialize(new { closed, tab_id = closingId });
                var okRes = new BrowserActionResult(true, cmd, closed ? "已关闭授权标签页" : "已断开标签页", json);
                LogActivity(cmd, closingUrl, true, okRes.Summary);
                return okRes;
            }

            if (cmd is "browser.screenshot" or "browser.capture")
            {
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var fmtRaw = GetStr(args, "image_format").Trim().ToLowerInvariant();
                var useJpeg = cmd == "browser.capture" && fmtRaw != "png";
                var cdpFormat = useJpeg ? "jpeg" : "png";
                var mime = useJpeg ? "image/jpeg" : "image/png";
                object shotParams = useJpeg
                    ? new { format = "jpeg", quality = 82, fromSurface = true }
                    : new { format = "png", fromSurface = true };
                var shot = await SendCdpAsync("Page.captureScreenshot", shotParams, ct).ConfigureAwait(false);
                var b64 = shot.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "") : "";
                var bytes = string.IsNullOrEmpty(b64) ? Array.Empty<byte>() : Convert.FromBase64String(b64);
                var info = await ReadPageInfoAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已截取页面 {cdpFormat.ToUpperInvariant()} ({bytes.Length / 1024} KB)", info, ScreenshotPng: bytes, ScreenshotMimeType: mime);
                LogActivity(cmd, ActiveTabUrl, true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.info")
            {
                var info = await ReadPageInfoAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, "已读取当前页面元信息", info);
                LogActivity(cmd, ActiveTabUrl, true, "info");
                return okRes;
            }

            if (cmd == "browser.observe")
            {
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, "已观测当前授权页面", obs);
                LogActivity(cmd, ActiveTabUrl, true, "observe");
                return okRes;
            }

            if (cmd == "browser.navigate")
            {
                var url = await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(GetStr(args, "url"), ct).ConfigureAwait(false)
                    ?? throw new ArgumentException("browser.navigate 仅允许公网 http:// 或 https:// 绝对网址（已拦截本机/内网/敏感协议）");
                await SendCdpAsync("Page.navigate", new { url }, ct).ConfigureAwait(false);
                await WaitForDocumentReadyAsync(ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已跳转至 {url}", obs);
                LogActivity(cmd, url, true, "navigated");
                return okRes;
            }

            if (cmd == "browser.reload")
            {
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                await SendCdpAsync("Page.reload", new { ignoreCache = false }, ct).ConfigureAwait(false);
                await WaitForDocumentReadyAsync(ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, "已刷新当前页面", obs);
                LogActivity(cmd, ActiveTabUrl, true, "reloaded");
                return okRes;
            }

            if (cmd == "browser.history")
            {
                var delta = GetInt(args, "delta", -1);
                var hist = await SendCdpAsync("Page.getNavigationHistory", null, ct).ConfigureAwait(false);
                var curIdx = hist.TryGetProperty("currentIndex", out var cEl) ? cEl.GetInt32() : 0;
                var entries = hist.TryGetProperty("entries", out var eEl) && eEl.ValueKind == JsonValueKind.Array ? eEl : default;
                var targetIdx = curIdx + delta;
                if (entries.ValueKind != JsonValueKind.Array || targetIdx < 0 || targetIdx >= entries.GetArrayLength())
                    throw new InvalidOperationException($"无法按 delta={delta} 切换历史记录");
                var targetEntry = entries[targetIdx];
                var targetUrl = targetEntry.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String
                    ? (uEl.GetString() ?? "") : "";
                // 后退/前进前强制校验历史目标 URL，杜绝借 history 绕过跳转到 file://、chrome:// 或 127.0.0.1
                if (await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(targetUrl, ct).ConfigureAwait(false) == null)
                    throw new UnauthorizedAccessException("历史目标页面属于受限或内网地址，已阻止通过 browser.history 访问");

                var entryId = targetEntry.GetProperty("id").GetInt32();
                await SendCdpAsync("Page.navigateToHistoryEntry", new { entryId }, ct).ConfigureAwait(false);
                await WaitForDocumentReadyAsync(ct).ConfigureAwait(false);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, delta < 0 ? "已后退一页" : "已前进一页", obs);
                LogActivity(cmd, ActiveTabUrl, true, $"history delta={delta}");
                return okRes;
            }

            if (cmd == "browser.read")
            {
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var refId = RequireRef(args);
                var mode = GetStr(args, "read");
                if (string.IsNullOrEmpty(mode)) mode = "text";
                var attr = GetStr(args, "attribute");
                var readJson = await EvaluateForRefInternalAsync(refId, BuildReadRefJs(refId, mode, attr), ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已读取 {refId} ({mode})", readJson);
                LogActivity(cmd, refId, true, $"read {mode}");
                return okRes;
            }

            if (cmd == "browser.focus")
            {
                var refId = RequireRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var focusJson = await EvaluateForRefInternalAsync(refId, BuildFocusRefJs(refId), ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已聚焦 {refId}", focusJson);
                LogActivity(cmd, refId, true, "focused");
                return okRes;
            }

            if (cmd == "browser.hover")
            {
                var refId = RequireRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var (x, y) = await LocateElementCenterAsync(refId, ct).ConfigureAwait(false);
                await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已悬停 {refId}", obs);
                LogActivity(cmd, refId, true, $"hover ({x:0},{y:0})");
                return okRes;
            }

            if (cmd == "browser.click")
            {
                var refId = RequireRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var button = GetStr(args, "button").ToLowerInvariant();
                if (button is not ("left" or "middle" or "right")) button = "left";
                var isDouble = GetBool(args, "double", false);
                HashSet<string>? tabsBeforeClick = null;
                if (DebugPort > 0)
                {
                    try
                    {
                        var before = await LocalBrowserCatalog.ListPageTabsAsync(DebugPort, ct).ConfigureAwait(false);
                        tabsBeforeClick = new HashSet<string>(before.Select(t => t.Id), StringComparer.Ordinal);
                    }
                    catch { }
                }

                var (x, y) = await LocateElementCenterAsync(refId, ct).ConfigureAwait(false);

                await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
                await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = 1 }, ct).ConfigureAwait(false);
                await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = 1 }, ct).ConfigureAwait(false);
                if (isDouble)
                {
                    await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button, clickCount = 2 }, ct).ConfigureAwait(false);
                    await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button, clickCount = 2 }, ct).ConfigureAwait(false);
                }
                await Task.Delay(350, ct).ConfigureAwait(false);

                // 跟踪 target="_blank" 弹窗：若本次点击打开了合法公网新标签，自动授权并切换跟踪
                if (DebugPort > 0 && tabsBeforeClick != null)
                {
                    try
                    {
                        var after = await LocalBrowserCatalog.ListPageTabsAsync(DebugPort, ct).ConfigureAwait(false);
                        var popup = after.FirstOrDefault(t => !tabsBeforeClick.Contains(t.Id));
                        if (popup != null && await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(popup.Url, ct).ConfigureAwait(false) != null)
                        {
                            await AttachToTabAsync(DebugPort, popup, BrowserLabel, autoAuthorize: true, ct).ConfigureAwait(false);
                        }
                    }
                    catch { }
                }

                await WaitForDocumentReadyAsync(ct, timeoutMs: 4000).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已{(isDouble ? "双击" : "点击")} {refId}", obs);
                LogActivity(cmd, refId, true, $"{button} click ({x:0},{y:0})");
                return okRes;
            }

            if (cmd == "browser.fill")
            {
                var refId = RequireRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var text = GetStr(args, "text");
                var append = GetBool(args, "append", false);
                var submit = GetBool(args, "submit", false);
                var fillOutcome = await FillElementInternalAsync(refId, text, append, ct).ConfigureAwait(false);
                if (!fillOutcome.Ok)
                    throw new InvalidOperationException(fillOutcome.Error ?? "输入失败");
                if (submit && !string.Equals(fillOutcome.Verification, "mismatch", StringComparison.Ordinal))
                {
                    await DispatchKeyChordAsync("Enter", ct).ConfigureAwait(false);
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    await WaitForDocumentReadyAsync(ct, timeoutMs: 4000).ConfigureAwait(false);
                }
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已在 {refId} 填入 {text.Length} 字 ({fillOutcome.Verification}){(submit ? "并回车提交" : "")}", obs);
                LogActivity(cmd, refId, true, $"fill len={text.Length} verify={fillOutcome.Verification} submit={submit}");
                return okRes;
            }

            if (cmd == "browser.select")
            {
                var refId = RequireRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var val = GetStr(args, "value");
                var resJson = await EvaluateForRefInternalAsync(refId, BuildSelectRefJs(refId, val), ct).ConfigureAwait(false);
                using (var d = JsonDocument.Parse(resJson))
                {
                    if (d.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                        throw new InvalidOperationException(errEl.GetString());
                }
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已在 {refId} 选择「{val}」", obs);
                LogActivity(cmd, refId, true, $"select {val}");
                return okRes;
            }

            if (cmd == "browser.check")
            {
                var refId = RequireRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var checkedVal = GetBool(args, "checked", true);
                var resJson = await EvaluateForRefInternalAsync(refId, BuildCheckRefJs(refId, checkedVal), ct).ConfigureAwait(false);
                using (var d = JsonDocument.Parse(resJson))
                {
                    if (d.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                        throw new InvalidOperationException(errEl.GetString());
                }
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已将 {refId} 设为 {(checkedVal ? "勾选" : "取消勾选")}", obs);
                LogActivity(cmd, refId, true, $"check={checkedVal}");
                return okRes;
            }

            if (cmd == "browser.press")
            {
                var refId = OptionalRef(args);
                var keys = GetStr(args, "keys");
                if (string.IsNullOrWhiteSpace(keys)) throw new ArgumentException("browser.press 需要 keys 参数");
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(refId))
                    await EvaluateForRefInternalAsync(refId, BuildFocusRefJs(refId), ct).ConfigureAwait(false);
                foreach (var chord in keys.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    await DispatchKeyChordAsync(chord.Trim(), ct).ConfigureAwait(false);
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
                await Task.Delay(200, ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已按键 {keys}", obs);
                LogActivity(cmd, string.IsNullOrEmpty(refId) ? keys : $"{refId} {keys}", true, "pressed");
                return okRes;
            }

            if (cmd == "browser.scroll")
            {
                var refId = OptionalRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var dir = GetStr(args, "direction").ToLowerInvariant();
                if (string.IsNullOrEmpty(dir)) dir = "down";
                var pixels = Math.Clamp(GetInt(args, "pixels", 600), 50, 8000);
                var edge = GetStr(args, "edge").ToLowerInvariant();
                if (!string.IsNullOrEmpty(refId))
                    await EvaluateForRefInternalAsync(refId, BuildScrollJs(refId, dir, pixels, edge), ct).ConfigureAwait(false);
                else
                    await EvaluateJsonAsync(BuildScrollJs("", dir, pixels, edge), ct).ConfigureAwait(false);
                await Task.Delay(200, ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已滚动 ({(string.IsNullOrEmpty(edge) ? $"{dir} {pixels}px" : edge)})", obs);
                LogActivity(cmd, ActiveTabUrl, true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.wait")
            {
                var delayMs = Math.Clamp(GetInt(args, "delay_ms", 0), 0, 15_000);
                var timeoutMs = Math.Clamp(GetInt(args, "timeout_ms", 5000), 200, 30_000);
                var waitText = GetStr(args, "text");
                var absentText = GetStr(args, "absent");
                var refId = OptionalRef(args);
                await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                var state = GetStr(args, "state").ToLowerInvariant();
                var expectedVal = GetStr(args, "value");

                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    // 延迟结束后复验真实 URL，防页面在等待期通过 JS / meta refresh 跳往内网或受限协议
                    await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                }
                if (!string.IsNullOrEmpty(waitText) || !string.IsNullOrEmpty(absentText) || !string.IsNullOrEmpty(refId))
                {
                    var deadline = Environment.TickCount64 + timeoutMs;
                    var matched = false;
                    while (Environment.TickCount64 < deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
                        if (await CheckWaitConditionMultiFrameInternalAsync(waitText, absentText, refId, state, expectedVal, ct).ConfigureAwait(false))
                        {
                            matched = true;
                            break;
                        }
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }
                    if (!matched) throw new TimeoutException($"等待条件超时 ({timeoutMs}ms)");
                }
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, "等待条件已满足", obs);
                LogActivity(cmd, ActiveTabUrl, true, "wait ok");
                return okRes;
            }

            throw new NotSupportedException("未实现的命令: " + cmd);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errRes = new BrowserActionResult(false, cmd, "执行失败：" + ex.Message, "{}", Error: ex.Message);
            LogActivity(cmd, ActiveTabUrl, false, ex.Message);
            return errRes;
        }
    }

    /// <summary>
    /// 落地页安全复验（P0 302 重定向与非公网协议防线）：
    /// 每次读取、观测、截图或交互前强验当前文档真实 location.href，
    /// 命中 127.0.0.1 / 内网 / 169.254 / file:// / chrome:// 时立刻导航回 about:blank 并阻断数据外泄。
    /// </summary>
    private Task EnsureCurrentPageUrlSafeAsync(CancellationToken ct)
        => EnsureCurrentPageUrlSafeInternalAsync(allowAboutBlank: false, ct);

    internal async Task<string> EnsureCurrentPageUrlSafeInternalAsync(bool allowAboutBlank, CancellationToken ct)
    {
        var rawHref = await EvaluateJsonAsync("location.href || ''", ct).ConfigureAwait(false);
        var href = (rawHref ?? "").Trim();
        if (allowAboutBlank && string.Equals(href, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            ActiveTabUrl = "about:blank";
            return "about:blank";
        }
        if (await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(href, ct).ConfigureAwait(false) == null)
        {
            try { await SendCdpAsync("Page.navigate", new { url = "about:blank" }, ct).ConfigureAwait(false); } catch { }
            ActiveTabUrl = "about:blank";
            ActiveTabTitle = "";
            throw new UnauthorizedAccessException("当前页面已跳转至受限协议或内网/本机地址，已阻止读取与操作");
        }
        ActiveTabUrl = href;
        return href;
    }

    internal Task<string> EvaluateJsonInternalAsync(string expression, CancellationToken ct)
        => EvaluateJsonAsync(expression, ct);

    internal Task DispatchKeyChordInternalAsync(string chord, CancellationToken ct)
        => DispatchKeyChordAsync(chord, ct);

    internal Task WaitForDocumentReadyInternalAsync(CancellationToken ct, int timeoutMs = 6000)
        => WaitForDocumentReadyAsync(ct, timeoutMs);

    internal async Task WaitForNavigationInternalAsync(string? previousUrl, string? targetUrl, CancellationToken ct, int timeoutMs = 12000)
    {
        var deadline = Environment.TickCount64 + Math.Max(1500, timeoutMs);
        var prev = (previousUrl ?? "").Trim();
        var wantLeaveBlank = string.IsNullOrEmpty(prev) || string.Equals(prev, "about:blank", StringComparison.OrdinalIgnoreCase);
        var expectUrlChange = !string.IsNullOrWhiteSpace(targetUrl)
            && !string.Equals(prev, targetUrl.Trim(), StringComparison.OrdinalIgnoreCase);
        var changeGraceDeadline = Environment.TickCount64 + 3500;
        var sawLoadingOrChanged = false;

        await Task.Delay(200, ct).ConfigureAwait(false);
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var raw = await EvaluateJsonAsync(
                    "JSON.stringify({href:String(location.href||''),state:String(document.readyState||'')})",
                    ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                var href = doc.RootElement.TryGetProperty("href", out var hEl) ? (hEl.GetString() ?? "").Trim() : "";
                var state = doc.RootElement.TryGetProperty("state", out var sEl) ? (sEl.GetString() ?? "") : "";
                var isBlank = string.IsNullOrEmpty(href) || string.Equals(href, "about:blank", StringComparison.OrdinalIgnoreCase);

                if (wantLeaveBlank && isBlank)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }

                if (!string.Equals(href, prev, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(state, "loading", StringComparison.OrdinalIgnoreCase))
                {
                    sawLoadingOrChanged = true;
                }

                var isReady = string.Equals(state, "complete", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(state, "interactive", StringComparison.OrdinalIgnoreCase);

                if (isReady)
                {
                    if (!expectUrlChange || sawLoadingOrChanged || Environment.TickCount64 >= changeGraceDeadline)
                        return;
                }
            }
            catch
            {
                // 页面切换销毁旧 JS 执行上下文期间 Runtime.evaluate 会短暂抛错，说明新文档正在提交
                sawLoadingOrChanged = true;
            }
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    internal Task<(double X, double Y)> LocateElementCenterInternalAsync(string refId, CancellationToken ct)
        => LocateElementCenterAsync(refId, ct);

    internal Task<string> ObservePageMultiFrameInternalAsync(CancellationToken ct)
        => ObservePageMultiFrameCoreAsync(ct);

    internal Task<string> EvaluateForRefInternalAsync(string refId, string expression, CancellationToken ct)
        => EvaluateForRefCoreAsync(refId, expression, ct);

    internal Task<CdpFillOutcome> FillElementInternalAsync(string refId, string text, bool append, CancellationToken ct)
        => FillElementCoreAsync(refId, text, append, ct);

    internal Task<CdpFillOutcome> FillAtPointInternalAsync(double x, double y, string text, bool append, CancellationToken ct)
        => FillAtPointCoreAsync(x, y, text, append, ct);

    internal Task<string> ReadPageMultiFrameInternalAsync(string readKind, CancellationToken ct)
        => ReadPageMultiFrameCoreAsync(readKind, ct);

    internal Task<bool> CheckWaitConditionMultiFrameInternalAsync(
        string waitText,
        string absentText,
        string refId,
        string state,
        string expectedVal,
        CancellationToken ct)
        => CheckWaitConditionMultiFrameCoreAsync(waitText, absentText, refId, state, expectedVal, ct);

    internal void LogExternalActivity(string command, string target, bool ok, string detail)
        => LogActivity(command, target, ok, detail);

    internal void UpdateActiveMetaFromEndpoint(string? url, string? title)
    {
        if (!string.IsNullOrWhiteSpace(url)) ActiveTabUrl = url.Trim();
        if (title != null) ActiveTabTitle = LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(title, 160);
    }

    /// <summary>抓取当前页面（含跨源 iframe 与开放 Shadow DOM）的脱敏文本 + @e1..@e120 交互元素表（密码字段一律替换为 [REDACTED_PASSWORD]），并补齐官方 session_id / tab_id。</summary>
    public async Task<string> ObservePageAsync(CancellationToken ct = default)
    {
        await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
        var json = await ObservePageMultiFrameCoreAsync(ct).ConfigureAwait(false);
        UpdateActiveMetaFromJson(json);
        return AttachSessionMetaToJson(json);
    }

    public async Task<string> ReadPageInfoAsync(CancellationToken ct = default)
    {
        await EnsureCurrentPageUrlSafeAsync(ct).ConfigureAwait(false);
        var json = await EvaluateJsonAsync(PageInfoScript, ct).ConfigureAwait(false);
        UpdateActiveMetaFromJson(json);
        return AttachSessionMetaToJson(json);
    }

    private string AttachSessionMetaToJson(string json)
    {
        var tabId = ActiveTabId;
        if (string.IsNullOrWhiteSpace(tabId) || string.IsNullOrWhiteSpace(json)) return json;
        try
        {
            if (JsonNode.Parse(json) is JsonObject obj)
            {
                obj["session_id"] = tabId;
                obj["tab_id"] = tabId;
                return obj.ToJsonString();
            }
        }
        catch { }
        return json;
    }

    private void UpdateActiveMetaFromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String)
                ActiveTabUrl = uEl.GetString() ?? ActiveTabUrl;
            if (root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                ActiveTabTitle = LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(tEl.GetString(), 160);
        }
        catch { }
    }

    private async Task WaitForDocumentReadyAsync(CancellationToken ct, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        await Task.Delay(250, ct).ConfigureAwait(false);
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var st = await EvaluateJsonAsync("JSON.stringify(document.readyState)", ct).ConfigureAwait(false);
                if (st.Contains("complete", StringComparison.OrdinalIgnoreCase)
                    || st.Contains("interactive", StringComparison.OrdinalIgnoreCase))
                    return;
            }
            catch { }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private async Task<List<FrameContextBinding>> DiscoverFrameContextsAsync(CancellationToken ct)
    {
        const int maxFrames = 24;
        var result = new List<FrameContextBinding>();
        try
        {
            var treeResp = await SendCdpAsync("Page.getFrameTree", null, ct).ConfigureAwait(false);
            if (!treeResp.TryGetProperty("frameTree", out var rootNode) || rootNode.ValueKind != JsonValueKind.Object)
            {
                result.Add(new FrameContextBinding("", null, 0, 0));
                SaveObservedFrames(result);
                return result;
            }

            var mainId = "";
            if (rootNode.TryGetProperty("frame", out var mainFrame) && mainFrame.TryGetProperty("id", out var mainIdEl))
                mainId = mainIdEl.GetString() ?? "";
            result.Add(new FrameContextBinding(mainId, null, 0, 0));

            var childFrames = new List<(string FrameId, string Url)>();
            CollectChildFrames(rootNode, childFrames, maxFrames - 1);

            foreach (var (frameId, frameUrl) in childFrames)
            {
                if (result.Count >= maxFrames) break;
                if (!await IsChildFrameUrlAllowedAsync(frameUrl, ct).ConfigureAwait(false))
                    continue;

                try
                {
                    var ownerResp = await SendCdpAsync("DOM.getFrameOwner", new { frameId }, ct).ConfigureAwait(false);
                    if (!ownerResp.TryGetProperty("backendNodeId", out var bnEl) || !bnEl.TryGetInt32(out var backendNodeId) || backendNodeId <= 0)
                        continue;

                    var boxResp = await SendCdpAsync("DOM.getBoxModel", new { backendNodeId }, ct).ConfigureAwait(false);
                    if (!boxResp.TryGetProperty("model", out var modelEl)
                        || !modelEl.TryGetProperty("content", out var contentEl)
                        || contentEl.ValueKind != JsonValueKind.Array
                        || contentEl.GetArrayLength() < 6)
                    {
                        continue;
                    }

                    // Chromium DOM.getBoxModel 的 content 顶点坐标已是顶层视口 CSS 坐标，无需叠加父帧偏移
                    var ox = contentEl[0].GetDouble();
                    var oy = contentEl[1].GetDouble();
                    var w = Math.Abs(contentEl[2].GetDouble() - ox);
                    var h = Math.Abs(contentEl[5].GetDouble() - oy);
                    if (w < 12 || h < 12) continue;

                    var worldResp = await SendCdpAsync("Page.createIsolatedWorld", new
                    {
                        frameId,
                        worldName = "__muse_cdp",
                        grantUniveralAccess = true,
                    }, ct).ConfigureAwait(false);
                    if (!worldResp.TryGetProperty("executionContextId", out var ctxEl) || !ctxEl.TryGetInt32(out var execCtxId) || execCtxId <= 0)
                        continue;

                    result.Add(new FrameContextBinding(frameId, execCtxId, ox, oy));
                }
                catch
                {
                    // 隐藏/已卸载/受限子帧安全跳过
                }
            }
        }
        catch
        {
            if (result.Count == 0)
                result.Add(new FrameContextBinding("", null, 0, 0));
        }

        SaveObservedFrames(result);
        return result;
    }

    private void SaveObservedFrames(List<FrameContextBinding> frames)
    {
        lock (stateLock)
        {
            lastObservedFrames.Clear();
            lastObservedFrames.AddRange(frames);
        }
    }

    private static void CollectChildFrames(JsonElement node, List<(string FrameId, string Url)> list, int cap)
    {
        if (list.Count >= cap) return;
        if (!node.TryGetProperty("childFrames", out var children) || children.ValueKind != JsonValueKind.Array)
            return;
        foreach (var child in children.EnumerateArray())
        {
            if (list.Count >= cap) break;
            if (child.TryGetProperty("frame", out var fEl) && fEl.ValueKind == JsonValueKind.Object)
            {
                var id = fEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "";
                var url = fEl.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : "";
                if (!string.IsNullOrEmpty(id))
                    list.Add((id, url));
            }
            CollectChildFrames(child, list, cap);
        }
    }

    private static async Task<bool> IsChildFrameUrlAllowedAsync(string? rawUrl, CancellationToken ct)
    {
        var u = (rawUrl ?? "").Trim();
        if (string.IsNullOrEmpty(u)
            || string.Equals(u, "about:blank", StringComparison.OrdinalIgnoreCase)
            || string.Equals(u, "about:srcdoc", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (u.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("edge://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || u.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return await LocalBrowserAgentProtocol.ValidateNavigationUrlSafeAsync(u, ct).ConfigureAwait(false) != null;
    }

    private async Task<string> ObservePageMultiFrameCoreAsync(CancellationToken ct)
    {
        var frames = await DiscoverFrameContextsAsync(ct).ConfigureAwait(false);
        const int maxTotalElements = 120;
        const int maxTotalText = 8500;

        var mergedElements = new JsonArray();
        var textSb = new StringBuilder(4096);
        var newRefMap = new Dictionary<string, FrameContextBinding>(StringComparer.Ordinal);
        var nextIdx = 1;

        var topUrl = ActiveTabUrl;
        var topTitle = ActiveTabTitle;
        JsonNode? topViewport = null;
        JsonNode? topScroll = null;
        var observedFramesCount = 0;

        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            var elQuota = Math.Max(0, maxTotalElements - mergedElements.Count);
            var textQuota = Math.Max(0, maxTotalText - textSb.Length);
            if (i > 0 && elQuota == 0 && textQuota < 120)
                break;

            string raw;
            try
            {
                var script = BuildObserveFrameJs(nextIdx, elQuota, frame.OffsetX, frame.OffsetY, Math.Min(6500, Math.Max(200, textQuota)));
                raw = await EvaluateJsonInContextAsync(script, frame.ContextId, ct).ConfigureAwait(false);
            }
            catch
            {
                if (i == 0)
                {
                    raw = await EvaluateJsonAsync(ObserveDomScript, ct).ConfigureAwait(false);
                }
                else
                {
                    continue;
                }
            }

            if (JsonNode.Parse(raw) is not JsonObject fObj) continue;
            observedFramesCount++;

            if (i == 0)
            {
                topUrl = fObj["url"]?.GetValue<string>() ?? topUrl;
                topTitle = fObj["title"]?.GetValue<string>() ?? topTitle;
                topViewport = fObj["viewport"]?.DeepClone();
                topScroll = fObj["scroll"]?.DeepClone();
            }

            if (fObj["elements"] is JsonArray els)
            {
                foreach (var node in els)
                {
                    if (node is not JsonObject elObj) continue;
                    var refStr = elObj["ref"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrEmpty(refStr)) continue;
                    if (i > 0) elObj["frame"] = i;
                    mergedElements.Add(elObj.DeepClone());
                    newRefMap[refStr] = frame;
                    nextIdx++;
                }
            }

            var fText = (fObj["text"]?.GetValue<string>() ?? "").Trim();
            if (!string.IsNullOrEmpty(fText) && textSb.Length < maxTotalText)
            {
                if (textSb.Length > 0)
                    textSb.AppendLine(i > 0 ? $"\n--- [Embedded Frame #{i}] ---" : "");
                var rem = maxTotalText - textSb.Length;
                textSb.Append(fText.Length <= rem ? fText : fText[..rem]);
            }
        }

        lock (stateLock)
        {
            refFrameMap.Clear();
            foreach (var kv in newRefMap)
                refFrameMap[kv.Key] = kv.Value;
        }

        var merged = new JsonObject
        {
            ["url"] = topUrl ?? "",
            ["title"] = topTitle ?? "",
            ["untrusted_web_content"] = true,
            ["viewport"] = topViewport ?? new JsonObject { ["width"] = 1280, ["height"] = 800 },
            ["scroll"] = topScroll ?? new JsonObject { ["x"] = 0, ["y"] = 0 },
            ["text"] = textSb.ToString(),
            ["elements"] = mergedElements,
            ["frame_count"] = observedFramesCount,
        };
        return merged.ToJsonString();
    }

    private FrameContextBinding? TryGetFrameForRef(string refId)
    {
        lock (stateLock)
        {
            return refFrameMap.TryGetValue(refId, out var b) ? b : null;
        }
    }

    private List<FrameContextBinding> GetObservedFramesSnapshot()
    {
        lock (stateLock)
        {
            return lastObservedFrames.Count > 0
                ? new List<FrameContextBinding>(lastObservedFrames)
                : new List<FrameContextBinding> { new("", null, 0, 0) };
        }
    }

    private async Task<(string Json, FrameContextBinding Frame)> EvaluateForRefWithFrameAsync(string refId, string expression, CancellationToken ct)
    {
        var primary = TryGetFrameForRef(refId);
        if (primary != null)
        {
            try
            {
                var r = await EvaluateJsonInContextAsync(expression, primary.ContextId, ct).ConfigureAwait(false);
                if (!IsElementNotFoundJson(r))
                    return (r, primary);
            }
            catch { }
        }

        var frames = GetObservedFramesSnapshot();
        string? lastResult = null;
        FrameContextBinding lastFrame = primary ?? new FrameContextBinding("", null, 0, 0);
        foreach (var f in frames)
        {
            if (primary != null && f.ContextId == primary.ContextId && string.Equals(f.FrameId, primary.FrameId, StringComparison.Ordinal))
                continue;
            try
            {
                var r = await EvaluateJsonInContextAsync(expression, f.ContextId, ct).ConfigureAwait(false);
                lastResult = r;
                lastFrame = f;
                if (!IsElementNotFoundJson(r))
                    return (r, f);
            }
            catch { }
        }

        if (lastResult != null)
            return (lastResult, lastFrame);
        var topRes = await EvaluateJsonAsync(expression, ct).ConfigureAwait(false);
        return (topRes, new FrameContextBinding("", null, 0, 0));
    }

    private async Task<string> EvaluateForRefCoreAsync(string refId, string expression, CancellationToken ct)
    {
        var (json, _) = await EvaluateForRefWithFrameAsync(refId, expression, ct).ConfigureAwait(false);
        return json;
    }

    private static bool IsElementNotFoundJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return raw.Contains("Element not found", StringComparison.OrdinalIgnoreCase)
               || raw.Contains("Select element not found", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(double X, double Y)> LocateElementCenterAsync(string refId, CancellationToken ct)
    {
        var (rectJson, frame) = await EvaluateForRefWithFrameAsync(refId, BuildLocateRefJs(refId), ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(rectJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException(errEl.GetString());
        var x = root.GetProperty("x").GetDouble() + frame.OffsetX;
        var y = root.GetProperty("y").GetDouble() + frame.OffsetY;
        return (x, y);
    }

    private async Task<CdpFillOutcome> FillElementCoreAsync(string refId, string text, bool append, CancellationToken ct)
    {
        var (inspectJson, frame) = await EvaluateForRefWithFrameAsync(refId, BuildInspectEditableRefJs(refId), ct).ConfigureAwait(false);
        using var inspDoc = JsonDocument.Parse(inspectJson);
        var inspRoot = inspDoc.RootElement;
        if (inspRoot.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
        {
            var errMsg = errEl.GetString() ?? "Element error";
            var isNotFound = inspRoot.TryGetProperty("notFound", out var nf) && nf.ValueKind == JsonValueKind.True;
            var isNotEditable = inspRoot.TryGetProperty("notEditable", out var ne) && ne.ValueKind == JsonValueKind.True;
            return new CdpFillOutcome(false, false, "mismatch", "", Error: errMsg, StaleRef: isNotFound, NotActionable: isNotEditable);
        }

        var vx = inspRoot.GetProperty("x").GetDouble() + frame.OffsetX;
        var vy = inspRoot.GetProperty("y").GetDouble() + frame.OffsetY;
        var isSensitive = inspRoot.TryGetProperty("sensitive", out var sEl) && sEl.ValueKind == JsonValueKind.True;
        var initialVal = isSensitive ? "" : (inspRoot.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.String ? (vEl.GetString() ?? "") : "");
        var initialLen = inspRoot.TryGetProperty("valueLength", out var vlEl) && vlEl.TryGetInt32(out var vl) ? vl : initialVal.Length;
        var expectedText = append ? (isSensitive ? "" : initialVal + text) : text;

        if (!pausedByUser)
            await TrySetFocusEmulationAsync(true).ConfigureAwait(false);

        // 1. 真实可信 CDP 鼠标点击 + DOM focus（确保跨源 iframe / React 19 / Shifter 代理真正激活焦点）
        await DispatchTrustedClickAsync(vx, vy, ct).ConfigureAwait(false);
        try { await EvaluateJsonInContextAsync(BuildFocusRefJs(refId), frame.ContextId, ct).ConfigureAwait(false); } catch { }
        await Task.Delay(40, ct).ConfigureAwait(false);

        // 2. 替换模式下先用可信 CDP Ctrl+A + Backspace 清空原内容
        if (!append && initialLen > 0)
        {
            await DispatchSelectAllAndDeleteAsync(ct).ConfigureAwait(false);
            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        // 3. 通过真实可信 CDP Input.insertText 写入（绕过 monkey-patched prototype setter，完整触发 React/代理事件链）
        var cdpInsertOk = false;
        if (!string.IsNullOrEmpty(text))
        {
            try
            {
                await SendCdpAsync("Input.insertText", new { text }, ct).ConfigureAwait(false);
                cdpInsertOk = true;
            }
            catch { }
        }
        else
        {
            cdpInsertOk = true;
        }
        await Task.Delay(60, ct).ConfigureAwait(false);

        // 4. 诚实回读当前值（敏感密码仅在页内比对，绝不回传明文）
        var (verification, observed) = await VerifyEditableRefValueAsync(refId, frame.ContextId, text, expectedText, append, isSensitive, initialLen, ct).ConfigureAwait(false);

        // 5. 若 CDP insertText 未能命中预期（如无头 mock 或特殊受控组件），执行原生 setter + React _valueTracker 兜底并复验
        if (!cdpInsertOk || string.Equals(verification, "mismatch", StringComparison.Ordinal))
        {
            try
            {
                await EvaluateJsonInContextAsync(BuildFillRefJs(refId, text, append), frame.ContextId, ct).ConfigureAwait(false);
                await Task.Delay(40, ct).ConfigureAwait(false);
                (verification, observed) = await VerifyEditableRefValueAsync(refId, frame.ContextId, text, expectedText, append, isSensitive, initialLen, ct).ConfigureAwait(false);
            }
            catch { }
        }

        return new CdpFillOutcome(
            Ok: true,
            Sensitive: isSensitive,
            Verification: verification,
            ObservedValue: isSensitive ? "[REDACTED_PASSWORD]" : observed);
    }

    private async Task<CdpFillOutcome> FillAtPointCoreAsync(double x, double y, string text, bool append, CancellationToken ct)
    {
        if (!pausedByUser)
            await TrySetFocusEmulationAsync(true).ConfigureAwait(false);

        // 1. 先派发真实可信 CDP 点击坐标：Chromium 命中测试自动穿透跨源 iframe（如 Shifter 内嵌 muse.ai）与 Shadow DOM！
        await DispatchTrustedClickAsync(x, y, ct).ConfigureAwait(false);
        await Task.Delay(50, ct).ConfigureAwait(false);

        // 2. 扫描全帧查找实际获得焦点的可编辑元素（支持 top frame / 跨源子帧 / 开放 Shadow DOM）
        var frames = await DiscoverFrameContextsAsync(ct).ConfigureAwait(false);
        FrameContextBinding? activeFrame = null;
        var isSensitive = false;
        var initialVal = "";
        var initialLen = 0;

        for (var i = frames.Count - 1; i >= 0; i--)
        {
            var f = frames[i];
            try
            {
                var insp = await EvaluateJsonInContextAsync(BuildInspectActiveEditableJs(), f.ContextId, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(insp);
                var r = doc.RootElement;
                if (r.TryGetProperty("editable", out var ed) && ed.ValueKind == JsonValueKind.True)
                {
                    activeFrame = f;
                    isSensitive = r.TryGetProperty("sensitive", out var sEl) && sEl.ValueKind == JsonValueKind.True;
                    initialVal = isSensitive ? "" : (r.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.String ? (vEl.GetString() ?? "") : "");
                    initialLen = r.TryGetProperty("valueLength", out var vlEl) && vlEl.TryGetInt32(out var vl) ? vl : initialVal.Length;
                    break;
                }
            }
            catch { }
        }

        // 3. 替换模式：可信 CDP Ctrl+A + Backspace
        if (!append)
        {
            await DispatchSelectAllAndDeleteAsync(ct).ConfigureAwait(false);
            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        // 4. 可信 CDP Input.insertText
        var cdpInsertOk = false;
        if (!string.IsNullOrEmpty(text))
        {
            try
            {
                await SendCdpAsync("Input.insertText", new { text }, ct).ConfigureAwait(false);
                cdpInsertOk = true;
            }
            catch { }
        }
        else
        {
            cdpInsertOk = true;
        }
        await Task.Delay(60, ct).ConfigureAwait(false);

        if (activeFrame != null)
        {
            var expectedText = append ? (isSensitive ? "" : initialVal + text) : text;
            var (verification, observed) = await VerifyActiveEditableValueAsync(activeFrame.ContextId, text, expectedText, append, isSensitive, initialLen, ct).ConfigureAwait(false);

            if (!cdpInsertOk || string.Equals(verification, "mismatch", StringComparison.Ordinal))
            {
                try
                {
                    await EvaluateJsonInContextAsync(BuildFillActiveEditableJs(text, append), activeFrame.ContextId, ct).ConfigureAwait(false);
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    (verification, observed) = await VerifyActiveEditableValueAsync(activeFrame.ContextId, text, expectedText, append, isSensitive, initialLen, ct).ConfigureAwait(false);
                }
                catch { }
            }

            return new CdpFillOutcome(
                Ok: true,
                Sensitive: isSensitive,
                Verification: verification,
                ObservedValue: isSensitive ? "[REDACTED_PASSWORD]" : observed);
        }

        // 若目标位于封闭 Shadow DOM 或暂无法获取孤立世界的子进程帧：若可信 CDP Input.insertText 成功执行，也绝不误报 "not editable"
        if (cdpInsertOk)
        {
            return new CdpFillOutcome(
                Ok: true,
                Sensitive: false,
                Verification: "transformed",
                ObservedValue: text);
        }

        // 最后回退旧顶帧 JS fillAt（兼容不支持 Input.insertText 的单测 mock）
        var fallbackJson = await EvaluateJsonAsync(BuildFillAtJs(x, y, text, append), ct).ConfigureAwait(false);
        using var fbDoc = JsonDocument.Parse(fallbackJson);
        if (fbDoc.RootElement.TryGetProperty("error", out var fbErr) && fbErr.ValueKind == JsonValueKind.String)
            return new CdpFillOutcome(false, false, "mismatch", "", Error: fbErr.GetString(), NotActionable: true);
        var fbSens = fbDoc.RootElement.TryGetProperty("sensitive", out var fbs) && fbs.ValueKind == JsonValueKind.True;
        return new CdpFillOutcome(true, fbSens, "exact", fbSens ? "[REDACTED_PASSWORD]" : text);
    }

    private async Task DispatchTrustedClickAsync(double x, double y, CancellationToken ct)
    {
        await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct).ConfigureAwait(false);
        await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
        await SendCdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
    }

    private async Task DispatchSelectAllAndDeleteAsync(CancellationToken ct)
    {
        await DispatchKeyChordAsync("Control+a", ct).ConfigureAwait(false);
        await DispatchKeyChordAsync("Backspace", ct).ConfigureAwait(false);
    }

    private async Task<(string Verification, string Observed)> VerifyEditableRefValueAsync(
        string refId,
        int? contextId,
        string insertedText,
        string expectedText,
        bool append,
        bool isSensitive,
        int initialLen,
        CancellationToken ct)
    {
        try
        {
            var checkExpected = isSensitive && append ? "" : expectedText;
            var raw = await EvaluateJsonInContextAsync(BuildVerifyEditableRefJs(refId, checkExpected), contextId, ct).ConfigureAwait(false);
            return InterpretVerifyJson(raw, insertedText, expectedText, append, isSensitive, initialLen);
        }
        catch
        {
            return ("mismatch", "");
        }
    }

    private async Task<(string Verification, string Observed)> VerifyActiveEditableValueAsync(
        int? contextId,
        string insertedText,
        string expectedText,
        bool append,
        bool isSensitive,
        int initialLen,
        CancellationToken ct)
    {
        try
        {
            var checkExpected = isSensitive && append ? "" : expectedText;
            var raw = await EvaluateJsonInContextAsync(BuildVerifyActiveEditableJs(checkExpected), contextId, ct).ConfigureAwait(false);
            return InterpretVerifyJson(raw, insertedText, expectedText, append, isSensitive, initialLen);
        }
        catch
        {
            return ("mismatch", "");
        }
    }

    private static (string Verification, string Observed) InterpretVerifyJson(
        string raw,
        string insertedText,
        string expectedText,
        bool append,
        bool isSensitive,
        int initialLen)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out _))
            return ("mismatch", "");

        var sens = isSensitive || (root.TryGetProperty("sensitive", out var sEl) && sEl.ValueKind == JsonValueKind.True);
        var curLen = root.TryGetProperty("valueLength", out var vlEl) && vlEl.TryGetInt32(out var vl) ? vl : 0;
        if (sens)
        {
            if (append)
            {
                var wantLen = initialLen + insertedText.Length;
                return (curLen == wantLen ? "exact" : curLen > initialLen ? "transformed" : "mismatch", "[REDACTED_PASSWORD]");
            }
            var exact = root.TryGetProperty("exact", out var exEl) && exEl.ValueKind == JsonValueKind.True;
            if (exact) return ("exact", "[REDACTED_PASSWORD]");
            if (string.IsNullOrEmpty(insertedText) && curLen == 0) return ("exact", "[REDACTED_PASSWORD]");
            return (curLen > 0 ? "transformed" : "mismatch", "[REDACTED_PASSWORD]");
        }

        var actual = root.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.String ? (vEl.GetString() ?? "") : "";
        if (string.Equals(actual, expectedText, StringComparison.Ordinal))
            return ("exact", actual);
        if (string.IsNullOrEmpty(insertedText) && string.IsNullOrEmpty(actual))
            return ("exact", "");
        if (!string.IsNullOrEmpty(actual)
            && (string.Equals(actual.Trim(), expectedText.Trim(), StringComparison.Ordinal)
                || (!string.IsNullOrEmpty(insertedText) && actual.Contains(insertedText, StringComparison.Ordinal))))
        {
            return ("transformed", actual);
        }
        return ("mismatch", actual);
    }

    private async Task<string> ReadPageMultiFrameCoreAsync(string readKind, CancellationToken ct)
    {
        var frames = await DiscoverFrameContextsAsync(ct).ConfigureAwait(false);
        var script = BuildReadPageJs(readKind);
        var sb = new StringBuilder(4096);
        var cap = string.Equals(readKind, "html", StringComparison.OrdinalIgnoreCase) ? 32000 : 24000;

        for (var i = 0; i < frames.Count && sb.Length < cap; i++)
        {
            try
            {
                var raw = await EvaluateJsonInContextAsync(script, frames[i].ContextId, ct).ConfigureAwait(false);
                if (JsonNode.Parse(raw) is JsonObject o)
                {
                    var piece = (o["text"]?.GetValue<string>() ?? "").Trim();
                    if (!string.IsNullOrEmpty(piece))
                    {
                        if (sb.Length > 0)
                            sb.AppendLine(i > 0 ? $"\n--- [Embedded Frame #{i}] ---" : "");
                        var rem = cap - sb.Length;
                        sb.Append(piece.Length <= rem ? piece : piece[..rem]);
                    }
                }
            }
            catch { }
        }
        return sb.ToString();
    }

    private async Task<bool> CheckWaitConditionMultiFrameCoreAsync(
        string waitText,
        string absentText,
        string refId,
        string state,
        string expectedVal,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(refId))
        {
            var res = await EvaluateForRefCoreAsync(refId, BuildWaitCheckJs("", "", refId, state, expectedVal), ct).ConfigureAwait(false);
            if (!string.Equals(res, "true", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrEmpty(waitText) || !string.IsNullOrEmpty(absentText))
        {
            var frames = GetObservedFramesSnapshot();
            var foundWait = string.IsNullOrEmpty(waitText);
            foreach (var f in frames)
            {
                try
                {
                    if (!foundWait)
                    {
                        var r = await EvaluateJsonInContextAsync(BuildWaitCheckJs(waitText, "", "", "", ""), f.ContextId, ct).ConfigureAwait(false);
                        if (string.Equals(r, "true", StringComparison.OrdinalIgnoreCase))
                            foundWait = true;
                    }
                    if (!string.IsNullOrEmpty(absentText))
                    {
                        var rAbs = await EvaluateJsonInContextAsync(BuildWaitCheckJs("", absentText, "", "", ""), f.ContextId, ct).ConfigureAwait(false);
                        if (!string.Equals(rAbs, "true", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }
                catch { }
            }
            if (!foundWait) return false;
        }

        return true;
    }

    private async Task DispatchKeyChordAsync(string chord, CancellationToken ct)
    {
        var (modifiers, mainKey) = ParseKeyChord(chord);

        // Ctrl+A：在 Windows/Linux/macOS Chromium 中附带 commands:["selectAll"] 才能 100% 可靠全选（含跨源 iframe）
        if (modifiers == 2 && string.Equals(mainKey, "a", StringComparison.OrdinalIgnoreCase))
        {
            await SendCdpAsync("Input.dispatchKeyEvent", new
            {
                type = "rawKeyDown",
                modifiers = 2,
                key = "a",
                code = "KeyA",
                windowsVirtualKeyCode = 65,
                nativeVirtualKeyCode = 65,
                commands = new[] { "selectAll" },
            }, ct).ConfigureAwait(false);
            await SendCdpAsync("Input.dispatchKeyEvent", new
            {
                type = "keyUp",
                modifiers = 2,
                key = "a",
                code = "KeyA",
                windowsVirtualKeyCode = 65,
                nativeVirtualKeyCode = 65,
            }, ct).ConfigureAwait(false);
            return;
        }

        // 无 Ctrl/Alt/Meta 修饰的单字符可打印按键（含 @ / . / + / _ / 中文 / 字母数字）：用 rawKeyDown + Input.insertText + keyUp，避免符号 VK 错位导致输不进邮箱
        if ((modifiers & 7) == 0 && mainKey.Length == 1 && !char.IsControl(mainKey[0]) && mainKey[0] != ' ')
        {
            var ch = mainKey[0];
            var (key, code, vk, _) = MapPrintableAsciiKey(ch);
            if (vk > 0)
            {
                await SendCdpAsync("Input.dispatchKeyEvent", new
                {
                    type = "rawKeyDown",
                    modifiers,
                    key,
                    code,
                    windowsVirtualKeyCode = vk,
                    nativeVirtualKeyCode = vk,
                }, ct).ConfigureAwait(false);
            }
            await SendCdpAsync("Input.insertText", new { text = mainKey }, ct).ConfigureAwait(false);
            if (vk > 0)
            {
                await SendCdpAsync("Input.dispatchKeyEvent", new
                {
                    type = "keyUp",
                    modifiers,
                    key,
                    code,
                    windowsVirtualKeyCode = vk,
                    nativeVirtualKeyCode = vk,
                }, ct).ConfigureAwait(false);
            }
            return;
        }

        var (mKey, mCode, mVk, mText) = MapKey(mainKey);
        var hasCmdMod = (modifiers & 7) != 0;
        var effectiveText = hasCmdMod ? "" : mText;
        await SendCdpAsync("Input.dispatchKeyEvent", new
        {
            type = string.IsNullOrEmpty(effectiveText) ? "rawKeyDown" : "keyDown",
            modifiers,
            key = mKey,
            code = mCode,
            windowsVirtualKeyCode = mVk,
            nativeVirtualKeyCode = mVk,
            text = effectiveText,
            unmodifiedText = effectiveText,
        }, ct).ConfigureAwait(false);
        await SendCdpAsync("Input.dispatchKeyEvent", new
        {
            type = "keyUp",
            modifiers,
            key = mKey,
            code = mCode,
            windowsVirtualKeyCode = mVk,
            nativeVirtualKeyCode = mVk,
        }, ct).ConfigureAwait(false);
    }

    internal static (int Modifiers, string MainKey) ParseKeyChord(string chord)
    {
        if (string.IsNullOrEmpty(chord)) return (0, "");
        var modifiers = 0;
        var rest = chord;
        while (rest.Length > 1)
        {
            var plusIdx = rest.IndexOf('+');
            if (plusIdx <= 0 || plusIdx == rest.Length - 1 && rest.Length == 1)
                break;
            var prefix = rest[..plusIdx].Trim().ToLowerInvariant();
            var bit = prefix switch
            {
                "alt" => 1,
                "control" or "ctrl" => 2,
                "meta" or "cmd" or "command" => 4,
                "shift" => 8,
                _ => 0,
            };
            if (bit == 0) break;
            modifiers |= bit;
            rest = rest[(plusIdx + 1)..];
            if (rest.Length == 1) break;
        }
        return (modifiers, rest);
    }

    private static (string Key, string Code, int Vk, string Text) MapPrintableAsciiKey(char ch)
    {
        var s = ch.ToString();
        if (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
        {
            var up = char.ToUpperInvariant(ch);
            return (s, "Key" + up, up, s);
        }
        if (ch is >= '0' and <= '9')
            return (s, "Digit" + ch, ch, s);

        return ch switch
        {
            '@' => ("@", "Digit2", 50, "@"),
            '!' => ("!", "Digit1", 49, "!"),
            '#' => ("#", "Digit3", 51, "#"),
            '$' => ("$", "Digit4", 52, "$"),
            '%' => ("%", "Digit5", 53, "%"),
            '^' => ("^", "Digit6", 54, "^"),
            '&' => ("&", "Digit7", 55, "&"),
            '*' => ("*", "Digit8", 56, "*"),
            '(' => ("(", "Digit9", 57, "("),
            ')' => (")", "Digit0", 48, ")"),
            '-' or '_' => (s, "Minus", 189, s),
            '=' or '+' => (s, "Equal", 187, s),
            '.' or '>' => (s, "Period", 190, s),
            ',' or '<' => (s, "Comma", 188, s),
            '/' or '?' => (s, "Slash", 191, s),
            ';' or ':' => (s, "Semicolon", 186, s),
            '\'' or '"' => (s, "Quote", 222, s),
            '[' or '{' => (s, "BracketLeft", 219, s),
            ']' or '}' => (s, "BracketRight", 221, s),
            '\\' or '|' => (s, "Backslash", 220, s),
            '`' or '~' => (s, "Backquote", 192, s),
            _ => (s, "", 0, s),
        };
    }

    private static (string Key, string Code, int Vk, string Text) MapKey(string raw)
    {
        return raw.Trim() switch
        {
            "Enter" or "Return" => ("Enter", "Enter", 13, "\r"),
            "Tab" => ("Tab", "Tab", 9, ""),
            "Escape" or "Esc" => ("Escape", "Escape", 27, ""),
            "Backspace" => ("Backspace", "Backspace", 8, ""),
            "Delete" => ("Delete", "Delete", 46, ""),
            "Space" or " " => (" ", "Space", 32, " "),
            "ArrowUp" => ("ArrowUp", "ArrowUp", 38, ""),
            "ArrowDown" => ("ArrowDown", "ArrowDown", 40, ""),
            "ArrowLeft" => ("ArrowLeft", "ArrowLeft", 37, ""),
            "ArrowRight" => ("ArrowRight", "ArrowRight", 39, ""),
            "Home" => ("Home", "Home", 36, ""),
            "End" => ("End", "End", 35, ""),
            "PageUp" => ("PageUp", "PageUp", 33, ""),
            "PageDown" => ("PageDown", "PageDown", 34, ""),
            var s when s.Length == 1 => MapPrintableAsciiKey(s[0]),
            var s => (s, s, 0, ""),
        };
    }

    private Task<string> EvaluateJsonAsync(string expression, CancellationToken ct)
        => EvaluateJsonInContextAsync(expression, null, ct);

    private async Task<string> EvaluateJsonInContextAsync(string expression, int? contextId, CancellationToken ct)
    {
        object evalParams = contextId.HasValue
            ? new { expression, contextId = contextId.Value, returnByValue = true, awaitPromise = true }
            : new { expression, returnByValue = true, awaitPromise = true };
        var result = await SendCdpAsync("Runtime.evaluate", evalParams, ct).ConfigureAwait(false);

        if (result.TryGetProperty("exceptionDetails", out var exEl))
        {
            var msg = exEl.TryGetProperty("text", out var tEl) ? (tEl.GetString() ?? "JS exception") : "JS exception";
            throw new InvalidOperationException(msg);
        }
        if (result.TryGetProperty("result", out var resEl) && resEl.TryGetProperty("value", out var valEl))
        {
            return valEl.ValueKind == JsonValueKind.String ? (valEl.GetString() ?? "") : valEl.GetRawText();
        }
        return "{}";
    }

    public async Task<JsonElement> SendCdpAsync(string method, object? parameters, CancellationToken ct = default)
    {
        ClientWebSocket? socket;
        lock (stateLock) socket = ws;
        if (socket == null || socket.State != WebSocketState.Open)
            throw new InvalidOperationException("CDP WebSocket 未连接");

        var id = Interlocked.Increment(ref nextCommandId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingCdp[id] = tcs;

        var payloadObj = new JsonObject
        {
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters != null)
            payloadObj["params"] = JsonSerializer.SerializeToNode(parameters);
        var bytes = Encoding.UTF8.GetBytes(payloadObj.ToJsonString());

        try
        {
            await sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
            finally
            {
                sendGate.Release();
            }

            // 明确区分 15s 内部 CDP 超时（抛 TimeoutException 以便记审计日志并回传错误给 Muse）与外部用户取消
            using var internalTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var regTimeout = internalTimeoutCts.Token.Register(() =>
                tcs.TrySetException(new TimeoutException($"CDP 命令 {method} 响应超时 (15s)")));
            using var regCaller = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            pendingCdp.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                var oversized = false;
                WebSocketReceiveResult res;
                do
                {
                    res = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        if (IsCurrentSocket(socket))
                            FailAllPending(new IOException("本地浏览器关闭了 CDP 连接"));
                        return;
                    }
                    if (res.Count > 0 && !oversized)
                    {
                        if (ms.Length + res.Count > MaxCdpMessageBytes)
                        {
                            oversized = true;
                            ms.SetLength(0);
                        }
                        else
                        {
                            ms.Write(buffer, 0, res.Count);
                        }
                    }
                } while (!res.EndOfMessage);

                if (oversized || res.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(ms.ToArray());
                    var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number
                        && pendingCdp.TryRemove(idEl.GetInt32(), out var tcs))
                    {
                        if (root.TryGetProperty("error", out var errEl))
                        {
                            var emsg = errEl.TryGetProperty("message", out var mEl) ? (mEl.GetString() ?? "CDP error") : "CDP error";
                            tcs.TrySetException(new InvalidOperationException(emsg));
                        }
                        else if (root.TryGetProperty("result", out var resEl))
                        {
                            tcs.TrySetResult(resEl.Clone());
                        }
                        else
                        {
                            using var empty = JsonDocument.Parse("{}");
                            tcs.TrySetResult(empty.RootElement.Clone());
                        }
                    }
                }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentSocket(socket))
                FailAllPending(ex);
        }
        finally
        {
            try { cts.Dispose(); } catch { }
        }
    }

    private bool IsCurrentSocket(ClientWebSocket socket)
    {
        lock (stateLock) return ReferenceEquals(ws, socket);
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var kv in pendingCdp.ToArray())
        {
            if (pendingCdp.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(ex);
        }
    }

    private void LogActivity(string command, string target, bool ok, string detail)
    {
        var entry = new BrowserActivityLogEntry(
            DateTimeOffset.UtcNow,
            command,
            ActiveTabTitle,
            ActiveTabUrl,
            target,
            ok,
            detail);
        lock (stateLock)
        {
            if (activityLog.Count >= MaxActivityLogEntries) activityLog.RemoveAt(0);
            activityLog.Add(entry);
        }
        ActivityLogged?.Invoke(entry);
    }

    private static string RequireRef(JsonElement args)
    {
        var r = GetStr(args, "ref").Trim();
        if (string.IsNullOrEmpty(r)) throw new ArgumentException("缺少元素引用参数 ref（如 @e1）");
        return ValidateRefFormat(r);
    }

    private static string OptionalRef(JsonElement args)
    {
        var r = GetStr(args, "ref").Trim();
        return string.IsNullOrEmpty(r) ? "" : ValidateRefFormat(r);
    }

    internal static string ValidateRefFormat(string r)
    {
        r = (r ?? "").Trim();
        if (!r.StartsWith('@')) r = "@" + r;
        if (r.Length < 3 || r.Length > 8 || r[1] != 'e' || !r[2..].All(char.IsAsciiDigit))
            throw new ArgumentException("无效的元素引用格式（应为 @e1..@e999）：" + r);
        return r;
    }

    private static string GetStr(JsonElement obj, string name)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "") : "";

    private static int GetInt(JsonElement obj, string name, int def)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v)
            ? v : def;

    private static bool GetBool(JsonElement obj, string name, bool def)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el)
            && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            ? el.GetBoolean() : def;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { DisconnectWebSocketAsync().GetAwaiter().GetResult(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await DisconnectWebSocketAsync().ConfigureAwait(false);
    }

    // ------------------- CDP 页面观测与脱敏脚本（零密码泄露） ------------------- //

    private const string PageInfoScript = """
(function(){
  return JSON.stringify({
    url: location.href,
    title: document.title || '',
    ready_state: document.readyState,
    viewport: { width: window.innerWidth, height: window.innerHeight },
    scroll: { x: Math.round(window.scrollX), y: Math.round(window.scrollY), maxY: Math.max(0, (document.documentElement.scrollHeight||0) - window.innerHeight) }
  });
})();
""";

    internal const string ObserveDomScript = """
(function(){
  // 先清除上一轮残留的 data-muse-ref，避免动态页产生重复 @eN 导致误操作隐藏旧元素
  var stale=document.querySelectorAll('[data-muse-ref]');
  for(var s=0;s<stale.length;s++)stale[s].removeAttribute('data-muse-ref');

  function isSensitive(el){
    if(!el)return false;
    var t=(el.type||'').toLowerCase();
    if(t==='password')return true;
    var ac=(el.getAttribute('autocomplete')||'').toLowerCase();
    if(ac.indexOf('password')>=0||ac.indexOf('cc-')>=0)return true;
    var nm=((el.name||'')+' '+(el.id||'')).toLowerCase();
    if(/passw|passwd|cvv|cvc|card.?num|security.?code/.test(nm)&&el.tagName==='INPUT')return true;
    return false;
  }
  function isVisible(el){
    if(!el||!el.getBoundingClientRect)return false;
    if(el.hasAttribute&&el.hasAttribute('hidden'))return false;
    if(el.getAttribute&&el.getAttribute('aria-hidden')==='true')return false;
    var r=el.getBoundingClientRect();
    if(r.width<2||r.height<2)return false;
    var st=window.getComputedStyle(el);
    if(!st||st.display==='none'||st.visibility==='hidden'||parseFloat(st.opacity||'1')<0.05)return false;
    return true;
  }
  function isHiddenSubtree(el){
    if(!el||el.nodeType!==1)return false;
    var tag=(el.tagName||'').toUpperCase();
    if(tag==='SCRIPT'||tag==='STYLE'||tag==='NOSCRIPT'||tag==='TEMPLATE'||tag==='SVG'||tag==='IFRAME')return true;
    if(el.hasAttribute('hidden')||el.getAttribute('aria-hidden')==='true')return true;
    if(isSensitive(el))return true;
    var st=window.getComputedStyle(el);
    if(!st||st.display==='none'||st.visibility==='hidden'||parseFloat(st.opacity||'1')<0.05)return true;
    return false;
  }
  var selector='a[href],button,input,textarea,select,[role="button"],[role="link"],[role="textbox"],[role="checkbox"],[role="switch"],[role="tab"],[role="menuitem"],[contenteditable="true"]';
  var nodes=document.querySelectorAll(selector);
  var elements=[];
  var idx=1;
  for(var i=0;i<nodes.length&&elements.length<120;i++){
    var el=nodes[i];
    if(!isVisible(el))continue;
    var r=el.getBoundingClientRect();
    var ref='@e'+(idx++);
    el.setAttribute('data-muse-ref',ref);
    var sens=isSensitive(el);
    var label=(el.getAttribute('aria-label')||el.getAttribute('placeholder')||el.getAttribute('title')||el.innerText||el.value||'').replace(/\s+/g,' ').trim().slice(0,80);
    if(sens)label='[REDACTED_PASSWORD]';
    var val='';
    if(el.tagName==='INPUT'||el.tagName==='TEXTAREA'||el.tagName==='SELECT'){
      val=sens?'[REDACTED_PASSWORD]':String(el.value||'').slice(0,80);
    }
    var item={
      ref:ref,
      tag:el.tagName.toLowerCase(),
      role:el.getAttribute('role')||'',
      type:(el.type||'').toLowerCase(),
      label:label,
      x:Math.round(r.left+r.width/2),
      y:Math.round(r.top+r.height/2)
    };
    if(val)item.value=val;
    if(el.type==='checkbox'||el.type==='radio')item.checked=!!el.checked;
    if(el.disabled)item.disabled=true;
    elements.push(item);
  }
  // 在真实挂载 DOM 上遍历可见文本（绝不使用游离 cloneNode.innerText，杜绝 display:none 隐藏提示注入泄露）
  var textChunks=[];
  var textLen=0;
  try{
    if(document.body){
      var walk=function(node){
        if(!node||textLen>=6500)return;
        if(node.nodeType===3){
          var s=(node.nodeValue||'').replace(/[ \t\r\n]+/g,' ').trim();
          if(s){
            textChunks.push(s);
            textLen+=s.length+1;
          }
          return;
        }
        if(node.nodeType!==1)return;
        if(isHiddenSubtree(node))return;
        var children=node.childNodes;
        for(var c=0;c<children.length&&textLen<6500;c++)walk(children[c]);
      };
      walk(document.body);
    }
  }catch(e){}
  var rawText=textChunks.join('\n').slice(0,6500);
  var safeTitle=String(document.title||'').replace(/[\r\n\x00-\x1F`<>]+/g,' ').trim().slice(0,160);
  return JSON.stringify({
    url:location.href,
    title:safeTitle,
    untrusted_web_content:true,
    viewport:{width:window.innerWidth,height:window.innerHeight},
    scroll:{x:Math.round(window.scrollX),y:Math.round(window.scrollY)},
    text:rawText,
    elements:elements
  });
})();
""";

    private const string FindRefJsHelper = """
function findRef(root,r){
  var m=root.querySelector('[data-muse-ref="'+r+'"]');
  if(m)return m;
  var all=root.querySelectorAll('*');
  for(var i=0;i<all.length;i++){
    if(all[i].shadowRoot){
      var sub=findRef(all[i].shadowRoot,r);
      if(sub)return sub;
    }
  }
  return null;
}
""";

    private const string IsSensitiveJsHelper = """
function isSens(el){
  if(!el||el.nodeType!==1)return false;
  var t=(el.type||'').toLowerCase();
  if(t==='password')return true;
  var ac=(el.getAttribute('autocomplete')||'').toLowerCase();
  if(ac.indexOf('password')>=0||ac.indexOf('cc-')>=0)return true;
  var nm=((el.name||'')+' '+(el.id||'')).toLowerCase();
  return /passw|passwd|cvv|cvc|card.?num|security.?code/.test(nm)&&el.tagName==='INPUT';
}
""";

    internal static string BuildObserveFrameJs(int startIdx, int maxElements, double offsetX, double offsetY, int maxTextChars = 6500)
    {
        var jOx = offsetX.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        var jOy = offsetY.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        var cap = Math.Clamp(maxElements, 0, 120);
        var txtCap = Math.Clamp(maxTextChars, 200, 8500);
        return $$"""
(function(){
  function clearRefs(root){
    var st=root.querySelectorAll('[data-muse-ref]');
    for(var s=0;s<st.length;s++)st[s].removeAttribute('data-muse-ref');
    var all=root.querySelectorAll('*');
    for(var k=0;k<all.length;k++){
      if(all[k].shadowRoot)clearRefs(all[k].shadowRoot);
    }
  }
  clearRefs(document);
  function isSensitive(el){
    if(!el)return false;
    var t=(el.type||'').toLowerCase();
    if(t==='password')return true;
    var ac=(el.getAttribute('autocomplete')||'').toLowerCase();
    if(ac.indexOf('password')>=0||ac.indexOf('cc-')>=0)return true;
    var nm=((el.name||'')+' '+(el.id||'')).toLowerCase();
    if(/passw|passwd|cvv|cvc|card.?num|security.?code/.test(nm)&&el.tagName==='INPUT')return true;
    return false;
  }
  function isVisible(el){
    if(!el||!el.getBoundingClientRect)return false;
    if(el.hasAttribute&&el.hasAttribute('hidden'))return false;
    if(el.getAttribute&&el.getAttribute('aria-hidden')==='true')return false;
    var r=el.getBoundingClientRect();
    if(r.width<2||r.height<2)return false;
    var st=window.getComputedStyle(el);
    if(!st||st.display==='none'||st.visibility==='hidden'||parseFloat(st.opacity||'1')<0.05)return false;
    return true;
  }
  function isHiddenSubtree(el){
    if(!el||el.nodeType!==1)return false;
    var tag=(el.tagName||'').toUpperCase();
    if(tag==='SCRIPT'||tag==='STYLE'||tag==='NOSCRIPT'||tag==='TEMPLATE'||tag==='SVG'||tag==='IFRAME')return true;
    if(el.hasAttribute('hidden')||el.getAttribute('aria-hidden')==='true')return true;
    if(isSensitive(el))return true;
    var st=window.getComputedStyle(el);
    if(!st||st.display==='none'||st.visibility==='hidden'||parseFloat(st.opacity||'1')<0.05)return true;
    return false;
  }
  var selector='a[href],button,input,textarea,select,[role="button"],[role="link"],[role="textbox"],[role="checkbox"],[role="switch"],[role="tab"],[role="menuitem"],[contenteditable="true"]';
  var nodes=[];
  function collectInteractive(root){
    if(nodes.length>=400)return;
    var list=root.querySelectorAll(selector);
    for(var i=0;i<list.length&&nodes.length<400;i++)nodes.push(list[i]);
    var all=root.querySelectorAll('*');
    for(var k=0;k<all.length&&nodes.length<400;k++){
      if(all[k].shadowRoot)collectInteractive(all[k].shadowRoot);
    }
  }
  collectInteractive(document);
  var elements=[];
  var idx={{startIdx}};
  var maxEl={{cap}};
  var ox={{jOx}};
  var oy={{jOy}};
  for(var i=0;i<nodes.length&&elements.length<maxEl;i++){
    var el=nodes[i];
    if(!isVisible(el))continue;
    var r=el.getBoundingClientRect();
    var ref='@e'+(idx++);
    el.setAttribute('data-muse-ref',ref);
    var sens=isSensitive(el);
    var label=(el.getAttribute('aria-label')||el.getAttribute('placeholder')||el.getAttribute('title')||el.innerText||el.value||'').replace(/\s+/g,' ').trim().slice(0,80);
    if(sens)label='[REDACTED_PASSWORD]';
    var val='';
    if(el.tagName==='INPUT'||el.tagName==='TEXTAREA'||el.tagName==='SELECT'){
      val=sens?'[REDACTED_PASSWORD]':String(el.value||'').slice(0,80);
    }else if(el.isContentEditable){
      val=String(el.innerText||el.textContent||'').replace(/\s+/g,' ').trim().slice(0,80);
    }
    var item={
      ref:ref,
      tag:el.tagName.toLowerCase(),
      role:el.getAttribute('role')||'',
      type:(el.type||'').toLowerCase(),
      label:label,
      x:Math.round(r.left+r.width/2+ox),
      y:Math.round(r.top+r.height/2+oy)
    };
    if(val)item.value=val;
    if(el.type==='checkbox'||el.type==='radio')item.checked=!!el.checked;
    if(el.disabled)item.disabled=true;
    elements.push(item);
  }
  var textChunks=[];
  var textLen=0;
  var maxTxt={{txtCap}};
  try{
    if(document.body){
      var walk=function(node){
        if(!node||textLen>=maxTxt)return;
        if(node.nodeType===3){
          var s=(node.nodeValue||'').replace(/[ \t\r\n]+/g,' ').trim();
          if(s){
            textChunks.push(s);
            textLen+=s.length+1;
          }
          return;
        }
        if(node.nodeType!==1)return;
        if(isHiddenSubtree(node))return;
        if(node.shadowRoot){
          var sr=node.shadowRoot.childNodes;
          for(var sc=0;sc<sr.length&&textLen<maxTxt;sc++)walk(sr[sc]);
        }
        var children=node.childNodes;
        for(var c=0;c<children.length&&textLen<maxTxt;c++)walk(children[c]);
      };
      walk(document.body);
    }
  }catch(e){}
  var rawText=textChunks.join('\n').slice(0,maxTxt);
  var safeTitle=String(document.title||'').replace(/[\r\n\x00-\x1F`<>]+/g,' ').trim().slice(0,160);
  return JSON.stringify({
    url:location.href,
    title:safeTitle,
    untrusted_web_content:true,
    viewport:{width:window.innerWidth,height:window.innerHeight},
    scroll:{x:Math.round(window.scrollX),y:Math.round(window.scrollY)},
    text:rawText,
    elements:elements
  });
})();
""";
    }

    internal static string BuildLocateRefJs(string refId)
    {
        var jr = JsonSerializer.Serialize(refId);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  try{el.scrollIntoView({block:'center',inline:'center',behavior:'instant'});}catch(e){try{el.scrollIntoView();}catch(e2){ } }
  var r=el.getBoundingClientRect();
  if(r.width<=0||r.height<=0)return JSON.stringify({error:'Element not visible: '+{{jr}} });
  return JSON.stringify({x:r.left+r.width/2,y:r.top+r.height/2,w:r.width,h:r.height});
})();
""";
    }

    internal static string BuildInspectEditableRefJs(string refId)
    {
        var jr = JsonSerializer.Serialize(refId);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  {{IsSensitiveJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}},notFound:true});
  var tag=(el.tagName||'').toUpperCase();
  var t=(el.type||'').toLowerCase();
  var nonTextTypes={checkbox:1,radio:1,submit:1,button:1,reset:1,file:1,image:1,hidden:1,range:1,color:1};
  var editable=(tag==='TEXTAREA')||(tag==='INPUT'&&!nonTextTypes[t])||!!el.isContentEditable;
  if(!editable)return JSON.stringify({error:'Element is not editable: '+{{jr}},notEditable:true});
  if(el.disabled||el.readOnly)return JSON.stringify({error:'Element is disabled or readOnly: '+{{jr}},notEditable:true});
  try{el.scrollIntoView({block:'center',inline:'center',behavior:'instant'});}catch(e){try{el.scrollIntoView();}catch(e2){ } }
  var r=el.getBoundingClientRect();
  if(r.width<=0||r.height<=0)return JSON.stringify({error:'Element not visible: '+{{jr}},notEditable:true});
  var sens=isSens(el);
  var cur=(tag==='INPUT'||tag==='TEXTAREA')?String(el.value||''):String(el.textContent||'');
  return JSON.stringify({
    ok:true,
    x:r.left+r.width/2,
    y:r.top+r.height/2,
    editable:true,
    sensitive:sens,
    value:sens?'':cur,
    valueLength:cur.length,
    tag:tag.toLowerCase(),
    isContentEditable:!!el.isContentEditable
  });
})();
""";
    }

    internal static string BuildVerifyEditableRefJs(string refId, string expectedText)
    {
        var jr = JsonSerializer.Serialize(refId);
        var je = JsonSerializer.Serialize(expectedText);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  {{IsSensitiveJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  var tag=(el.tagName||'').toUpperCase();
  var sens=isSens(el);
  var cur=(tag==='INPUT'||tag==='TEXTAREA')?String(el.value||''):String(el.textContent||'');
  var exp={{je}};
  return JSON.stringify({
    ok:true,
    sensitive:sens,
    value:sens?'[REDACTED_PASSWORD]':cur,
    valueLength:cur.length,
    exact:(cur===exp)
  });
})();
""";
    }

    internal static string BuildInspectActiveEditableJs()
    {
        return $$"""
(function(){
  {{IsSensitiveJsHelper}}
  var el=document.activeElement;
  while(el&&el.shadowRoot&&el.shadowRoot.activeElement)el=el.shadowRoot.activeElement;
  if(!el||el===document.body||el===document.documentElement)return JSON.stringify({editable:false});
  var tag=(el.tagName||'').toUpperCase();
  var t=(el.type||'').toLowerCase();
  var nonTextTypes={checkbox:1,radio:1,submit:1,button:1,reset:1,file:1,image:1,hidden:1,range:1,color:1};
  var editable=(tag==='TEXTAREA')||(tag==='INPUT'&&!nonTextTypes[t])||!!el.isContentEditable;
  if(!editable||el.disabled||el.readOnly)return JSON.stringify({editable:false});
  var sens=isSens(el);
  var cur=(tag==='INPUT'||tag==='TEXTAREA')?String(el.value||''):String(el.textContent||'');
  return JSON.stringify({
    editable:true,
    sensitive:sens,
    value:sens?'':cur,
    valueLength:cur.length,
    tag:tag.toLowerCase()
  });
})();
""";
    }

    internal static string BuildVerifyActiveEditableJs(string expectedText)
    {
        var je = JsonSerializer.Serialize(expectedText);
        return $$"""
(function(){
  {{IsSensitiveJsHelper}}
  var el=document.activeElement;
  while(el&&el.shadowRoot&&el.shadowRoot.activeElement)el=el.shadowRoot.activeElement;
  if(!el)return JSON.stringify({error:'No active element'});
  var tag=(el.tagName||'').toUpperCase();
  var sens=isSens(el);
  var cur=(tag==='INPUT'||tag==='TEXTAREA')?String(el.value||''):String(el.textContent||'');
  var exp={{je}};
  return JSON.stringify({
    ok:true,
    sensitive:sens,
    value:sens?'[REDACTED_PASSWORD]':cur,
    valueLength:cur.length,
    exact:(cur===exp)
  });
})();
""";
    }

    internal static string BuildFillActiveEditableJs(string text, bool append)
    {
        var jt = JsonSerializer.Serialize(text);
        var ja = append ? "true" : "false";
        return $$"""
(function(){
  {{IsSensitiveJsHelper}}
  var el=document.activeElement;
  while(el&&el.shadowRoot&&el.shadowRoot.activeElement)el=el.shadowRoot.activeElement;
  if(!el)return JSON.stringify({error:'No active element'});
  var sens=isSens(el);
  var val={{jt}};
  if(el.tagName==='INPUT'||el.tagName==='TEXTAREA'){
    var prev=String(el.value||'');
    var next={{ja}}?(prev+val):val;
    var proto=el.tagName==='TEXTAREA'?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype;
    var desc=Object.getOwnPropertyDescriptor(proto,'value');
    if(desc&&desc.set)desc.set.call(el,next);else el.value=next;
    var tr=el._valueTracker;
    if(tr&&typeof tr.setValue==='function'){try{tr.setValue(prev===next?'':prev);}catch(e){ } }
    try{el.dispatchEvent(new InputEvent('beforeinput',{bubbles:true,cancelable:true,data:val,inputType:'insertText'}));}catch(e){ }
    try{el.dispatchEvent(new InputEvent('input',{bubbles:true,data:val,inputType:'insertText'}));}catch(e){el.dispatchEvent(new Event('input',{bubbles:true}));}
    el.dispatchEvent(new Event('change',{bubbles:true}));
    return JSON.stringify({ok:true,len:next.length,sensitive:sens});
  }
  if(el.isContentEditable){
    var nextCe={{ja}}?((el.textContent||'')+val):val;
    el.textContent=nextCe;
    try{el.dispatchEvent(new InputEvent('input',{bubbles:true,data:val,inputType:'insertText'}));}catch(e){el.dispatchEvent(new Event('input',{bubbles:true}));}
    return JSON.stringify({ok:true,len:nextCe.length,sensitive:false});
  }
  return JSON.stringify({error:'Active element is not editable'});
})();
""";
    }

    internal static string BuildReadRefJs(string refId, string mode, string attr)
    {
        var jr = JsonSerializer.Serialize(refId);
        var jm = JsonSerializer.Serialize(mode);
        var ja = JsonSerializer.Serialize(attr);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  {{IsSensitiveJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  var isPwd=isSens(el);
  var m={{jm}};
  var out=null;
  if(m==='html')out=isPwd?'[REDACTED_PASSWORD]':(el.outerHTML||'').slice(0,4000);
  else if(m==='value')out=isPwd?'[REDACTED_PASSWORD]':String(el.value||'');
  else if(m==='checked')out=!!el.checked;
  else if(m==='attribute')out=isPwd?'[REDACTED_PASSWORD]':el.getAttribute({{ja}});
  else out=isPwd?'[REDACTED_PASSWORD]':(el.innerText||el.textContent||'').trim().slice(0,4000);
  return JSON.stringify({ref:{{jr}},read:m,value:out});
})();
""";
    }

    internal static string BuildFocusRefJs(string refId)
    {
        var jr = JsonSerializer.Serialize(refId);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  try{el.scrollIntoView({block:'center',behavior:'instant'});}catch(e){}
  el.focus();
  return JSON.stringify({ok:true,ref:{{jr}} });
})();
""";
    }

    internal static string BuildFillRefJs(string refId, string text, bool append)
    {
        var jr = JsonSerializer.Serialize(refId);
        var jt = JsonSerializer.Serialize(text);
        var ja = append ? "true" : "false";
        return $$"""
(function(){
  {{FindRefJsHelper}}
  {{IsSensitiveJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  var sens=isSens(el);
  try{el.scrollIntoView({block:'center',behavior:'instant'});}catch(e){}
  el.focus();
  var val={{jt}};
  if(el.tagName==='INPUT'||el.tagName==='TEXTAREA'){
    var prev=String(el.value||'');
    var next={{ja}}?(prev+val):val;
    var proto=el.tagName==='TEXTAREA'?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype;
    var desc=Object.getOwnPropertyDescriptor(proto,'value');
    if(desc&&desc.set)desc.set.call(el,next);else el.value=next;
    var tr=el._valueTracker;
    if(tr&&typeof tr.setValue==='function'){try{tr.setValue(prev===next?'':prev);}catch(e){ } }
    try{el.dispatchEvent(new InputEvent('beforeinput',{bubbles:true,cancelable:true,data:val,inputType:'insertText'}));}catch(e){ }
    try{el.dispatchEvent(new InputEvent('input',{bubbles:true,data:val,inputType:'insertText'}));}catch(e){el.dispatchEvent(new Event('input',{bubbles:true}));}
    el.dispatchEvent(new Event('change',{bubbles:true}));
    return JSON.stringify({ok:true,ref:{{jr}},len:next.length,sensitive:sens});
  }
  if(el.isContentEditable){
    var nextCe={{ja}}?((el.textContent||'')+val):val;
    el.textContent=nextCe;
    try{el.dispatchEvent(new InputEvent('input',{bubbles:true,data:val,inputType:'insertText'}));}catch(e){el.dispatchEvent(new Event('input',{bubbles:true}));}
    return JSON.stringify({ok:true,ref:{{jr}},len:nextCe.length,sensitive:false});
  }
  return JSON.stringify({error:'Element is not editable: '+{{jr}} });
})();
""";
    }

    internal static string BuildSelectRefJs(string refId, string value)
    {
        var jr = JsonSerializer.Serialize(refId);
        var jv = JsonSerializer.Serialize(value);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el||el.tagName!=='SELECT')return JSON.stringify({error:'Select element not found: '+{{jr}} });
  var want={{jv}};
  var found=false;
  for(var i=0;i<el.options.length;i++){
    var o=el.options[i];
    if(o.value===want||(o.text||'').trim()===want){el.selectedIndex=i;found=true;break;}
  }
  if(!found)return JSON.stringify({error:'Option not found: '+want});
  el.dispatchEvent(new Event('input',{bubbles:true}));
  el.dispatchEvent(new Event('change',{bubbles:true}));
  return JSON.stringify({ok:true,ref:{{jr}},value:el.value});
})();
""";
    }

    internal static string BuildCheckRefJs(string refId, bool checkedVal)
    {
        var jr = JsonSerializer.Serialize(refId);
        var jc = checkedVal ? "true" : "false";
        return $$"""
(function(){
  {{FindRefJsHelper}}
  var el=findRef(document,{{jr}});
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  if(el.tagName==='INPUT'&&(el.type==='checkbox'||el.type==='radio')){
    if(!!el.checked!=={{jc}})el.click();
    return JSON.stringify({ok:true,ref:{{jr}},checked:!!el.checked});
  }
  var aria=el.getAttribute('aria-checked');
  if(aria!==null){
    if((aria==='true')!=={{jc}})el.click();
    return JSON.stringify({ok:true,ref:{{jr}},checked:el.getAttribute('aria-checked')==='true'});
  }
  el.click();
  return JSON.stringify({ok:true,ref:{{jr}} });
})();
""";
    }

    internal static string BuildScrollJs(string refId, string direction, int pixels, string edge)
    {
        var jr = JsonSerializer.Serialize(refId);
        var jd = JsonSerializer.Serialize(direction);
        var je = JsonSerializer.Serialize(edge);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  var el={{jr}}?findRef(document,{{jr}}):null;
  var e={{je}},d={{jd}},px={{pixels}};
  if(el&&el.scrollHeight>el.clientHeight){
    if(e==='top')el.scrollTop=0;
    else if(e==='bottom')el.scrollTop=el.scrollHeight;
    else if(d==='up')el.scrollTop-=px;
    else if(d==='left')el.scrollLeft-=px;
    else if(d==='right')el.scrollLeft+=px;
    else el.scrollTop+=px;
  }else{
    if(e==='top')window.scrollTo(0,0);
    else if(e==='bottom')window.scrollTo(0,document.documentElement.scrollHeight);
    else if(d==='up')window.scrollBy(0,-px);
    else if(d==='left')window.scrollBy(-px,0);
    else if(d==='right')window.scrollBy(px,0);
    else window.scrollBy(0,px);
  }
  return JSON.stringify({ok:true,x:Math.round(window.scrollX),y:Math.round(window.scrollY)});
})();
""";
    }

    internal static string BuildDetailedPageInfoJs() => """
(function(){
  var docEl=document.documentElement;
  var w=window.innerWidth||0;
  var h=window.innerHeight||0;
  var sh=(docEl&&docEl.scrollHeight)||0;
  var dpr=window.devicePixelRatio||1;
  return JSON.stringify({
    url: location.href||'',
    title: String(document.title||'').replace(/[\r\n\x00-\x1F]+/g,' ').trim().slice(0,200),
    contentType: document.contentType||'text/html',
    readyState: document.readyState||'complete',
    width: w,
    height: h,
    deviceScaleFactor: dpr,
    scrollX: Math.round(window.scrollX||0),
    scrollY: Math.round(window.scrollY||(docEl&&docEl.scrollTop)||0),
    scrollMaxY: Math.max(0, Math.round(sh-h))
  });
})();
""";

    internal static string BuildReadPageJs(string readKind)
    {
        var jk = JsonSerializer.Serialize(readKind);
        return $$"""
(function(){
  function isSens(el){
    if(!el||el.nodeType!==1)return false;
    var t=(el.type||'').toLowerCase();
    if(t==='password')return true;
    var ac=(el.getAttribute('autocomplete')||'').toLowerCase();
    if(ac.indexOf('password')>=0||ac.indexOf('cc-')>=0)return true;
    var nm=((el.name||'')+' '+(el.id||'')).toLowerCase();
    return /passw|passwd|cvv|cvc|card.?num|security.?code/.test(nm)&&el.tagName==='INPUT';
  }
  var kind={{jk}};
  if(kind==='html'){
    var clone=document.documentElement?document.documentElement.cloneNode(true):null;
    if(!clone)return JSON.stringify({text:''});
    var drop=clone.querySelectorAll('script,style,noscript');
    for(var i=0;i<drop.length;i++)drop[i].remove();
    var inputs=clone.querySelectorAll('input,textarea');
    for(var j=0;j<inputs.length;j++){
      if(isSens(inputs[j])){inputs[j].removeAttribute('value');inputs[j].setAttribute('value','[REDACTED_PASSWORD]');}
    }
    return JSON.stringify({text:(clone.outerHTML||'').slice(0,32000)});
  }
  var chunks=[];var len=0;
  function walk(n){
    if(!n||len>=24000)return;
    if(n.nodeType===3){
      var s=(n.nodeValue||'').replace(/[ \t\r\n]+/g,' ').trim();
      if(s){chunks.push(s);len+=s.length+1;}
      return;
    }
    if(n.nodeType!==1)return;
    var tag=(n.tagName||'').toUpperCase();
    if(tag==='SCRIPT'||tag==='STYLE'||tag==='NOSCRIPT'||tag==='TEMPLATE'||tag==='SVG'||tag==='IFRAME')return;
    if(n.hasAttribute('hidden')||n.getAttribute('aria-hidden')==='true'||isSens(n))return;
    var st=window.getComputedStyle(n);
    if(!st||st.display==='none'||st.visibility==='hidden'||parseFloat(st.opacity||'1')<0.05)return;
    if(n.shadowRoot){
      for(var sc=0;sc<n.shadowRoot.childNodes.length&&len<24000;sc++)walk(n.shadowRoot.childNodes[sc]);
    }
    for(var c=0;c<n.childNodes.length&&len<24000;c++)walk(n.childNodes[c]);
  }
  if(document.body)walk(document.body);
  return JSON.stringify({text:chunks.join('\n').slice(0,24000)});
})();
""";
    }

    internal static string BuildFillAtJs(double x, double y, string text, bool append)
    {
        var jt = JsonSerializer.Serialize(text);
        var ja = append ? "true" : "false";
        var jx = x.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        var jy = y.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        return $$"""
(function(){
  var el=document.elementFromPoint({{jx}},{{jy}});
  if(!el)return JSON.stringify({error:'No element at point'});
  var ac=(el.getAttribute('autocomplete')||'').toLowerCase();
  var nm=((el.name||'')+' '+(el.id||'')).toLowerCase();
  var isSens=(el.type||'').toLowerCase()==='password'||ac.indexOf('password')>=0||ac.indexOf('cc-')>=0||(/passw|passwd|cvv|cvc|card.?num|security.?code/.test(nm)&&el.tagName==='INPUT');
  el.focus();
  var val={{jt}};
  if(el.tagName==='INPUT'||el.tagName==='TEXTAREA'){
    var next={{ja}}?(String(el.value||'')+val):val;
    var proto=el.tagName==='TEXTAREA'?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype;
    var desc=Object.getOwnPropertyDescriptor(proto,'value');
    if(desc&&desc.set)desc.set.call(el,next);else el.value=next;
    el.dispatchEvent(new Event('input',{bubbles:true}));
    el.dispatchEvent(new Event('change',{bubbles:true}));
    return JSON.stringify({ok:true,sensitive:isSens});
  }
  if(el.isContentEditable){
    var nextCe={{ja}}?((el.textContent||'')+val):val;
    el.textContent=nextCe;
    el.dispatchEvent(new InputEvent('input',{bubbles:true,data:val,inputType:'insertText'}));
    return JSON.stringify({ok:true,sensitive:false});
  }
  return JSON.stringify({error:'Element at point is not editable'});
})();
""";
    }

    internal static string BuildScrollAtJs(double x, double y, string direction, int pixels)
    {
        var jd = JsonSerializer.Serialize(direction);
        var jx = x.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        var jy = y.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        return $$"""
(function(){
  var el=document.elementFromPoint({{jx}},{{jy}});
  var d={{jd}},px={{pixels}};
  while(el&&el!==document.body&&el!==document.documentElement){
    if(el.scrollHeight>el.clientHeight+4||el.scrollWidth>el.clientWidth+4)break;
    el=el.parentElement;
  }
  if(el&&el!==document.body&&el!==document.documentElement){
    if(d==='up')el.scrollTop-=px;else if(d==='left')el.scrollLeft-=px;else if(d==='right')el.scrollLeft+=px;else el.scrollTop+=px;
  }else{
    if(d==='up')window.scrollBy(0,-px);else if(d==='left')window.scrollBy(-px,0);else if(d==='right')window.scrollBy(px,0);else window.scrollBy(0,px);
  }
  return JSON.stringify({ok:true,x:Math.round(window.scrollX),y:Math.round(window.scrollY)});
})();
""";
    }

    internal static string BuildWaitCheckJs(string waitText, string absentText, string refId, string state, string expectedVal)
    {
        var jt = JsonSerializer.Serialize(waitText);
        var ja = JsonSerializer.Serialize(absentText);
        var jr = JsonSerializer.Serialize(refId);
        var js = JsonSerializer.Serialize(state);
        var jv = JsonSerializer.Serialize(expectedVal);
        return $$"""
(function(){
  {{FindRefJsHelper}}
  {{IsSensitiveJsHelper}}
  var bodyTxt=(document.body&&(document.body.innerText||document.body.textContent))||'';
  if({{jt}}&&bodyTxt.indexOf({{jt}})<0)return false;
  if({{ja}}&&bodyTxt.indexOf({{ja}})>=0)return false;
  if({{jr}}){
    var el=findRef(document,{{jr}});
    var st={{js}};
    if(st==='hidden')return !el||el.offsetParent===null;
    if(!el)return false;
    if(st==='visible')return el.offsetParent!==null;
    if(st==='enabled')return !el.disabled;
    if(st==='disabled')return !!el.disabled;
    if(st==='checked')return !!el.checked;
    if(st==='unchecked')return !el.checked;
    if(st==='value'){
      if(isSens(el))return false;
      return String(el.value||'')==={{jv}};
    }
  }
  return true;
})();
""";
    }
}
