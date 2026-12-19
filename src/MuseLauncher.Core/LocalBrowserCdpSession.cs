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

    private readonly object stateLock = new();
    private readonly HashSet<string> authorizedTabIds = new(StringComparer.Ordinal);
    private readonly List<BrowserActivityLogEntry> activityLog = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pendingCdp = new();
    private readonly SemaphoreSlim sendGate = new(1, 1);

    private ClientWebSocket? ws;
    private CancellationTokenSource? receiveCts;
    private int nextCommandId = 1;
    private volatile bool pausedByUser;
    private bool disposed;

    public int DebugPort { get; private set; }
    public string BrowserLabel { get; private set; } = "";
    public string ActiveTabId { get; private set; } = "";
    public string ActiveTabUrl { get; private set; } = "";
    public string ActiveTabTitle { get; private set; } = "";
    public bool IsConnected => ws?.State == WebSocketState.Open && !string.IsNullOrEmpty(ActiveTabId);
    public bool IsPausedByUser => pausedByUser;

    public event Action<BrowserActivityLogEntry>? ActivityLogged;

    public void PauseForUserTakeover() => pausedByUser = true;
    public void ResumeAgentControl() => pausedByUser = false;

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

    /// <summary>附着到本机指定端口与标签页的 CDP WebSocket（严格直连 127.0.0.1）。</summary>
    public async Task AttachToTabAsync(
        int debugPort,
        CdpTabTarget tab,
        string browserLabel,
        bool autoAuthorize = true,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(tab);
        if (!Uri.TryCreate(tab.WebSocketDebuggerUrl, UriKind.Absolute, out var wsUri)
            || (wsUri.Host != "127.0.0.1" && !string.Equals(wsUri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("仅允许连接本机回环 CDP 调试端点 (127.0.0.1)");

        await DisconnectWebSocketAsync().ConfigureAwait(false);

        var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await socket.ConnectAsync(wsUri, ct).ConfigureAwait(false);

        var cts = new CancellationTokenSource();
        lock (stateLock)
        {
            ws = socket;
            receiveCts = cts;
            DebugPort = debugPort;
            BrowserLabel = browserLabel ?? "";
            ActiveTabId = tab.Id;
            ActiveTabUrl = tab.Url ?? "";
            ActiveTabTitle = tab.Title ?? "";
            if (autoAuthorize) authorizedTabIds.Add(tab.Id);
        }

        _ = Task.Run(() => ReceiveLoopAsync(socket, cts.Token), cts.Token);

        // 开启基本域以便导航与脚本求值稳定工作
        try { await SendCdpAsync("Page.enable", null, ct).ConfigureAwait(false); } catch { }
        try { await SendCdpAsync("Runtime.enable", null, ct).ConfigureAwait(false); } catch { }
    }

    public async Task DisconnectWebSocketAsync()
    {
        ClientWebSocket? oldWs;
        CancellationTokenSource? oldCts;
        lock (stateLock)
        {
            oldWs = ws;
            oldCts = receiveCts;
            ws = null;
            receiveCts = null;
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
        oldCts?.Dispose();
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
                var statusObj = new
                {
                    connected = IsConnected,
                    browser = BrowserLabel,
                    debug_port = DebugPort,
                    session_id = ActiveTabId,
                    tab_id = ActiveTabId,
                    url = ActiveTabUrl,
                    title = ActiveTabTitle,
                    control_owner = pausedByUser ? "user" : "agent",
                    paused = pausedByUser,
                    authorized = IsTabAuthorized(ActiveTabId),
                    authorized_tab_count = GetAuthorizedTabIds().Count,
                };
                var json = JsonSerializer.Serialize(statusObj);
                var okRes = new BrowserActionResult(true, cmd, $"{(pausedByUser ? "用户接管中" : "AI 已就绪")} · {ActiveTabTitle}", json);
                LogActivity(cmd, ActiveTabUrl, true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.tabs")
            {
                var all = DebugPort > 0
                    ? await LocalBrowserCatalog.ListPageTabsAsync(DebugPort, ct).ConfigureAwait(false)
                    : Array.Empty<CdpTabTarget>();
                var authOnly = all.Where(t => IsTabAuthorized(t.Id))
                    .Select(t => new { id = t.Id, title = t.Title, url = t.Url, active = t.Id == ActiveTabId })
                    .ToArray();
                var json = JsonSerializer.Serialize(new { tabs = authOnly });
                var okRes = new BrowserActionResult(true, cmd, $"已授权 {authOnly.Length} 个标签页", json);
                LogActivity(cmd, $"{authOnly.Length} tabs", true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.open")
            {
                var url = LocalBrowserAgentProtocol.ValidateNavigationUrl(GetStr(args, "url"))
                    ?? throw new ArgumentException("browser.open 需要有效的 http:// 或 https:// 绝对网址");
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

            if (!IsConnected)
                throw new InvalidOperationException("尚未连接本地浏览器标签页");
            if (!IsTabAuthorized(ActiveTabId))
                throw new UnauthorizedAccessException("当前标签页未获得用户授权，已阻止 AI 访问");

            if (cmd == "browser.close")
            {
                var closingId = ActiveTabId;
                var closingUrl = ActiveTabUrl;
                await DisconnectWebSocketAsync().ConfigureAwait(false);
                var closed = DebugPort > 0 && await LocalBrowserCatalog.CloseTabAsync(DebugPort, closingId, ct).ConfigureAwait(false);
                RevokeTab(closingId);
                var json = JsonSerializer.Serialize(new { closed, tab_id = closingId });
                var okRes = new BrowserActionResult(true, cmd, closed ? "已关闭授权标签页" : "已断开标签页", json);
                LogActivity(cmd, closingUrl, true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.screenshot")
            {
                var shot = await SendCdpAsync("Page.captureScreenshot", new { format = "png", fromSurface = true }, ct).ConfigureAwait(false);
                var b64 = shot.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.String ? (dEl.GetString() ?? "") : "";
                var png = string.IsNullOrEmpty(b64) ? Array.Empty<byte>() : Convert.FromBase64String(b64);
                var info = await ReadPageInfoAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已截取页面 PNG ({png.Length / 1024} KB)", info, ScreenshotPng: png);
                LogActivity(cmd, ActiveTabUrl, true, okRes.Summary);
                return okRes;
            }

            if (cmd == "browser.info")
            {
                var info = await ReadPageInfoAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"页面元信息：{ActiveTabTitle}", info);
                LogActivity(cmd, ActiveTabUrl, true, "info");
                return okRes;
            }

            if (cmd == "browser.observe")
            {
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已观测页面：{ActiveTabTitle}", obs);
                LogActivity(cmd, ActiveTabUrl, true, "observe");
                return okRes;
            }

            if (cmd == "browser.navigate")
            {
                var url = LocalBrowserAgentProtocol.ValidateNavigationUrl(GetStr(args, "url"))
                    ?? throw new ArgumentException("browser.navigate 仅允许有效的 http:// 或 https:// 绝对网址");
                await SendCdpAsync("Page.navigate", new { url }, ct).ConfigureAwait(false);
                await WaitForDocumentReadyAsync(ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已跳转至 {url}", obs);
                LogActivity(cmd, url, true, "navigated");
                return okRes;
            }

            if (cmd == "browser.reload")
            {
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
                var entryId = entries[targetIdx].GetProperty("id").GetInt32();
                await SendCdpAsync("Page.navigateToHistoryEntry", new { entryId }, ct).ConfigureAwait(false);
                await WaitForDocumentReadyAsync(ct).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, delta < 0 ? "已后退一页" : "已前进一页", obs);
                LogActivity(cmd, ActiveTabUrl, true, $"history delta={delta}");
                return okRes;
            }

            if (cmd == "browser.read")
            {
                var refId = RequireRef(args);
                var mode = GetStr(args, "read");
                if (string.IsNullOrEmpty(mode)) mode = "text";
                var attr = GetStr(args, "attribute");
                var readJson = await EvaluateJsonAsync(BuildReadRefJs(refId, mode, attr), ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已读取 {refId} ({mode})", readJson);
                LogActivity(cmd, refId, true, $"read {mode}");
                return okRes;
            }

            if (cmd == "browser.focus")
            {
                var refId = RequireRef(args);
                var focusJson = await EvaluateJsonAsync(BuildFocusRefJs(refId), ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已聚焦 {refId}", focusJson);
                LogActivity(cmd, refId, true, "focused");
                return okRes;
            }

            if (cmd == "browser.hover")
            {
                var refId = RequireRef(args);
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
                var button = GetStr(args, "button").ToLowerInvariant();
                if (button is not ("left" or "middle" or "right")) button = "left";
                var isDouble = GetBool(args, "double", false);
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
                await WaitForDocumentReadyAsync(ct, timeoutMs: 4000).ConfigureAwait(false);
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已{(isDouble ? "双击" : "点击")} {refId}", obs);
                LogActivity(cmd, refId, true, $"{button} click ({x:0},{y:0})");
                return okRes;
            }

            if (cmd == "browser.fill")
            {
                var refId = RequireRef(args);
                var text = GetStr(args, "text");
                var append = GetBool(args, "append", false);
                var submit = GetBool(args, "submit", false);
                var fillJson = await EvaluateJsonAsync(BuildFillRefJs(refId, text, append), ct).ConfigureAwait(false);
                using (var d = JsonDocument.Parse(fillJson))
                {
                    if (d.RootElement.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                        throw new InvalidOperationException(errEl.GetString());
                }
                if (submit)
                {
                    await DispatchKeyChordAsync("Enter", ct).ConfigureAwait(false);
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    await WaitForDocumentReadyAsync(ct, timeoutMs: 4000).ConfigureAwait(false);
                }
                var obs = await ObservePageAsync(ct).ConfigureAwait(false);
                var okRes = new BrowserActionResult(true, cmd, $"已在 {refId} 填入 {text.Length} 字{(submit ? "并回车提交" : "")}", obs);
                LogActivity(cmd, refId, true, $"fill len={text.Length} submit={submit}");
                return okRes;
            }

            if (cmd == "browser.select")
            {
                var refId = RequireRef(args);
                var val = GetStr(args, "value");
                var resJson = await EvaluateJsonAsync(BuildSelectRefJs(refId, val), ct).ConfigureAwait(false);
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
                var checkedVal = GetBool(args, "checked", true);
                var resJson = await EvaluateJsonAsync(BuildCheckRefJs(refId, checkedVal), ct).ConfigureAwait(false);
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
                if (!string.IsNullOrEmpty(refId))
                    await EvaluateJsonAsync(BuildFocusRefJs(refId), ct).ConfigureAwait(false);
                var keys = GetStr(args, "keys");
                if (string.IsNullOrWhiteSpace(keys)) throw new ArgumentException("browser.press 需要 keys 参数");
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
                var dir = GetStr(args, "direction").ToLowerInvariant();
                if (string.IsNullOrEmpty(dir)) dir = "down";
                var pixels = Math.Clamp(GetInt(args, "pixels", 600), 50, 8000);
                var edge = GetStr(args, "edge").ToLowerInvariant();
                await EvaluateJsonAsync(BuildScrollJs(refId, dir, pixels, edge), ct).ConfigureAwait(false);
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
                var state = GetStr(args, "state").ToLowerInvariant();
                var expectedVal = GetStr(args, "value");

                if (delayMs > 0) await Task.Delay(delayMs, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(waitText) || !string.IsNullOrEmpty(absentText) || !string.IsNullOrEmpty(refId))
                {
                    var deadline = Environment.TickCount64 + timeoutMs;
                    var matched = false;
                    while (Environment.TickCount64 < deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        var checkJson = await EvaluateJsonAsync(
                            BuildWaitCheckJs(waitText, absentText, refId, state, expectedVal), ct).ConfigureAwait(false);
                        if (checkJson == "true")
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

    /// <summary>抓取当前页面的脱敏文本 + @e1..@e120 交互元素表（密码字段一律替换为 [REDACTED_PASSWORD]）。</summary>
    public async Task<string> ObservePageAsync(CancellationToken ct = default)
    {
        var json = await EvaluateJsonAsync(ObserveDomScript, ct).ConfigureAwait(false);
        UpdateActiveMetaFromJson(json);
        return json;
    }

    public async Task<string> ReadPageInfoAsync(CancellationToken ct = default)
    {
        var json = await EvaluateJsonAsync(PageInfoScript, ct).ConfigureAwait(false);
        UpdateActiveMetaFromJson(json);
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
                ActiveTabTitle = tEl.GetString() ?? ActiveTabTitle;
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

    private async Task<(double X, double Y)> LocateElementCenterAsync(string refId, CancellationToken ct)
    {
        var rectJson = await EvaluateJsonAsync(BuildLocateRefJs(refId), ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(rectJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException(errEl.GetString());
        var x = root.GetProperty("x").GetDouble();
        var y = root.GetProperty("y").GetDouble();
        return (x, y);
    }

    private async Task DispatchKeyChordAsync(string chord, CancellationToken ct)
    {
        var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries);
        var modifiers = 0;
        var mainKey = parts.Length > 0 ? parts[^1] : chord;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].Trim().ToLowerInvariant())
            {
                case "alt": modifiers |= 1; break;
                case "control" or "ctrl": modifiers |= 2; break;
                case "meta" or "cmd" or "command": modifiers |= 4; break;
                case "shift": modifiers |= 8; break;
            }
        }
        var (key, code, vk, text) = MapKey(mainKey);
        await SendCdpAsync("Input.dispatchKeyEvent", new
        {
            type = string.IsNullOrEmpty(text) ? "rawKeyDown" : "keyDown",
            modifiers,
            key,
            code,
            windowsVirtualKeyCode = vk,
            nativeVirtualKeyCode = vk,
            text,
            unmodifiedText = text,
        }, ct).ConfigureAwait(false);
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
            var s when s.Length == 1 => (s, char.IsLetter(s[0]) ? "Key" + char.ToUpperInvariant(s[0]) : s, char.ToUpperInvariant(s[0]), s),
            var s => (s, s, 0, ""),
        };
    }

    private async Task<string> EvaluateJsonAsync(string expression, CancellationToken ct)
    {
        var result = await SendCdpAsync("Runtime.evaluate", new
        {
            expression,
            returnByValue = true,
            awaitPromise = true,
        }, ct).ConfigureAwait(false);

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

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            pendingCdp.TryRemove(id, out _);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult res;
                do
                {
                    res = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        FailAllPending(new IOException("本地浏览器关闭了 CDP 连接"));
                        return;
                    }
                    if (res.Count > 0) ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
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
            FailAllPending(ex);
        }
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

    private static string ValidateRefFormat(string r)
    {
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
        if (disposed) return;
        disposed = true;
        try { DisconnectWebSocketAsync().GetAwaiter().GetResult(); } catch { }
        sendGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await DisconnectWebSocketAsync().ConfigureAwait(false);
        sendGate.Dispose();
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
    var r=el.getBoundingClientRect();
    if(r.width<2||r.height<2)return false;
    var st=window.getComputedStyle(el);
    if(!st||st.display==='none'||st.visibility==='hidden'||parseFloat(st.opacity||'1')<0.05)return false;
    return true;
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
  var rawText='';
  try{
    var clone=document.body?document.body.cloneNode(true):null;
    if(clone){
      var pwds=clone.querySelectorAll('input[type="password"],[autocomplete*="password"],[autocomplete*="cc-"]');
      for(var j=0;j<pwds.length;j++){pwds[j].value='[REDACTED_PASSWORD]';pwds[j].setAttribute('value','[REDACTED_PASSWORD]');}
      var scripts=clone.querySelectorAll('script,style,noscript,svg');
      for(var k=0;k<scripts.length;k++)scripts[k].remove();
      rawText=(clone.innerText||clone.textContent||'').replace(/[ \t]+/g,' ').replace(/\n{3,}/g,'\n\n').trim().slice(0,6500);
    }
  }catch(e){}
  return JSON.stringify({
    url:location.href,
    title:document.title||'',
    untrusted_web_content:true,
    viewport:{width:window.innerWidth,height:window.innerHeight},
    scroll:{x:Math.round(window.scrollX),y:Math.round(window.scrollY)},
    text:rawText,
    elements:elements
  });
})();
""";

    internal static string BuildLocateRefJs(string refId)
    {
        var jr = JsonSerializer.Serialize(refId);
        return $$"""
(function(){
  var el=document.querySelector('[data-muse-ref="'+{{jr}}+'"]');
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  try{el.scrollIntoView({block:'center',inline:'center',behavior:'instant'});}catch(e){try{el.scrollIntoView();}catch(e2){ } }
  var r=el.getBoundingClientRect();
  if(r.width<=0||r.height<=0)return JSON.stringify({error:'Element not visible: '+{{jr}} });
  return JSON.stringify({x:r.left+r.width/2,y:r.top+r.height/2,w:r.width,h:r.height});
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
  var el=document.querySelector('[data-muse-ref="'+{{jr}}+'"]');
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  var ac=(el.getAttribute('autocomplete')||'').toLowerCase();
  var nm=((el.name||'')+' '+(el.id||'')).toLowerCase();
  var isPwd=(el.type||'').toLowerCase()==='password'||ac.indexOf('password')>=0||ac.indexOf('cc-')>=0||(/passw|passwd|cvv|cvc|card.?num|security.?code/.test(nm)&&el.tagName==='INPUT');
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
  var el=document.querySelector('[data-muse-ref="'+{{jr}}+'"]');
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
  var el=document.querySelector('[data-muse-ref="'+{{jr}}+'"]');
  if(!el)return JSON.stringify({error:'Element not found: '+{{jr}} });
  try{el.scrollIntoView({block:'center',behavior:'instant'});}catch(e){}
  el.focus();
  var val={{jt}};
  if(el.tagName==='INPUT'||el.tagName==='TEXTAREA'){
    var next={{ja}}?(String(el.value||'')+val):val;
    var proto=el.tagName==='TEXTAREA'?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype;
    var desc=Object.getOwnPropertyDescriptor(proto,'value');
    if(desc&&desc.set)desc.set.call(el,next);else el.value=next;
    el.dispatchEvent(new Event('input',{bubbles:true}));
    el.dispatchEvent(new Event('change',{bubbles:true}));
    return JSON.stringify({ok:true,ref:{{jr}},len:next.length});
  }
  if(el.isContentEditable){
    var nextCe={{ja}}?((el.textContent||'')+val):val;
    el.textContent=nextCe;
    el.dispatchEvent(new InputEvent('input',{bubbles:true,data:val,inputType:'insertText'}));
    return JSON.stringify({ok:true,ref:{{jr}},len:nextCe.length});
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
  var el=document.querySelector('[data-muse-ref="'+{{jr}}+'"]');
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
  var el=document.querySelector('[data-muse-ref="'+{{jr}}+'"]');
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
  var el={{jr}}?document.querySelector('[data-muse-ref="'+{{jr}}+'"]'):null;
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

    internal static string BuildWaitCheckJs(string waitText, string absentText, string refId, string state, string expectedVal)
    {
        var jt = JsonSerializer.Serialize(waitText);
        var ja = JsonSerializer.Serialize(absentText);
        var jr = JsonSerializer.Serialize(refId);
        var js = JsonSerializer.Serialize(state);
        var jv = JsonSerializer.Serialize(expectedVal);
        return $$"""
(function(){
  var bodyTxt=(document.body&&(document.body.innerText||document.body.textContent))||'';
  if({{jt}}&&bodyTxt.indexOf({{jt}})<0)return false;
  if({{ja}}&&bodyTxt.indexOf({{ja}})>=0)return false;
  if({{jr}}){
    var el=document.querySelector('[data-muse-ref="'+{{jr}}+'"]');
    var st={{js}};
    if(st==='hidden')return !el||el.offsetParent===null;
    if(!el)return false;
    if(st==='visible')return el.offsetParent!==null;
    if(st==='enabled')return !el.disabled;
    if(st==='disabled')return !!el.disabled;
    if(st==='checked')return !!el.checked;
    if(st==='unchecked')return !el.checked;
    if(st==='value'){
      var ac=(el.getAttribute('autocomplete')||'').toLowerCase();
      var nm=((el.name||'')+' '+(el.id||'')).toLowerCase();
      var isPwd=(el.type||'').toLowerCase()==='password'||ac.indexOf('password')>=0||ac.indexOf('cc-')>=0||(/passw|passwd|cvv|cvc|card.?num|security.?code/.test(nm)&&el.tagName==='INPUT');
      if(isPwd)return false;
      return String(el.value||'')==={{jv}};
    }
  }
  return true;
})();
""";
    }
}
