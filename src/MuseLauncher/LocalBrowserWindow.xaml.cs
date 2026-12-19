using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// Windows 端仿「Muse from Meta」本地浏览器接管窗口：
/// - 发现并连接/启动本机 Chrome / Edge / Brave / Vivaldi / Arc / Chromium（CDP 127.0.0.1 直连）；
/// - 授权标签页白名单隔离、密码字段自动脱敏、一键发送当前页上下文/截图给 Muse；
/// - AI 多步自主执行循环（默认已授权标签页全自动执行，支持随时按 Esc 或点「暂停/接管」瞬间中断）；
/// - 全程透明活动审计日志 + 20 项 browser.* 单步调试台。
/// </summary>
public partial class LocalBrowserWindow : Window
{
    public sealed class HostBridge
    {
        public required Func<Account?> GetCurrentAccount { get; init; }
        public required Func<AccountWebHost?> GetActiveWebHost { get; init; }
        public required Action<string> Toast { get; init; }
    }

    private const int MaxAutoStepsPerTask = 20;

    private readonly HostBridge bridge;
    private readonly ThemePalette palette;
    private readonly LocalBrowserCdpSession cdp = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<LocalBrowserInfo> browsers = new();
    private readonly List<CdpTabTarget> currentTabs = new();

    private BrowserApprovalMode approvalMode = BrowserApprovalMode.ConfirmWrites;
    private int currentPort = 0;
    private long connectedAccountId = -1;
    private string connectedBrowserVersion = "";
    private bool agentLoopEnabled = false;
    private bool actionExecuting;
    private int autoStepCount;
    private BrowserActionRequest? pendingApprovalRequest;
    private long pendingApprovalAccountId = -1;
    private AccountWebHost? observedHost;
    private CancellationTokenSource? inFlightActionCts;
    private bool closed;

