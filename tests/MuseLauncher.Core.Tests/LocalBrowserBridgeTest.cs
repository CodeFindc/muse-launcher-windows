using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class LocalBrowserBridgeTest
{
    [Theory]
    [InlineData("https://muse.ai/", "https://muse.ai/")]
    [InlineData("http://example.com/path?q=1", "http://example.com/path?q=1")]
    [InlineData("  https://www.google.com/search?q=test  ", "https://www.google.com/search?q=test")]
    [InlineData("file:///C:/Windows/System32/cmd.exe", null)]
    [InlineData("chrome://settings/passwords", null)]
    [InlineData("edge://settings", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("data:text/html,<h1>hi</h1>", null)]
    [InlineData("about:blank", null)]
    [InlineData("", null)]
    [InlineData("not a url", null)]
    public void ValidateNavigationUrl_AllowsOnlyHttpAndHttps(string input, string? expected)
    {
        Assert.Equal(expected, LocalBrowserAgentProtocol.ValidateNavigationUrl(input));
    }

    [Fact]
    public void ApprovalModes_EnforceExpectedPolicies()
    {
        // 用户默认选择：已授权标签页全自动执行
        Assert.False(LocalBrowserAgentProtocol.RequiresConfirmation("browser.click", BrowserApprovalMode.AutoAuthorizedTabs));
        Assert.False(LocalBrowserAgentProtocol.RequiresConfirmation("browser.fill", BrowserApprovalMode.AutoAuthorizedTabs));
        Assert.False(LocalBrowserAgentProtocol.RequiresConfirmation("browser.navigate", BrowserApprovalMode.AutoAuthorizedTabs));

        // 写操作确认模式
        Assert.False(LocalBrowserAgentProtocol.RequiresConfirmation("browser.observe", BrowserApprovalMode.ConfirmWrites));
        Assert.False(LocalBrowserAgentProtocol.RequiresConfirmation("browser.read", BrowserApprovalMode.ConfirmWrites));
        Assert.False(LocalBrowserAgentProtocol.RequiresConfirmation("browser.scroll", BrowserApprovalMode.ConfirmWrites));
        Assert.False(LocalBrowserAgentProtocol.RequiresConfirmation("browser.screenshot", BrowserApprovalMode.ConfirmWrites));
        Assert.True(LocalBrowserAgentProtocol.RequiresConfirmation("browser.click", BrowserApprovalMode.ConfirmWrites));
        Assert.True(LocalBrowserAgentProtocol.RequiresConfirmation("browser.fill", BrowserApprovalMode.ConfirmWrites));
        Assert.True(LocalBrowserAgentProtocol.RequiresConfirmation("browser.navigate", BrowserApprovalMode.ConfirmWrites));

        // 全步确认模式
        Assert.True(LocalBrowserAgentProtocol.RequiresConfirmation("browser.observe", BrowserApprovalMode.ConfirmAll));
        Assert.True(LocalBrowserAgentProtocol.RequiresConfirmation("browser.click", BrowserApprovalMode.ConfirmAll));
    }

    [Fact]
    public void TryExtractActionBlock_ParsesValidBlock_TakesLatest_AndRejectsUnknownCommands()
    {
        var reply = """
            我先查看一下页面，然后帮你点击搜索按钮：
            ```muse-browser-action
            {"command":"browser.scroll","args":{"direction":"down","pixels":400},"reason":"先滚一下"}
            ```
            再执行点击：
            ```muse-browser-action
            {"command":"browser.click","args":{"ref":"@e7","button":"left"},"reason":"点击提交"}
            ```
            """;
        var parsed = LocalBrowserAgentProtocol.TryExtractActionBlock(reply);
        Assert.NotNull(parsed);
        Assert.Equal("browser.click", parsed!.Command);
        Assert.Equal("@e7", parsed.Args.GetProperty("ref").GetString());
        Assert.Equal("点击提交", parsed.Reason);

        var doneReply = """
            ```muse-browser-action
            {"done":true,"summary":"已完成商品价格对比"}
            ```
            """;
        var doneParsed = LocalBrowserAgentProtocol.TryExtractActionBlock(doneReply);
        Assert.NotNull(doneParsed);
        Assert.True(doneParsed!.Done);
        Assert.Equal("已完成商品价格对比", doneParsed.FinalSummary);

        // 非白名单命令必须拒绝
        var evilReply = """
            ```muse-browser-action
            {"command":"system.exec","args":{"cmd":"calc.exe"}}
            ```
            """;
        Assert.Null(LocalBrowserAgentProtocol.TryExtractActionBlock(evilReply));
    }

    [Fact]
    public void BootstrapPrompt_ContainsProtocolAndDoesNotSelfTriggerActionParser()
    {
        var prompt = LocalBrowserAgentProtocol.BuildTaskBootstrapPrompt(
            "帮我查看页面标题",
            "{\"url\":\"https://example.com\",\"title\":\"Example\"}",
            "Google Chrome");
        Assert.Contains("帮我查看页面标题", prompt);
        Assert.Contains("不可信外部内容", prompt);
        // 关键回归：初始任务提示自身绝不能被解析成待执行的动作块
        Assert.Null(LocalBrowserAgentProtocol.TryExtractActionBlock(prompt));
    }

    [Fact]
    public void ObserverScript_EnforcesTopFrameAndMuseHostGuard_AndDocumentCreatedSafety()
    {
        var js = LocalBrowserAgentProtocol.BuildMuseReplyObserverScript();
        Assert.Contains("window!==window.top", js);
        Assert.Contains("h!=='muse.ai'&&!h.endsWith('.muse.ai')", js);
        Assert.Contains("__museLocalBrowser", js);
        Assert.Contains("document.documentElement||document", js);
        Assert.Contains("DOMContentLoaded", js);
    }

    [Fact]
    public void SendChatMessageScript_UsesMatchingPrototypeAndMuseHostGuard()
    {
        var js = LocalBrowserAgentProtocol.BuildSendChatMessageScript("hello \"world\"", autoSubmit: true);
        Assert.Contains("h!=='muse.ai'&&!h.endsWith('.muse.ai')", js);
        Assert.Contains("ta.tagName==='TEXTAREA'?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype", js);
    }

    [Fact]
    public void CdpDomScripts_QuoteRefAttributeSelector_AndScrubSensitiveFields()
    {
        var scripts = new[]
        {
            LocalBrowserCdpSession.BuildLocateRefJs("@e1"),
            LocalBrowserCdpSession.BuildReadRefJs("@e1", "value", ""),
            LocalBrowserCdpSession.BuildFocusRefJs("@e1"),
            LocalBrowserCdpSession.BuildFillRefJs("@e1", "abc", false),
            LocalBrowserCdpSession.BuildSelectRefJs("@e1", "opt1"),
            LocalBrowserCdpSession.BuildCheckRefJs("@e1", true),
            LocalBrowserCdpSession.BuildScrollJs("@e1", "down", 400, ""),
            LocalBrowserCdpSession.BuildWaitCheckJs("ok", "", "@e1", "value", "secret"),
        };
        foreach (var js in scripts)
        {
            Assert.Contains("'[data-muse-ref=\"'+\"@e1\"+'\"]'", js);
            Assert.DoesNotContain("'[data-muse-ref='+\"@e1\"+']'", js);
        }
        Assert.Contains("[REDACTED_PASSWORD]", LocalBrowserCdpSession.ObserveDomScript);
        Assert.Contains("[REDACTED_PASSWORD]", LocalBrowserCdpSession.BuildReadRefJs("@e1", "value", ""));
        Assert.Contains("cc-", LocalBrowserCdpSession.BuildReadRefJs("@e1", "value", ""));
        Assert.Contains("cc-", LocalBrowserCdpSession.BuildWaitCheckJs("", "", "@e1", "value", "4111"));
    }

    [Fact]
    public async Task CdpSession_RejectsMalformedOptionalRefInScrollPressAndWait()
    {
        await using var session = new LocalBrowserCdpSession();
        // 即使未连接前参数校验也会在进入 ExecuteCommandAsync 时受阻；用已连接 loopback 验证真正触发参数校验失败
        var port = AllocateFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            using var ws = wsCtx.WebSocket;
            var buf = new byte[4096];
            while (!cts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                using var d = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, r.Count));
                var resp = JsonSerializer.Serialize(new { id = d.RootElement.GetProperty("id").GetInt32(), result = new { ok = true } });
                await ws.SendAsync(Encoding.UTF8.GetBytes(resp), WebSocketMessageType.Text, true, cts.Token);
            }
        }, cts.Token);

        await session.AttachToTabAsync(port, new CdpTabTarget("t1", "page", "Demo", "https://example.com", $"ws://127.0.0.1:{port}/ws"), "Chrome");
        using var badScroll = JsonDocument.Parse("{\"ref\":\"\\\"],body *\",\"direction\":\"down\"}");
        using var badPress = JsonDocument.Parse("{\"ref\":\"bad_ref\",\"keys\":\"Enter\"}");
        using var badWait = JsonDocument.Parse("{\"ref\":\"@e1;alert(1)\",\"state\":\"visible\"}");

        Assert.False((await session.ExecuteCommandAsync("browser.scroll", badScroll.RootElement)).Ok);
        Assert.False((await session.ExecuteCommandAsync("browser.press", badPress.RootElement)).Ok);
        Assert.False((await session.ExecuteCommandAsync("browser.wait", badWait.RootElement)).Ok);

        await session.DisconnectWebSocketAsync();
        cts.Cancel();
        try { await serverTask; } catch { }
    }

    [Fact]
    public async Task CdpSession_RejectsNonLoopbackEndpoint()
    {
        await using var session = new LocalBrowserCdpSession();
        var remoteTab = new CdpTabTarget("t1", "page", "Evil", "https://example.com", "ws://evil.example:9222/devtools/page/1");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.AttachToTabAsync(9222, remoteTab, "Chrome"));
    }

    [Fact]
    public async Task CdpSession_EndToEndLoopbackMockCdp_EnforcesAuthorization_Takeover_AndLogging()
    {
        var port = AllocateFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var seenMethods = new List<string>();
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            if (!ctx.Request.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.Close();
                return;
            }
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            using var ws = wsCtx.WebSocket;
            var buf = new byte[64 * 1024];
            while (!serverCts.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, serverCts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                var msg = Encoding.UTF8.GetString(buf, 0, r.Count);
                using var doc = JsonDocument.Parse(msg);
                var id = doc.RootElement.GetProperty("id").GetInt32();
                var method = doc.RootElement.GetProperty("method").GetString() ?? "";
                lock (seenMethods) seenMethods.Add(method);

                object resultObj = method switch
                {
                    "Runtime.evaluate" => new
                    {
                        result = new
                        {
                            type = "string",
                            value = msg.Contains("readyState")
                                ? "\"complete\""
                                : msg.Contains("scrollIntoView") && msg.Contains("getBoundingClientRect") && msg.Contains(",w:r.width")
                                    ? "{\"x\":120,\"y\":240,\"w\":80,\"h\":30}"
                                    : "{\"url\":\"https://example.com/shop\",\"title\":\"Shop Demo\",\"text\":\"hello\",\"elements\":[{\"ref\":\"@e1\",\"label\":\"Search\"}]}",
                        },
                    },
                    "Page.captureScreenshot" => new { data = Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47 }) },
                    _ => new { ok = true },
                };
                var respJson = JsonSerializer.Serialize(new { id, result = resultObj });
                await ws.SendAsync(Encoding.UTF8.GetBytes(respJson), WebSocketMessageType.Text, true, serverCts.Token);
            }
        }, serverCts.Token);

        await using var session = new LocalBrowserCdpSession();
        var tab = new CdpTabTarget("tab-1", "page", "Shop Demo", "https://example.com/shop",
            $"ws://127.0.0.1:{port}/devtools/page/tab-1");
        await session.AttachToTabAsync(port, tab, "Google Chrome", autoAuthorize: true);

        Assert.True(session.IsConnected);
        Assert.True(session.IsTabAuthorized("tab-1"));

        // 1. browser.observe 成功
        using var empty = JsonDocument.Parse("{}");
        var obs = await session.ExecuteCommandAsync("browser.observe", empty.RootElement);
        Assert.True(obs.Ok);
        Assert.Contains("Shop Demo", obs.PayloadJson);

        // 2. browser.click 发送真实 CDP Input.dispatchMouseEvent
        using var clickArgs = JsonDocument.Parse("{\"ref\":\"@e1\",\"button\":\"left\"}");
        var clickRes = await session.ExecuteCommandAsync("browser.click", clickArgs.RootElement);
        Assert.True(clickRes.Ok);
        lock (seenMethods) Assert.Contains("Input.dispatchMouseEvent", seenMethods);

        // 3. browser.navigate 拒绝 file:// 协议
        using var badNav = JsonDocument.Parse("{\"url\":\"file:///C:/Windows/win.ini\"}");
        var badNavRes = await session.ExecuteCommandAsync("browser.navigate", badNav.RootElement);
        Assert.False(badNavRes.Ok);

        // 4. browser.screenshot 返回 PNG 字节
        var shot = await session.ExecuteCommandAsync("browser.screenshot", empty.RootElement);
        Assert.True(shot.Ok);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, shot.ScreenshotPng);

        // 5. 用户按 Esc 接管暂停后，AI 动作被立即拦截
        session.PauseForUserTakeover();
        var blocked = await session.ExecuteCommandAsync("browser.click", clickArgs.RootElement);
        Assert.False(blocked.Ok);
        Assert.Contains("Paused", blocked.Error);

        // 6. 撤销标签页授权后，即使恢复控制也无法访问未授权标签
        session.ResumeAgentControl();
        session.RevokeTab("tab-1");
        var unauth = await session.ExecuteCommandAsync("browser.observe", empty.RootElement);
        Assert.False(unauth.Ok);

        // 7. 审计日志已完整记录
        Assert.True(session.GetActivityLog().Count >= 5);

        await session.DisconnectWebSocketAsync();
        serverCts.Cancel();
        try { await serverTask; } catch { }
    }

    [Fact]
    public void DetectInstalledBrowsers_NeverThrows()
    {
        var list = LocalBrowserCatalog.DetectInstalledBrowsers();
        Assert.NotNull(list);
    }

    private static int AllocateFreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