    public LocalBrowserWindow(HostBridge bridge, ThemePalette palette)
    {
        InitializeComponent();
        this.bridge = bridge;
        this.palette = palette;

        ApplyTheme();
        LoadDetectedBrowsers(null);
        PopulateApprovalModes();
        PopulateDebugCommands();
        SelectTab(0);

        cdp.ActivityLogged += entry =>
        {
            if (closed) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (closed) return;
                AppendAuditEntryVisual(entry);
                TabAudit.Content = $"📋 活动审计日志 ({cdp.GetActivityLog().Count})";
            });
        };

        Loaded += async (_, _) =>
        {
            try
            {
                await TryAutoConnectSilentAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!closed) TvFooter.Text = "探测本地浏览器异常：" + ex.Message;
            }
        };

        Closed += (_, _) =>
        {
            closed = true;
            CancelInFlightAction();
            _ = SyncObserverToActiveHostAsync(enabled: false);
            // 仅取消 CTS 而不立即同步 Dispose，避免关闭瞬间仍在退出的 async void 回调访问 lifetime.Token 抛 ObjectDisposedException
            try { lifetime.Cancel(); } catch { }
            var sessionToDispose = cdp;
            _ = Task.Run(() => { try { sessionToDispose.Dispose(); } catch { } });
        };
    }

    public void SyncActiveAccountHeader()
    {
        if (closed) return;
        var acct = bridge.GetCurrentAccount();
        var nextId = acct?.Id ?? -1;
        TvSubtitle.Text = acct != null
            ? $"当前协同账号：{acct.Name} · 仿 Muse from Meta 插件（密码自动脱敏 · 仅操作已授权标签页）"
            : "仿 Muse from Meta 插件：通过 CDP 操作本机 Chrome / Edge / Brave（自动密码脱敏 · 授权标签隔离）";

        // 严格跨号隔离：切号后立即取消原账号在途动作、清空旧审批横幅、断开并收回原账号 CDP 标签页绑定
        if ((connectedAccountId > 0 && connectedAccountId != nextId)
            || (pendingApprovalAccountId > 0 && pendingApprovalAccountId != nextId))
        {
            ResetSessionForAccountBoundary("已切换账号，为防跨号串用已自动断开原账号本地浏览器连接，请按需重新连接。");
            return;
        }
        _ = SyncObserverToActiveHostAsync(enabled: agentLoopEnabled && !cdp.IsPausedByUser && cdp.IsConnected);
    }

    /// <summary>账号修改代理或被删除时，由主窗口通知立即断开该账号绑定的本地浏览器会话。</summary>
    public void OnAccountInvalidated(long accountId)
    {
        if (closed) return;
        if (connectedAccountId == accountId || pendingApprovalAccountId == accountId)
        {
            ResetSessionForAccountBoundary("当前账号配置已更新或已删除，已断开原本地浏览器会话。");
        }
    }

    private void ResetSessionForAccountBoundary(string footerMessage)
    {
        CancelInFlightAction();
        ClearApprovalPrompt();
        agentLoopEnabled = false;
        CbAgentLoop.IsChecked = false;
        currentPort = 0;
        connectedAccountId = -1;
        connectedBrowserVersion = "";
        currentTabs.Clear();
        foreach (var tid in cdp.GetAuthorizedTabIds())
            cdp.RevokeTab(tid);
        cdp.ClearActivityLog();
        AuditListPanel.Children.Clear();
        TabAudit.Content = "📋 活动审计日志 (0)";
        _ = cdp.DisconnectWebSocketAsync();
        _ = SyncObserverToActiveHostAsync(enabled: false);
        RenderTabsList();
        UpdateConnectionBadge();
        TvFooter.Text = footerMessage;
    }

    private static bool IsPortOwnedByOtherAccount(int port, long currentAcctId)
        => LocalBrowserCatalog.TryGetManagedBrowserAccountId(port, out var ownerId)
           && ownerId > 0
           && ownerId != currentAcctId;

    /// <summary>接收来自主窗口 muse.ai WebView2 的助手动作提议（由 LocalBrowserAgentProtocol 观察器触发）。</summary>
    public void HandleMuseActionProposal(long accountId, string rawActionJson)
    {
        if (closed || !agentLoopEnabled) return;
        var currentAcct = bridge.GetCurrentAccount();
        if (currentAcct == null || currentAcct.Id != accountId) return;

        var parsed = LocalBrowserAgentProtocol.TryParseActionJson(rawActionJson);
        if (parsed == null) return;

        Dispatcher.BeginInvoke(async () =>
        {
            if (closed || !agentLoopEnabled) return;
            // 派发至 UI 线程后再次核验当前活跃账号与本地浏览器归属，防止单帧切号弹出旧账号审批横幅
            if (bridge.GetCurrentAccount()?.Id != accountId || currentPort <= 0 || connectedAccountId != accountId) return;

            if (parsed.Done && string.IsNullOrEmpty(parsed.Command))
            {
                TvFooter.Text = string.IsNullOrWhiteSpace(parsed.FinalSummary)
                    ? "Muse 已报告本地浏览器任务完成"
                    : ("Muse 已完成任务：" + parsed.FinalSummary);
                bridge.Toast(TvFooter.Text);
                return;
            }

            if (cdp.IsPausedByUser)
            {
                TvFooter.Text = $"已拦截 AI 动作（用户接管中）：{LocalBrowserAgentProtocol.DescribeAction(parsed)}";
                return;
            }

            if (!cdp.IsConnected)
            {
                TvFooter.Text = "收到 Muse 浏览器指令，但尚未连接本地浏览器";
                return;
            }

            if (autoStepCount >= MaxAutoStepsPerTask)
            {
                cdp.PauseForUserTakeover();
                UpdateConnectionBadge();
                TvFooter.Text = $"已达到单次任务自动上限（{MaxAutoStepsPerTask} 步），已自动暂停并交回用户控制";
                bridge.Toast(TvFooter.Text);
                return;
            }

            if (LocalBrowserAgentProtocol.RequiresConfirmation(parsed.Command, approvalMode))
            {
                ShowApprovalPrompt(parsed, accountId);
                return;
            }

            await ExecuteAndFeedbackToMuseAsync(parsed, accountId);
        });
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        Foreground = palette.Foreground;
        Resources["LbComboPopupBg"] = palette.CardBg;
        Resources["LbComboHoverBg"] = palette.RowActiveBg;
        Resources["LbComboText"] = palette.Foreground;

        TvTitle.Foreground = palette.Foreground;
        TvSubtitle.Foreground = palette.MutedText;
        TvFooter.Foreground = palette.MutedText;
        LblPort.Foreground = palette.MutedText;
        LblTabsTitle.Foreground = palette.Foreground;
        LblAgentSection.Foreground = palette.Foreground;
        LblApprovalMode.Foreground = palette.MutedText;
        LblDebugHint.Foreground = palette.MutedText;
        LblAuditTitle.Foreground = palette.Foreground;
        TvStepCounter.Foreground = palette.MutedText;
        CbAgentLoop.Foreground = palette.SecondaryText;

        foreach (var card in new[] { CardConnect, CardTabs, CardAgent, PaneDebug, PaneAudit })
        {
            card.Background = palette.CardBg;
            card.BorderBrush = palette.BorderBrush;
        }
        foreach (var tb in new[] { EtPort, EtTaskGoal, EtDebugArgs, EtDebugOutput })
        {
            tb.Background = palette.InputBg;
            tb.Foreground = palette.Foreground;
            tb.CaretBrush = palette.Foreground;
            tb.BorderBrush = palette.BorderBrush;
        }
        foreach (var cb in new[] { BrowserCombo, ApprovalModeCombo, DebugCmdCombo })
        {
            cb.Background = palette.InputBg;
            cb.Foreground = palette.Foreground;
            cb.BorderBrush = palette.BorderBrush;
        }
        foreach (var btn in new[]
                 {
                     BtnLaunch, BtnPickExe, BtnNewTab, BtnRefreshTabs,
                     BtnSendContext, BtnSendShot, BtnPreviewObs,
                     BtnSendAuditToMuse, BtnCopyAudit, BtnClearAudit
                 })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        StatusPill.Background = palette.SurfaceBg;
        UpdateConnectionBadge();
    }

    private void LoadDetectedBrowsers(string? customExe)
    {
        browsers.Clear();
        browsers.AddRange(LocalBrowserCatalog.DetectInstalledBrowsers(customExe));
        if (browsers.Count == 0)
            browsers.Add(new LocalBrowserInfo("none", "未自动检测到 Chrome/Edge（请点右侧「选 .exe」）", ""));
        BrowserCombo.ItemsSource = null;
        BrowserCombo.ItemsSource = browsers;
        BrowserCombo.SelectedIndex = 0;
    }

    private void PopulateApprovalModes()
    {
        ApprovalModeCombo.ItemsSource = new[]
        {
            "读自动 · 点击/输入/跳转/截图需确认（默认）",
            "每一步均需人工确认",
            "已授权标签全自动执行（慎用）",
        };
        ApprovalModeCombo.SelectedIndex = 0;
        approvalMode = BrowserApprovalMode.ConfirmWrites;
    }

    private void PopulateDebugCommands()
    {
        DebugCmdCombo.ItemsSource = LocalBrowserAgentProtocol.SupportedCommands.OrderBy(c => c).ToArray();
        DebugCmdCombo.SelectedItem = "browser.observe";
    }

    private void SelectTab(int idx)
    {
        var tabs = new[] { TabControl, TabDebug, TabAudit };
        var panes = new UIElement[] { PaneControl, PaneDebug, PaneAudit };
        for (var i = 0; i < tabs.Length; i++)
        {
            var sel = i == idx;
            panes[i].Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
            tabs[i].Background = sel ? palette.Accent : palette.ButtonBg;
            tabs[i].Foreground = sel ? Brushes.White : palette.SecondaryText;
        }
    }

    private void OnTabControlClick(object sender, RoutedEventArgs e) => SelectTab(0);
    private void OnTabDebugClick(object sender, RoutedEventArgs e) => SelectTab(1);
    private void OnTabAuditClick(object sender, RoutedEventArgs e) => SelectTab(2);

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !cdp.IsPausedByUser && (cdp.IsConnected || pendingApprovalRequest != null || actionExecuting))
        {
            cdp.PauseForUserTakeover();
            CancelInFlightAction();
            ClearApprovalPrompt();
            UpdateConnectionBadge();
            _ = SyncObserverToActiveHostAsync(enabled: false);
            TvFooter.Text = "已按 Esc 紧急暂停 AI 操作，控制权已交回用户！点击右上角「恢复 AI 控制」可继续。";
            bridge.Toast("已按 Esc 紧急接管本地浏览器");
            e.Handled = true;
        }
    }

    private void OnToggleTakeoverClick(object sender, RoutedEventArgs e)
    {
        if (cdp.IsPausedByUser)
        {
            cdp.ResumeAgentControl();
            _ = SyncObserverToActiveHostAsync(enabled: agentLoopEnabled && cdp.IsConnected);
            TvFooter.Text = "已恢复 AI 控制（仅限已勾选「授权」的标签页；随时按 Esc 可再次接管）。";
        }
        else
        {
            cdp.PauseForUserTakeover();
            CancelInFlightAction();
            ClearApprovalPrompt();
            _ = SyncObserverToActiveHostAsync(enabled: false);
            TvFooter.Text = "用户已接管本地浏览器，所有 AI 自动动作均已暂停。";
        }
        UpdateConnectionBadge();
    }

    private void CancelInFlightAction()
    {
        var cts = Interlocked.Exchange(ref inFlightActionCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private void UpdateConnectionBadge()
    {
        if (cdp.IsPausedByUser)
        {
            TvConnBadge.Text = "⏸ 用户已接管（已暂停）";
            TvConnBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            BtnTakeover.Content = "▶ 恢复 AI 控制";
            BtnTakeover.Background = new SolidColorBrush(Color.FromRgb(0x22, 0xA8, 0x49));
            return;
        }

        BtnTakeover.Content = "⏸ 暂停/接管 (Esc)";
        BtnTakeover.Background = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
        if (cdp.IsConnected)
        {
            var modeTag = approvalMode == BrowserApprovalMode.AutoAuthorizedTabs ? "全自动" : "需审批";
            TvConnBadge.Text = $"● 已连接 :{currentPort} · {modeTag}";
            TvConnBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        }
        else
        {
            TvConnBadge.Text = "○ 未连接本地浏览器";
            TvConnBadge.Foreground = palette.MutedText;
        }
    }

    private int ParsePortOrDefault()
        => int.TryParse(EtPort.Text.Trim(), out var p) && p is > 0 and <= 65535 ? p : LocalBrowserCatalog.DefaultDebugPort;

    private async Task TryAutoConnectSilentAsync()
    {
        var ep = await LocalBrowserCatalog.AutoDiscoverEndpointAsync(ParsePortOrDefault(), lifetime.Token);
        if (ep == null || closed) return;
        var curAcctId = bridge.GetCurrentAccount()?.Id ?? -1;
        if (IsPortOwnedByOtherAccount(ep.Port, curAcctId)) return;
        EtPort.Text = ep.Port.ToString();
        // 仅静默发现并列出标签页，绝不自动授权或自动开启 AI 接管监听
        await ConnectEndpointAsync(ep, autoAttachFirstTab: false, autoAuthorizeFirstTab: false);
    }

    private async void OnAttachClick(object sender, RoutedEventArgs e)
    {
        BtnAttach.IsEnabled = false;
        TvFooter.Text = "正在扫描本机浏览器 CDP 调试端口…";
        try
        {
            var curAcctId = bridge.GetCurrentAccount()?.Id ?? -1;
            var port = ParsePortOrDefault();
            var ep = await LocalBrowserCatalog.ProbeEndpointAsync(port, lifetime.Token)
                ?? await LocalBrowserCatalog.AutoDiscoverEndpointAsync(port, lifetime.Token);
            if (ep == null)
            {
                TvFooter.Text = $"未在端口 {port} 检测到可调试浏览器。请点击「启动浏览器」一键开启，或用 --remote-debugging-port={port} 启动现有 Chrome/Edge。";
                return;
            }
            if (IsPortOwnedByOtherAccount(ep.Port, curAcctId))
            {
                TvFooter.Text = $"端口 {ep.Port} 归属其他账号的隔离本地浏览器，为防账号串号与代理绕过已拒绝连接。请更换端口后为当前账号单独启动浏览器。";
                return;
            }
            EtPort.Text = ep.Port.ToString();
            // 连接已有浏览器会话时默认不自动授权任何标签，由用户显式勾选「授权」
            await ConnectEndpointAsync(ep, autoAttachFirstTab: true, autoAuthorizeFirstTab: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TvFooter.Text = "连接失败：" + ex.Message;
        }
        finally
        {
            if (!closed) BtnAttach.IsEnabled = true;
        }
    }

    private async void OnLaunchBrowserClick(object sender, RoutedEventArgs e)
    {
        if (BrowserCombo.SelectedItem is not LocalBrowserInfo info || string.IsNullOrEmpty(info.ExecutablePath))
        {
            TvFooter.Text = "请先选择已安装的本地浏览器或点「选 .exe」指定路径";
            return;
        }
        var acct = bridge.GetCurrentAccount();
        if (acct == null)
        {
            TvFooter.Text = "请先在主窗口选择一个账号";
            return;
        }
        if (acct.ForceProxy && string.IsNullOrWhiteSpace(acct.Proxy))
        {
            TvFooter.Text = "当前账号已开启「强制代理」但未配置代理，已阻止启动本地浏览器直连。";
            return;
        }
        var originAcctId = acct.Id;
        BtnLaunch.IsEnabled = false;
        var port = ParsePortOrDefault();
        TvFooter.Text = $"正在启动 {info.Label}（调试端口 {port} · 按账号隔离目录与代理）…";
        try
        {
            var ep = await LocalBrowserCatalog.LaunchDebuggableBrowserAsync(
                info,
                port,
                "https://www.google.com/",
                lifetime.Token,
                accountId: originAcctId,
                accountProxy: acct.Proxy,
                forceProxy: acct.ForceProxy,
                blockWebRtc: true);
            // 启动等待期间若用户已切换主窗口账号，绝不将原账号的浏览器绑定到新账号
            if (closed || (bridge.GetCurrentAccount()?.Id ?? -1) != originAcctId)
            {
                if (!closed) TvFooter.Text = "启动期间主窗口已切换账号，未将原账号浏览器绑定到当前账号。";
                return;
            }
            await ConnectEndpointAsync(ep, autoAttachFirstTab: true, autoAuthorizeFirstTab: true);
            TvFooter.Text = $"已启动并连接 {info.Label}（端口 {ep.Port}）。已启用账号独立 Profile 与代理/WebRTC 隔离。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TvFooter.Text = "启动本地浏览器失败：" + ex.Message;
        }
        finally
        {
            if (!closed) BtnLaunch.IsEnabled = true;
        }
    }

    private void OnPickCustomBrowserClick(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "选择本机 Chromium 内核浏览器可执行文件（chrome.exe / msedge.exe / brave.exe 等）",
            Filter = "浏览器程序 (*.exe)|*.exe",
            CheckFileExists = true,
        };
        if (ofd.ShowDialog(this) != true) return;
        LoadDetectedBrowsers(ofd.FileName);
        TvFooter.Text = "已选择自定义浏览器：" + ofd.FileName;
    }

    private async Task ConnectEndpointAsync(CdpBrowserEndpoint ep, bool autoAttachFirstTab, bool autoAuthorizeFirstTab)
    {
        var acctId = bridge.GetCurrentAccount()?.Id ?? -1;
        if (IsPortOwnedByOtherAccount(ep.Port, acctId))
            throw new UnauthorizedAccessException($"端口 {ep.Port} 归属其他账号的隔离本地浏览器，已拒绝连接。");

        // 切换到不同调试端口前先断开旧端口的 CDP WebSocket 并清空旧标签页授权，防止跨端口残留连接
        if (currentPort > 0 && currentPort != ep.Port)
        {
            foreach (var tid in cdp.GetAuthorizedTabIds())
                cdp.RevokeTab(tid);
            await cdp.DisconnectWebSocketAsync();
        }

        currentPort = ep.Port;
        connectedAccountId = acctId;
        connectedBrowserVersion = string.IsNullOrWhiteSpace(ep.BrowserVersion) ? "Chromium" : ep.BrowserVersion;
        await RefreshTabsAsync(autoAttachFirstTab, autoAuthorizeFirstTab);
        await SyncObserverToActiveHostAsync(enabled: agentLoopEnabled && !cdp.IsPausedByUser && cdp.IsConnected);
        UpdateConnectionBadge();
    }

    private async void OnRefreshTabsClick(object sender, RoutedEventArgs e)
    {
        if (currentPort <= 0)
        {
            OnAttachClick(sender, e);
            return;
        }
        await RefreshTabsAsync(autoAttachFirstTab: false, autoAuthorizeFirstTab: false);
    }

    private async Task RefreshTabsAsync(bool autoAttachFirstTab, bool autoAuthorizeFirstTab = false)
    {
        try
        {
            var tabs = await LocalBrowserCatalog.ListPageTabsAsync(currentPort, lifetime.Token);
            currentTabs.Clear();
            currentTabs.AddRange(tabs);

            if (autoAttachFirstTab && currentTabs.Count > 0 && !cdp.IsConnected)
            {
                // 仅允许自动附着合法公网 http(s) 标签，绝不兜底附着 chrome:// 或 file:// 敏感页
                var preferred = currentTabs.FirstOrDefault(t =>
                    LocalBrowserAgentProtocol.ValidateNavigationUrl(t.Url) != null);
                if (preferred != null)
                {
                    await cdp.AttachToTabAsync(
                        currentPort, preferred, connectedBrowserVersion,
                        autoAuthorize: autoAuthorizeFirstTab, lifetime.Token);
                }
            }

            RenderTabsList();
            UpdateConnectionBadge();
            TvFooter.Text = currentTabs.Count > 0
                ? $"已连接 {connectedBrowserVersion}（端口 {currentPort}），共 {currentTabs.Count} 个标签页，已授权 {cdp.GetAuthorizedTabIds().Count} 个。"
                : $"已连接 {connectedBrowserVersion}，当前无打开的网页标签，可点击「+ 新建授权标签」。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TvFooter.Text = "刷新标签页失败：" + ex.Message;
        }
    }

    private void RenderTabsList()
    {
        TabsListPanel.Children.Clear();
        if (currentTabs.Count == 0)
        {
            TabsListPanel.Children.Add(new TextBlock
            {
                Text = "尚未连接到本地浏览器标签页。请先点击上方「连接已开」或「启动浏览器」。",
                Foreground = palette.MutedText,
                FontSize = 12,
                Margin = new Thickness(4, 14, 4, 14),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var tab in currentTabs)
        {
            var isActive = string.Equals(cdp.ActiveTabId, tab.Id, StringComparison.Ordinal);
            var isAuth = cdp.IsTabAuthorized(tab.Id);

            var row = new Border
            {
                Background = isActive ? palette.RowActiveBg : palette.SurfaceBg,
                BorderBrush = isActive ? palette.Accent : palette.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 6),
            };
            var dock = new DockPanel { LastChildFill = true };

            var chk = new CheckBox
            {
                Content = "授权",
                IsChecked = isAuth,
                Foreground = isAuth ? palette.Accent : palette.SecondaryText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                ToolTip = "仅勾选授权的标签页允许 Muse 读取与操作",
            };
            chk.Checked += (_, _) =>
            {
                cdp.AuthorizeTab(tab.Id);
                RenderTabsList();
            };
            chk.Unchecked += (_, _) =>
            {
                cdp.RevokeTab(tab.Id);
                RenderTabsList();
            };
            DockPanel.SetDock(chk, Dock.Left);
            dock.Children.Add(chk);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(btns, Dock.Right);

            var btnTarget = MakeSmallRowBtn(isActive ? "● 当前目标" : "设为目标", isActive);
            btnTarget.Click += async (_, _) =>
            {
                var curAcctId = bridge.GetCurrentAccount()?.Id ?? -1;
                if (currentPort <= 0 || curAcctId <= 0 || connectedAccountId != curAcctId)
                {
                    TvFooter.Text = "请先为当前账号连接或启动本地浏览器";
                    return;
                }
                try
                {
                    await cdp.AttachToTabAsync(currentPort, tab, connectedBrowserVersion, autoAuthorize: true, lifetime.Token);
                    await LocalBrowserCatalog.ActivateTabAsync(currentPort, tab.Id, lifetime.Token);
                    RenderTabsList();
                    UpdateConnectionBadge();
                    TvFooter.Text = $"已切换并授权目标标签：{tab.Title}";
                }
                catch (Exception ex) { TvFooter.Text = "切换标签失败：" + ex.Message; }
            };
            btns.Children.Add(btnTarget);

            var btnClose = MakeSmallRowBtn("✕", false);
            btnClose.Margin = new Thickness(5, 0, 0, 0);
            btnClose.ToolTip = "关闭该标签页";
            btnClose.Click += async (_, _) =>
            {
                try
                {
                    if (string.Equals(cdp.ActiveTabId, tab.Id, StringComparison.Ordinal))
                        await cdp.DisconnectWebSocketAsync();
                    cdp.RevokeTab(tab.Id);
                    await LocalBrowserCatalog.CloseTabAsync(currentPort, tab.Id, lifetime.Token);
                    await RefreshTabsAsync(autoAttachFirstTab: false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!closed) TvFooter.Text = "关闭标签失败：" + ex.Message; }
            };
            btns.Children.Add(btnClose);
            dock.Children.Add(btns);

            var infoCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            infoCol.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(tab.Title) ? "(无标题)" : tab.Title,
                Foreground = palette.Foreground,
                FontSize = 12.5,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            infoCol.Children.Add(new TextBlock
            {
                Text = tab.Url,
                Foreground = palette.MutedText,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            dock.Children.Add(infoCol);

            row.Child = dock;
            TabsListPanel.Children.Add(row);
        }
    }

    private Button MakeSmallRowBtn(string text, bool accent) => new()
    {
        Content = text,
        Style = (Style)Resources["LbBtn"],
        Padding = new Thickness(8, 4, 8, 4),
        FontSize = 11,
        Background = accent ? palette.Accent : palette.ButtonBg,
        Foreground = accent ? Brushes.White : palette.Foreground,
    };

    private async void OnNewTabClick(object sender, RoutedEventArgs e)
    {
        var curAcctId = bridge.GetCurrentAccount()?.Id ?? -1;
        if (currentPort <= 0 || curAcctId <= 0 || connectedAccountId != curAcctId)
        {
            TvFooter.Text = "请先为当前账号连接或启动本地浏览器";
            return;
        }
        try
        {
            var created = await LocalBrowserCatalog.CreateTabAsync(currentPort, "https://www.google.com/", lifetime.Token);
            if (created == null) { TvFooter.Text = "创建新标签页失败"; return; }
            await LocalBrowserCatalog.ActivateTabAsync(currentPort, created.Id, lifetime.Token);
            await cdp.AttachToTabAsync(currentPort, created, connectedBrowserVersion, autoAuthorize: true, lifetime.Token);
            await RefreshTabsAsync(autoAttachFirstTab: false);
        }
        catch (Exception ex) { TvFooter.Text = "新建授权标签失败：" + ex.Message; }
    }

    private async void OnSendContextClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureReadyForMuse()) return;
        var originAcct = bridge.GetCurrentAccount();
        var targetHost = bridge.GetActiveWebHost();
        if (originAcct == null || targetHost == null || targetHost.IsDisposed) return;

        BtnSendContext.IsEnabled = false;
        TvFooter.Text = "正在抓取当前授权标签页脱敏上下文…";
        try
        {
            var obs = await cdp.ObservePageAsync(lifetime.Token);
            if (closed || bridge.GetCurrentAccount()?.Id != originAcct.Id || !ReferenceEquals(bridge.GetActiveWebHost(), targetHost) || targetHost.IsDisposed)
            {
                if (!closed) TvFooter.Text = "账号已切换，已取消发送页面上下文";
                return;
            }
            var msg = LocalBrowserAgentProtocol.BuildContextShareMessage(obs, connectedBrowserVersion, EtTaskGoal.Text.Trim());
            var res = await targetHost.SendMuseChatMessageAsync(msg, autoSubmit: false);
            TvFooter.Text = res == "inserted" || res == "sent"
                ? "已将当前页面脱敏上下文填入 Muse 输入框（密码字段已自动剔除）"
                : ("填入 Muse 输入框失败：" + res);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) TvFooter.Text = "抓取页面上下文失败：" + ex.Message; }
        finally { if (!closed) BtnSendContext.IsEnabled = true; }
    }

    private async void OnSendScreenshotClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureReadyForMuse()) return;
        var originAcct = bridge.GetCurrentAccount();
        var targetHost = bridge.GetActiveWebHost();
        if (originAcct == null || targetHost == null || targetHost.IsDisposed) return;

        BtnSendShot.IsEnabled = false;
        TvFooter.Text = "正在截取本地浏览器画面并发送至 Muse…";
        try
        {
            using var empty = JsonDocument.Parse("{}");
            var shotRes = await cdp.ExecuteCommandAsync("browser.screenshot", empty.RootElement, bypassPauseCheck: true, lifetime.Token);
            if (!shotRes.Ok || shotRes.ScreenshotPng == null || shotRes.ScreenshotPng.Length == 0)
            {
                TvFooter.Text = "截图失败：" + (shotRes.Error ?? "空图像");
                return;
            }
            var dir = Path.Combine(LocalBrowserCatalog.ProfilesRoot, "screenshots");
            Directory.CreateDirectory(dir);
            var pngPath = Path.Combine(dir, $"local_browser_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            await File.WriteAllBytesAsync(pngPath, shotRes.ScreenshotPng, lifetime.Token);
            PruneOldScreenshots(dir, keepMax: 30);

            if (closed || bridge.GetCurrentAccount()?.Id != originAcct.Id || !ReferenceEquals(bridge.GetActiveWebHost(), targetHost) || targetHost.IsDisposed)
            {
                if (!closed) TvFooter.Text = "账号已切换，已取消将截图发送到其他账号";
                return;
            }
            var feed = await targetHost.FeedFilesAsync(new[] { pngPath });
            TvFooter.Text = feed.Mode == SharedFeedMode.DirectInjected
                ? $"已将本地浏览器截图（{shotRes.ScreenshotPng.Length / 1024} KB）直接注入 Muse 聊天框"
                : feed.Mode == SharedFeedMode.ArmedChooserIntercept
                    ? "截图已就绪，点击 Muse 输入框「+」附件即可填入"
                    : ("截图注入失败：" + (feed.ErrorMessage ?? ""));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) TvFooter.Text = "截图发送失败：" + ex.Message; }
        finally { if (!closed) BtnSendShot.IsEnabled = true; }
    }

    private async void OnPreviewObserveClick(object sender, RoutedEventArgs e)
    {
        if (!cdp.IsConnected || !cdp.IsTabAuthorized(cdp.ActiveTabId))
        {
            TvFooter.Text = "请先连接并勾选授权一个标签页";
            return;
        }
        try
        {
            var obs = await cdp.ObservePageAsync(lifetime.Token);
            EtDebugOutput.Text = PrettyJson(obs);
            SelectTab(1);
            TvFooter.Text = "已预览当前标签页脱敏抓取结果（密码/银行卡字段已替换为 [REDACTED_PASSWORD]）";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) TvFooter.Text = "预览失败：" + ex.Message; }
    }

    private async void OnDelegateTaskClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureReadyForMuse()) return;
        var originAcct = bridge.GetCurrentAccount();
        var targetHost = bridge.GetActiveWebHost();
        if (originAcct == null || targetHost == null || targetHost.IsDisposed) return;

        var goal = EtTaskGoal.Text.Trim();
        if (string.IsNullOrEmpty(goal))
        {
            TvFooter.Text = "请先在任务框中输入你想让 Muse 在本地浏览器完成的指令";
            return;
        }

        BtnDelegateTask.IsEnabled = false;
        try
        {
            cdp.ResumeAgentControl();
            agentLoopEnabled = true;
            CbAgentLoop.IsChecked = true;
            autoStepCount = 0;
            TvStepCounter.Text = $"步数：0/{MaxAutoStepsPerTask}";
            ClearApprovalPrompt();
            UpdateConnectionBadge();

            var obs = await cdp.ObservePageAsync(lifetime.Token);
            if (closed || bridge.GetCurrentAccount()?.Id != originAcct.Id || !ReferenceEquals(bridge.GetActiveWebHost(), targetHost) || targetHost.IsDisposed)
            {
                if (!closed) TvFooter.Text = "账号已切换，已取消委派任务";
                return;
            }
            var prompt = LocalBrowserAgentProtocol.BuildTaskBootstrapPrompt(
                goal, obs, connectedBrowserVersion, MaxAutoStepsPerTask);

            // 通过 SyncObserverToActiveHostAsync 统一登记 observedHost，并显式重置当前会话基线（防旧对话步数卡死新对话）
            await SyncObserverToActiveHostAsync(enabled: true, resetBaseline: true);
            var sendStatus = await targetHost.SendMuseChatMessageAsync(prompt, autoSubmit: true);
            TvFooter.Text = sendStatus == "sent"
                ? "已委派任务给 Muse！Muse 输出下一步指令后将自动操作已授权标签页（按 Esc 随时紧急接管）。"
                : ("委派任务失败：" + sendStatus);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!closed) TvFooter.Text = "委派任务失败：" + ex.Message;
        }
        finally
        {
            if (!closed) BtnDelegateTask.IsEnabled = true;
        }
    }

    private void ShowApprovalPrompt(BrowserActionRequest req, long accountId)
    {
        pendingApprovalRequest = req;
        pendingApprovalAccountId = accountId;
        TvPendingTitle.Text = $"待批准 AI 动作：{req.Command}";
        TvPendingDetail.Text = LocalBrowserAgentProtocol.DescribeAction(req)
            + (string.IsNullOrWhiteSpace(req.Reason) ? "" : $"（理由：{req.Reason}）");
        ApprovalBanner.Visibility = Visibility.Visible;
        Activate();
    }

    private void ClearApprovalPrompt()
    {
        pendingApprovalRequest = null;
        pendingApprovalAccountId = -1;
        ApprovalBanner.Visibility = Visibility.Collapsed;
    }

    private async void OnApprovePendingClick(object sender, RoutedEventArgs e)
    {
        var req = pendingApprovalRequest;
        var acctId = pendingApprovalAccountId;
        ClearApprovalPrompt();
        if (req == null) return;
        await ExecuteAndFeedbackToMuseAsync(req, acctId);
    }

    private async void OnRejectPendingClick(object sender, RoutedEventArgs e)
    {
        var req = pendingApprovalRequest;
        var acctId = pendingApprovalAccountId;
        ClearApprovalPrompt();
        if (req == null) return;
        var cur = bridge.GetCurrentAccount();
        var host = bridge.GetActiveWebHost();
        if (host != null && cur != null && cur.Id == acctId && host.AccountId == acctId)
        {
            var denied = new BrowserActionResult(false, req.Command, "用户拒绝了本次操作", "{}", Error: "User rejected this action");
            var fb = LocalBrowserAgentProtocol.BuildObservationFeedbackMessage(denied, autoStepCount, MaxAutoStepsPerTask);
            await host.SendMuseChatMessageAsync(fb, autoSubmit: true);
        }
        TvFooter.Text = $"已拒绝 AI 动作：{req.Command}";
    }

    private async Task ExecuteAndFeedbackToMuseAsync(BrowserActionRequest req, long originAccountId)
    {
        if (actionExecuting || closed) return;
        // 在真正执行 CDP 动作前先强验账号归属与连接绑定，严防切号后点旧审批横幅或未绑定端口跨号操作
        var preAcct = bridge.GetCurrentAccount();
        var preHost = bridge.GetActiveWebHost();
        if (preAcct == null || preAcct.Id != originAccountId
            || currentPort <= 0
            || connectedAccountId != originAccountId
            || preHost == null || preHost.AccountId != originAccountId)
        {
            TvFooter.Text = "检测到账号已切换或未绑定当前账号本地浏览器，已拒绝执行指令。";
            return;
        }
        actionExecuting = true;
        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var prev = Interlocked.Exchange(ref inFlightActionCts, stepCts);
        if (prev != null) { try { prev.Cancel(); } catch { } }
        try
        {
            autoStepCount++;
            TvStepCounter.Text = $"步数：{autoStepCount}/{MaxAutoStepsPerTask}";
            TvFooter.Text = $"正在执行 AI 指令 #{autoStepCount}：{LocalBrowserAgentProtocol.DescribeAction(req)}…";

            var result = await cdp.ExecuteCommandAsync(req.Command, req.Args, bypassPauseCheck: false, stepCts.Token);
            EtDebugOutput.Text = PrettyJson(result.PayloadJson);
            if (req.Command is "browser.open" or "browser.close" or "browser.switch_tab" or "browser.click")
                await RefreshTabsAsync(autoAttachFirstTab: false);

            // 强验当前活跃账号与发起该动作的账号完全一致，严防切号期间把账号 A 的截图/观测发进账号 B 对话框
            var curAcct = bridge.GetCurrentAccount();
            var host = bridge.GetActiveWebHost();
            if (host != null && curAcct != null && curAcct.Id == originAccountId && host.AccountId == originAccountId
                && !cdp.IsPausedByUser && agentLoopEnabled && !stepCts.IsCancellationRequested)
            {
                if (result.ScreenshotPng is { Length: > 0 })
                {
                    var dir = Path.Combine(LocalBrowserCatalog.ProfilesRoot, "screenshots");
                    Directory.CreateDirectory(dir);
                    var pngPath = Path.Combine(dir, $"step_{autoStepCount}_{DateTime.Now:HHmmss}.png");
                    await File.WriteAllBytesAsync(pngPath, result.ScreenshotPng, stepCts.Token);
                    PruneOldScreenshots(dir, keepMax: 30);
                    await host.FeedFilesAsync(new[] { pngPath });
                }
                var feedback = LocalBrowserAgentProtocol.BuildObservationFeedbackMessage(result, autoStepCount, MaxAutoStepsPerTask);
                await host.SendMuseChatMessageAsync(feedback, autoSubmit: true);
            }
            else if (curAcct == null || curAcct.Id != originAccountId)
            {
                TvFooter.Text = "检测到账号已切换，已取消将旧账号浏览器截图/观测回传至新账号。";
                return;
            }
            TvFooter.Text = result.Ok
                ? $"已完成 #{autoStepCount}：{result.Summary}"
                : $"步骤 #{autoStepCount} 失败：{result.Error}";
        }
        catch (OperationCanceledException)
        {
            if (!closed)
                TvFooter.Text = cdp.IsPausedByUser
                    ? "已由用户中断当前 AI 动作，控制权已交回用户。"
                    : "AI 动作已取消。";
        }
        catch (Exception ex)
        {
            TvFooter.Text = "执行 AI 指令异常：" + ex.Message;
        }
        finally
        {
            Interlocked.CompareExchange(ref inFlightActionCts, null, stepCts);
            actionExecuting = false;
        }
    }

    private void OnApprovalModeChanged(object sender, SelectionChangedEventArgs e)
    {
        approvalMode = ApprovalModeCombo.SelectedIndex switch
        {
            1 => BrowserApprovalMode.ConfirmAll,
            2 => BrowserApprovalMode.AutoAuthorizedTabs,
            _ => BrowserApprovalMode.ConfirmWrites,
        };
        UpdateConnectionBadge();
    }

    private void OnAgentLoopToggled(object sender, RoutedEventArgs e)
    {
        agentLoopEnabled = CbAgentLoop.IsChecked == true;
        _ = SyncObserverToActiveHostAsync(enabled: agentLoopEnabled && !cdp.IsPausedByUser && cdp.IsConnected);
    }

    private async Task SyncObserverToActiveHostAsync(bool enabled, bool resetBaseline = false)
    {
        var host = bridge.GetActiveWebHost();
        if (observedHost != null && !ReferenceEquals(observedHost, host) && !observedHost.IsDisposed)
        {
            try { await observedHost.SetLocalBrowserObserverEnabledAsync(false); } catch { }
        }
        observedHost = enabled ? host : null;
        if (host != null && !host.IsDisposed)
            await host.SetLocalBrowserObserverEnabledAsync(enabled, cooldownMs: 0, resetBaseline: resetBaseline);
    }

    private static void PruneOldScreenshots(string dir, int keepMax)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.png")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(keepMax);
            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }

    private bool EnsureReadyForMuse()
    {
        var curAcct = bridge.GetCurrentAccount();
        if (currentPort <= 0 || curAcct == null || connectedAccountId != curAcct.Id
            || !cdp.IsConnected || !cdp.IsTabAuthorized(cdp.ActiveTabId))
        {
            TvFooter.Text = "请先为当前账号连接本地浏览器并勾选授权至少一个标签页";
            return false;
        }
        var host = bridge.GetActiveWebHost();
        if (host == null || host.IsDisposed || !MuseUrlHelper.IsMusePage(host.CurrentUrl))
        {
            TvFooter.Text = "请确保主窗口当前已打开 muse.ai 对话页";
            return false;
        }
        return true;
    }

    // ------------------- 单步调试台 ------------------- //

    private void OnDebugCmdChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DebugCmdCombo.SelectedItem is not string cmd) return;
        EtDebugArgs.Text = cmd switch
        {
            "browser.navigate" or "browser.open" => "{\n  \"url\": \"https://www.google.com/\"\n}",
            "browser.click" => "{\n  \"ref\": \"@e1\",\n  \"button\": \"left\",\n  \"double\": false\n}",
            "browser.fill" => "{\n  \"ref\": \"@e1\",\n  \"text\": \"Muse\",\n  \"append\": false,\n  \"submit\": true\n}",
            "browser.read" => "{\n  \"ref\": \"@e1\",\n  \"read\": \"text\"\n}",
            "browser.select" => "{\n  \"ref\": \"@e1\",\n  \"value\": \"option1\"\n}",
            "browser.check" => "{\n  \"ref\": \"@e1\",\n  \"checked\": true\n}",
            "browser.press" => "{\n  \"ref\": \"@e1\",\n  \"keys\": \"Enter\"\n}",
            "browser.scroll" => "{\n  \"direction\": \"down\",\n  \"pixels\": 600\n}",
            "browser.wait" => "{\n  \"delay_ms\": 500,\n  \"timeout_ms\": 5000\n}",
            "browser.history" => "{\n  \"delta\": -1\n}",
            "browser.switch_tab" => "{\n  \"tab_id\": \"\"\n}",
            "browser.hover" or "browser.focus" => "{\n  \"ref\": \"@e1\"\n}",
            _ => "{}",
        };
    }

    private async void OnRunDebugCmdClick(object sender, RoutedEventArgs e)
    {
        if (DebugCmdCombo.SelectedItem is not string cmd) return;
        BtnRunDebugCmd.IsEnabled = false;
        try
        {
            var rawArgs = string.IsNullOrWhiteSpace(EtDebugArgs.Text) ? "{}" : EtDebugArgs.Text.Trim();
            using var doc = JsonDocument.Parse(rawArgs);
            var res = await cdp.ExecuteCommandAsync(cmd, doc.RootElement, bypassPauseCheck: true, lifetime.Token);
            EtDebugOutput.Text = $"ok={res.Ok}\nsummary={res.Summary}\n"
                + (string.IsNullOrEmpty(res.Error) ? "" : $"error={res.Error}\n")
                + "\n" + PrettyJson(res.PayloadJson);
            TvFooter.Text = res.Ok ? $"单步执行成功：{res.Summary}" : $"单步执行失败：{res.Error}";
            if (cmd is "browser.open" or "browser.close" or "browser.switch_tab")
                await RefreshTabsAsync(autoAttachFirstTab: false);
        }
        catch (Exception ex)
        {
            EtDebugOutput.Text = "参数或执行错误：\n" + ex.Message;
        }
        finally
        {
            if (!closed) BtnRunDebugCmd.IsEnabled = true;
        }
    }

    // ------------------- 透明活动审计日志 ------------------- //

    private void AppendAuditEntryVisual(BrowserActivityLogEntry entry)
    {
        var item = new Border
        {
            Background = palette.SurfaceBg,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 5),
        };
        var ts = entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
        var statusTxt = entry.Ok ? "OK" : "ERR";
        var tb = new TextBlock
        {
            Text = $"[{ts}] [{statusTxt}] {entry.Command} · {entry.TargetSummary}\n{entry.Url} — {entry.Detail}",
            Foreground = entry.Ok ? palette.Foreground : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        };
        item.Child = tb;
        AuditListPanel.Children.Insert(0, item);
        if (AuditListPanel.Children.Count > 200)
            AuditListPanel.Children.RemoveAt(AuditListPanel.Children.Count - 1);
    }

    private string FormatAuditLogText()
    {
        var sb = new StringBuilder();
        foreach (var e in cdp.GetActivityLog())
        {
            sb.AppendLine($"[{e.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}] [{(e.Ok ? "OK" : "ERR")}] {e.Command} | {e.Url} | {e.TargetSummary} | {e.Detail}");
        }
        return sb.ToString();
    }

    private void OnCopyAuditClick(object sender, RoutedEventArgs e)
    {
        var txt = FormatAuditLogText();
        if (string.IsNullOrEmpty(txt)) { TvFooter.Text = "暂无审计日志"; return; }
        Clipboard.SetText(txt);
        TvFooter.Text = "已复制全部活动审计日志到剪贴板";
    }

    private async void OnSendAuditToMuseClick(object sender, RoutedEventArgs e)
    {
        var txt = FormatAuditLogText();
        if (string.IsNullOrEmpty(txt)) { TvFooter.Text = "暂无审计日志"; return; }
        var host = bridge.GetActiveWebHost();
        if (host == null || !MuseUrlHelper.IsMusePage(host.CurrentUrl))
        {
            TvFooter.Text = "请先在主窗口打开 muse.ai 对话页";
            return;
        }
        var msg = "以下是我本次本地浏览器接管的透明活动日志，请帮我汇总访问过的 URL 和完成的操作：\n```\n" + txt + "\n```";
        var res = await host.SendMuseChatMessageAsync(msg, autoSubmit: false);
        TvFooter.Text = res == "inserted" || res == "sent" ? "已将活动审计日志填入 Muse 对话框" : ("发送失败：" + res);
    }

    private void OnClearAuditClick(object sender, RoutedEventArgs e)
    {
        cdp.ClearActivityLog();
        AuditListPanel.Children.Clear();
        TabAudit.Content = "📋 活动审计日志 (0)";
        TvFooter.Text = "已清空本地活动审计日志";
    }

    private static string PrettyJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
        catch { return raw; }
    }
}
