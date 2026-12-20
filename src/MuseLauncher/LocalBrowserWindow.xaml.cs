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
/// Windows 端本地浏览器高级管理与调试台（共享主窗口常驻 LocalBrowserCompanionService）：
/// - 关闭本窗口不会断开已连接的外部浏览器或取消已共享标签页；
/// - 支持扫描本机支持的 Chromium 浏览器、指定稳定会话目录、9222 快捷方式/命令行、22 项单步调试与透明审计日志；
/// - 所有授权/共享变更自动同步主窗口顶栏「旁聊 + 共享标签」伴侣条并热推至 Muse 原生 Noise browser.* 工具。
/// </summary>
public partial class LocalBrowserWindow : Window
{
    public sealed class HostBridge
    {
        public required LocalBrowserCompanionService Companion { get; init; }
        public required Func<Account?> GetCurrentAccount { get; init; }
        public required Func<long, Account?> FindAccountById { get; init; }
        public required Func<AccountWebHost?> GetActiveWebHost { get; init; }
        public required Func<long, int> GetAcceptedNativeBrowserToolCount { get; init; }
        public required Func<bool, bool, Task> SyncObserverToActiveHostAsync { get; init; }
        public required Action ResetFallbackStepCounter { get; init; }
        public required Action EmergencyTakeover { get; init; }
        public required Action ShowCompanionBar { get; init; }
        public required Action<string> Toast { get; init; }
    }

    private const int MaxAutoStepsPerTask = 20;

    private readonly HostBridge bridge;
    private readonly ThemePalette palette;
    private readonly LocalBrowserCompanionService companion;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<LocalBrowserInfo> browsers = new();

    private LocalBrowserConfig browserConfig = new();
    private bool initializingUi = true;
    private long scanGeneration;
    private bool connectBusy;
    private bool closed;

    private readonly Action onCompanionStateChanged;
    private readonly Action onCompanionTabsChanged;
    private readonly Action<BrowserActivityLogEntry> onCompanionActivityLogged;

    public LocalBrowserWindow(HostBridge bridge, ThemePalette palette)
    {
        InitializeComponent();
        this.bridge = bridge;
        this.palette = palette;
        companion = bridge.Companion;

        browserConfig = LocalBrowserConfigStore.Load();
        LocalBrowserCatalog.SetExtraProtectedProfileRoots(LocalBrowserConfigStore.CollectAllProtectedRoots(browserConfig));

        ApplyTheme();
        EtPort.Text = (companion.CurrentPort > 0 ? companion.CurrentPort : browserConfig.DebugPort).ToString();
        CbRestoreSession.IsChecked = browserConfig.RestoreLastSession;
        CbKeepAliveOnExit.IsChecked = browserConfig.KeepBrowserRunningOnExit;
        CbEndpointFullControl.IsChecked = companion.EndpointFullControl;
        BrowserCombo.ItemsSource = new[] { new LocalBrowserInfo("scanning", "正在扫描本机支持的 Chromium 浏览器…", "") };
        BrowserCombo.SelectedIndex = 0;
        PopulateApprovalModes();
        PopulateDebugCommands();
        CbAgentLoop.IsChecked = companion.AgentLoopEnabled;
        ApprovalBanner.Visibility = Visibility.Collapsed;
        SelectTab(0);
        initializingUi = false;
        RefreshProfileDirectoryDisplay();
        RenderExistingAuditEntries();
        RenderTabsList();
        UpdateConnectionBadge();

        onCompanionStateChanged = () =>
        {
            if (closed) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (closed) return;
                SyncControlsFromCompanion();
            });
        };
        onCompanionTabsChanged = () =>
        {
            if (closed) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (closed) return;
                RenderTabsList();
                UpdateConnectionBadge();
            });
        };
        onCompanionActivityLogged = entry =>
        {
            if (closed) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (closed) return;
                AppendAuditEntryVisual(entry);
                TabAudit.Content = $"📋 活动审计日志 ({companion.Cdp.GetActivityLog().Count})";
            });
        };

        companion.StateChanged += onCompanionStateChanged;
        companion.TabsChanged += onCompanionTabsChanged;
        companion.ActivityLogged += onCompanionActivityLogged;

        Loaded += async (_, _) =>
        {
            try
            {
                await LoadDetectedBrowsersAsync(
                    browserConfig.CustomExecutablePath,
                    browserConfig.SelectedExecutablePath,
                    showSummaryInFooter: false);
                if (!closed && !companion.HasAnyConnectedEndpoint)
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
            // 关闭管理窗口时绝不断开常驻 LocalBrowserCompanionService，仅解绑 UI 订阅并取消本窗口扫描任务
            closed = true;
            companion.StateChanged -= onCompanionStateChanged;
            companion.TabsChanged -= onCompanionTabsChanged;
            companion.ActivityLogged -= onCompanionActivityLogged;
            try { lifetime.Cancel(); } catch { }
        };
    }

    public void SyncActiveAccountHeader()
    {
        if (closed) return;
        var acct = bridge.GetCurrentAccount();
        TvSubtitle.Text = acct != null
            ? $"当前协同账号：{acct.Name} · 仿 Muse from Meta（关闭本窗口保持共享标签与原生 browser.* 在线）"
            : "仿 Muse from Meta：通过 CDP 操作本机 Chrome / Edge / Brave（原生 Noise 工具 + 密码自动脱敏）";
        RefreshProfileDirectoryDisplay();
        SyncControlsFromCompanion();
        RenderTabsList();
    }

    public void OnAccountInvalidated(long accountId)
    {
        if (closed) return;
        SyncControlsFromCompanion();
        RenderTabsList();
        TvFooter.Text = "当前账号配置已更新或已删除，已断开原本地浏览器会话。";
    }

    public void SetFooterStatus(string text)
    {
        if (closed) return;
        _ = Dispatcher.BeginInvoke(() => { if (!closed) TvFooter.Text = text; });
    }

    public void SetStepCounter(int step, int max)
    {
        if (closed) return;
        _ = Dispatcher.BeginInvoke(() => { if (!closed) TvStepCounter.Text = $"步数：{step}/{max}"; });
    }

    public void SetDebugOutputJson(string rawJson)
    {
        if (closed) return;
        _ = Dispatcher.BeginInvoke(() => { if (!closed) EtDebugOutput.Text = PrettyJson(rawJson); });
    }

    private void SyncControlsFromCompanion()
    {
        if (closed) return;
        var prevInit = initializingUi;
        initializingUi = true;
        try
        {
            var idx = companion.ApprovalMode switch
            {
                BrowserApprovalMode.ConfirmAll => 1,
                BrowserApprovalMode.AutoAuthorizedTabs => 2,
                _ => 0,
            };
            if (ApprovalModeCombo.SelectedIndex != idx)
                ApprovalModeCombo.SelectedIndex = idx;
            if (CbAgentLoop.IsChecked != companion.AgentLoopEnabled)
                CbAgentLoop.IsChecked = companion.AgentLoopEnabled;
            if (CbEndpointFullControl.IsChecked != companion.EndpointFullControl)
                CbEndpointFullControl.IsChecked = companion.EndpointFullControl;
            if (companion.CurrentPort > 0 && EtPort.Text != companion.CurrentPort.ToString())
                EtPort.Text = companion.CurrentPort.ToString();
        }
        finally
        {
            initializingUi = prevInit;
        }
        UpdateConnectionBadge();
    }

    private bool CanCurrentAccountAttachPort(int port, out string? blockReason)
    {
        var acct = bridge.GetCurrentAccount();
        if (acct == null)
        {
            blockReason = "请先在主窗口选择一个账号";
            return false;
        }
        return LocalBrowserCatalog.CanAttachAccountToPort(
            port, acct.Id, acct.Proxy, acct.ForceProxy, out blockReason);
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
        LblProfileDir.Foreground = palette.MutedText;
        LblTabsTitle.Foreground = palette.Foreground;
        LblAgentSection.Foreground = palette.Foreground;
        LblApprovalMode.Foreground = palette.MutedText;
        LblDebugHint.Foreground = palette.MutedText;
        LblAuditTitle.Foreground = palette.Foreground;
        TvStepCounter.Foreground = palette.MutedText;
        TvProfileStatus.Foreground = palette.MutedText;
        CbAgentLoop.Foreground = palette.SecondaryText;
        CbRestoreSession.Foreground = palette.SecondaryText;
        CbKeepAliveOnExit.Foreground = palette.SecondaryText;
        CbEndpointFullControl.Foreground = palette.SecondaryText;

        foreach (var card in new[] { CardConnect, CardTabs, CardAgent, PaneDebug, PaneAudit })
        {
            card.Background = palette.CardBg;
            card.BorderBrush = palette.BorderBrush;
        }
        foreach (var tb in new[] { EtPort, EtProfileDir, EtTaskGoal, EtDebugArgs, EtDebugOutput })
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
                     BtnRescan, BtnPickExe, BtnPickProfileRoot, BtnOpenProfileDir,
                     BtnResetProfileRoot, BtnCopyLaunchCmd, BtnCreateShortcut,
                     BtnNewTab, BtnRefreshTabs,
                     BtnSendContext, BtnSendShot, BtnPreviewObs,
                     BtnSendAuditToMuse, BtnCopyAudit, BtnClearAudit
                 })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        BtnLaunch.Background = new SolidColorBrush(Color.FromRgb(0x22, 0xA8, 0x49));
        BtnLaunch.Foreground = Brushes.White;
        StatusPill.Background = palette.SurfaceBg;
        UpdateConnectionBadge();
    }

    private async Task LoadDetectedBrowsersAsync(string? customExe, string? preferSelectedExe, bool showSummaryInFooter)
    {
        var myGen = ++scanGeneration;
        BtnRescan.IsEnabled = false;
        try
        {
            var foundList = await Task.Run(() => WindowsBrowserScanner.DetectAllSupportedBrowsers(customExe));
            if (closed || scanGeneration != myGen) return;

            var prevInit = initializingUi;
            initializingUi = true;
            try
            {
                browsers.Clear();
                browsers.AddRange(foundList);
                if (browsers.Count == 0)
                    browsers.Add(new LocalBrowserInfo("none", "未自动检测到支持的 Chromium 浏览器（请点右侧「选 .exe」）", ""));

                BrowserCombo.ItemsSource = null;
                BrowserCombo.ItemsSource = browsers;

                var targetIdx = 0;
                var wanted = !string.IsNullOrWhiteSpace(preferSelectedExe) ? preferSelectedExe.Trim() : "";
                if (!string.IsNullOrEmpty(wanted))
                {
                    var found = browsers.FindIndex(b =>
                        !string.IsNullOrEmpty(b.ExecutablePath)
                        && string.Equals(b.ExecutablePath, wanted, StringComparison.OrdinalIgnoreCase));
                    if (found >= 0) targetIdx = found;
                }
                BrowserCombo.SelectedIndex = targetIdx;
            }
            finally
            {
                initializingUi = prevInit;
            }
            RefreshProfileDirectoryDisplay();

            if (showSummaryInFooter)
            {
                var count = CountRealDetectedBrowsers();
                if (count > 0)
                {
                    var names = string.Join("、", browsers.Where(b => !string.IsNullOrEmpty(b.ExecutablePath)).Take(5).Select(b => b.Label));
                    TvFooter.Text = $"扫描完成，共发现 {count} 个支持 CDP 调试的本地浏览器：{names}" + (count > 5 ? " 等" : "");
                }
                else
                {
                    TvFooter.Text = "未在系统目录与注册表中发现支持的 Chromium 浏览器，可点「选 .exe」手动指定。";
                }
            }
        }
        finally
        {
            if (!closed && scanGeneration == myGen)
                BtnRescan.IsEnabled = true;
        }
    }

    private int CountRealDetectedBrowsers()
        => browsers.Count(b => !string.IsNullOrEmpty(b.ExecutablePath));

    private LocalBrowserInfo? GetSelectedValidBrowser()
        => BrowserCombo.SelectedItem is LocalBrowserInfo info && !string.IsNullOrEmpty(info.ExecutablePath)
            ? info
            : null;

    private string? ResolveCurrentProfileDirectory(bool migrateLegacyIfSafe = false)
    {
        var info = GetSelectedValidBrowser();
        if (info == null) return null;
        var acctId = bridge.GetCurrentAccount()?.Id ?? 0;
        return LocalBrowserCatalog.ResolveStableProfileDirectory(
            info.Kind,
            acctId,
            browserConfig.StableProfileRoot,
            info.ExecutablePath,
            legacyPortHint: ParsePortOrDefault(),
            migrateLegacyIfSafe: migrateLegacyIfSafe);
    }

    private bool IsLightSurface()
    {
        if (palette.CardBg is SolidColorBrush scb)
        {
            var c = scb.Color;
            return (0.299 * c.R) + (0.587 * c.G) + (0.114 * c.B) > 140;
        }
        return false;
    }

    private Brush ResolvePositiveStatusBrush()
        => IsLightSurface()
            ? new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D))
            : new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));

    private Brush ResolveWarningStatusBrush()
        => IsLightSurface()
            ? new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09))
            : new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));

    private Brush ResolveErrorStatusBrush()
        => IsLightSurface()
            ? new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C))
            : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));

    private void RefreshProfileDirectoryDisplay()
    {
        if (closed) return;
        var port = ParsePortOrDefault();
        BtnLaunch.Content = $"启动 {port}";

        var info = GetSelectedValidBrowser();
        var hasBrowser = info != null;
        BtnOpenProfileDir.IsEnabled = hasBrowser;
        BtnCopyLaunchCmd.IsEnabled = hasBrowser;
        BtnCreateShortcut.IsEnabled = hasBrowser;
        if (!connectBusy) BtnLaunch.IsEnabled = hasBrowser;

        BrowserCombo.ToolTip = hasBrowser
            ? $"{info!.Label}\n路径：{info.ExecutablePath}"
            : "请先扫描或通过「选 .exe」选择本机 Chromium 浏览器";

        var realCount = CountRealDetectedBrowsers();
        var dir = ResolveCurrentProfileDirectory();
        if (string.IsNullOrEmpty(dir))
        {
            EtProfileDir.Text = "（请先扫描或选择支持的本地 Chromium 浏览器）";
            EtProfileDir.ToolTip = null;
            TvProfileStatus.Text = realCount == 0 ? "○ 正在扫描或尚未选择浏览器" : $"○ 扫描到 {realCount} 个支持浏览器";
            TvProfileStatus.Foreground = palette.MutedText;
            return;
        }

        EtProfileDir.Text = dir;
        EtProfileDir.ToolTip = $"当前账号与该浏览器的稳定会话目录（user-data-dir）：\n{dir}\n更换调试端口不会丢失登录态与 Cookie。";

        var hasSession = LocalBrowserCatalog.HasSavedSession(dir);
        if (hasSession)
        {
            TvProfileStatus.Text = $"● 已有保存会话 · 扫描到 {realCount} 个支持浏览器";
            TvProfileStatus.Foreground = ResolvePositiveStatusBrush();
        }
        else
        {
            TvProfileStatus.Text = $"○ 首次启动将建稳定目录 · 扫描到 {realCount} 个支持浏览器";
            TvProfileStatus.Foreground = palette.MutedText;
        }
    }

    private void SaveBrowserConfig()
    {
        if (initializingUi) return;
        try
        {
            browserConfig.DebugPort = ParsePortOrDefault();
            browserConfig.RestoreLastSession = CbRestoreSession.IsChecked == true;
            browserConfig.KeepBrowserRunningOnExit = CbKeepAliveOnExit.IsChecked == true;
            browserConfig.EndpointFullControl = CbEndpointFullControl.IsChecked == true;
            var info = GetSelectedValidBrowser();
            if (info != null)
                browserConfig.SelectedExecutablePath = info.ExecutablePath;
            LocalBrowserConfigStore.Save(browserConfig);
            LocalBrowserCatalog.SetExtraProtectedProfileRoots(LocalBrowserConfigStore.CollectAllProtectedRoots(browserConfig));
        }
        catch { }
    }

    private void OnBrowserSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializingUi) return;
        SaveBrowserConfig();
        RefreshProfileDirectoryDisplay();
    }

    private void OnPortInputLostFocus(object sender, RoutedEventArgs e)
    {
        if (initializingUi) return;
        var port = ParsePortOrDefault();
        EtPort.Text = port.ToString();
        SaveBrowserConfig();
        RefreshProfileDirectoryDisplay();
    }

    private void OnPersistenceOptionChanged(object sender, RoutedEventArgs e)
    {
        if (initializingUi) return;
        companion.EndpointFullControl = CbEndpointFullControl.IsChecked == true;
        SaveBrowserConfig();
        LocalBrowserCatalog.UpdateKeepAliveForAll(browserConfig.KeepBrowserRunningOnExit);
    }

    private async void OnRescanBrowsersClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var prevExe = GetSelectedValidBrowser()?.ExecutablePath;
            TvFooter.Text = "正在后台扫描注册表与本地目录中支持的 Chromium 浏览器…";
            await LoadDetectedBrowsersAsync(browserConfig.CustomExecutablePath, prevExe, showSummaryInFooter: true);
        }
        catch (Exception ex)
        {
            if (!closed) TvFooter.Text = "扫描浏览器失败：" + ex.Message;
        }
    }

    private void OnPickProfileRootClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择外部浏览器稳定会话根目录（按浏览器与账号自动分子目录保存会话）",
        };
        var (_, curRoot, _) = LocalBrowserCatalog.ValidateStableProfileRoot(browserConfig.StableProfileRoot);
        if (!string.IsNullOrWhiteSpace(curRoot) && Directory.Exists(curRoot))
            dlg.InitialDirectory = curRoot;
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        var (ok, normalized, err) = LocalBrowserCatalog.ValidateStableProfileRoot(dlg.FolderName);
        if (!ok)
        {
            TvFooter.Text = "目录无效：" + (err ?? "请选择其他本地文件夹");
            return;
        }
        browserConfig.StableProfileRoot = normalized;
        SaveBrowserConfig();
        RefreshProfileDirectoryDisplay();
        TvFooter.Text = $"已指定稳定会话根目录：{normalized}（新旧自定义目录均已纳入 Muse 本地文件隐私保护）";
    }

    private void OnOpenProfileDirClick(object sender, RoutedEventArgs e)
    {
        var dir = ResolveCurrentProfileDirectory(migrateLegacyIfSafe: true);
        if (string.IsNullOrEmpty(dir))
        {
            TvFooter.Text = "请先选择一个支持的本地浏览器";
            return;
        }
        try
        {
            Directory.CreateDirectory(dir);
            RefreshProfileDirectoryDisplay();
            var explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = File.Exists(explorerExe) ? explorerExe : "explorer.exe",
                UseShellExecute = false,
            };
            psi.ArgumentList.Add(dir);
            System.Diagnostics.Process.Start(psi);
            TvFooter.Text = "已打开稳定会话目录：" + dir;
        }
        catch (Exception ex)
        {
            TvFooter.Text = "打开目录失败：" + ex.Message;
        }
    }

    private void OnResetProfileRootClick(object sender, RoutedEventArgs e)
    {
        browserConfig.StableProfileRoot = "";
        SaveBrowserConfig();
        RefreshProfileDirectoryDisplay();
        TvFooter.Text = "已恢复默认稳定会话目录：" + LocalBrowserCatalog.ProfilesRoot + "（旧自定义目录仍受隐私保护）";
    }

    private void OnCopyLaunchCmdClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var info = GetSelectedValidBrowser();
            if (info == null) { TvFooter.Text = "请先选择一个已安装的本地浏览器"; return; }
            var acct = bridge.GetCurrentAccount();
            if (acct == null) { TvFooter.Text = "请先在主窗口选择一个账号"; return; }
            if (!LocalBrowserCatalog.CanCreateStandaloneShortcut(acct.Proxy, acct.ForceProxy, out var directProxyArg, out var blockReason))
            {
                TvFooter.Text = blockReason ?? "当前账号代理策略不允许生成独立启动命令";
                return;
            }
            var port = ParsePortOrDefault();
            var dir = ResolveCurrentProfileDirectory();
            if (string.IsNullOrEmpty(dir)) { TvFooter.Text = "无法解析当前浏览器稳定会话目录"; return; }
            var args = LocalBrowserCatalog.BuildLaunchArguments(
                port, dir, browserConfig.RestoreLastSession, hasSavedSession: true,
                startUrl: null, proxyServerArg: directProxyArg, forceProxy: acct.ForceProxy, blockWebRtc: true);
            var cmd = LocalBrowserCatalog.FormatCommandLine(info.ExecutablePath, args);
            Clipboard.SetText(cmd);
            TvFooter.Text = $"已复制 {info.Label} 的端口 {port} 稳定会话启动命令到剪贴板";
            bridge.Toast($"已复制外部浏览器端口 {port} 启动命令");
        }
        catch (Exception ex) { TvFooter.Text = "复制启动命令失败：" + ex.Message; }
    }

    private void OnCreateShortcutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var info = GetSelectedValidBrowser();
            if (info == null) { TvFooter.Text = "请先选择一个已安装的本地浏览器"; return; }
            var acct = bridge.GetCurrentAccount();
            if (acct == null) { TvFooter.Text = "请先在主窗口选择一个账号"; return; }
            if (!LocalBrowserCatalog.CanCreateStandaloneShortcut(acct.Proxy, acct.ForceProxy, out var directProxyArg, out var blockReason))
            {
                TvFooter.Text = blockReason ?? "当前账号代理策略不允许生成独立桌面快捷方式";
                return;
            }
            var port = ParsePortOrDefault();
            if (LocalBrowserCatalog.TryGetPortOwnerAccountId(port, out var ownerId, out _)
                && ownerId > 0 && ownerId != acct.Id)
            {
                TvFooter.Text = $"端口 {port} 已归属其他账号，不能覆写其租约。请更换空闲调试端口（如 {Math.Min(65535, port + 1)}）后再创建快捷方式。";
                return;
            }
            var dir = ResolveCurrentProfileDirectory(migrateLegacyIfSafe: true);
            if (string.IsNullOrEmpty(dir)) { TvFooter.Text = "无法解析当前浏览器稳定会话目录"; return; }
            var lnk = DesktopShortcutHelper.CreateExternalBrowserShortcut(
                info, port, dir, acct.Id, acct.Name, browserConfig.RestoreLastSession,
                directProxyArg, forceProxy: acct.ForceProxy, blockWebRtc: true);
            LocalBrowserConfigStore.RecordPortLease(port, new BrowserPortLease
            {
                AccountId = acct.Id,
                LeaseToken = Guid.NewGuid().ToString("N"),
                ProfileDir = dir,
                BrowserKind = info.Kind,
                RawProxy = (acct.Proxy ?? "").Trim(),
                ForceProxy = acct.ForceProxy,
                ProcessId = 0,
                ProcessStartTimeUtcTicks = 0,
                IsShortcutLease = true,
                UpdatedUtcTicks = DateTimeOffset.UtcNow.Ticks,
            });
            TvFooter.Text = $"已在桌面创建端口 {port} 稳定会话快捷方式：{Path.GetFileName(lnk)}";
            bridge.Toast("已创建桌面快捷方式：" + Path.GetFileName(lnk));
        }
        catch (Exception ex) { TvFooter.Text = "创建桌面快捷方式失败：" + ex.Message; }
    }

    private void PopulateApprovalModes()
    {
        ApprovalModeCombo.ItemsSource = new[]
        {
            "读自动 · 点击/输入/跳转/截图需确认（默认）",
            "每一步均需人工确认",
            "已授权标签全自动执行（慎用）",
        };
        ApprovalModeCombo.SelectedIndex = companion.ApprovalMode switch
        {
            BrowserApprovalMode.ConfirmAll => 1,
            BrowserApprovalMode.AutoAuthorizedTabs => 2,
            _ => 0,
        };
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
        if (e.Key == Key.Escape && !companion.IsPausedByUser && companion.IsConnected)
        {
            bridge.EmergencyTakeover();
            TvFooter.Text = "已按 Esc 紧急暂停 AI 操作，控制权已交回用户！点击右上角「恢复 AI 控制」可继续。";
            e.Handled = true;
        }
    }

    private void OnToggleTakeoverClick(object sender, RoutedEventArgs e)
    {
        if (companion.IsPausedByUser)
        {
            companion.ResumeAgentControl("已恢复 AI 控制");
            _ = bridge.SyncObserverToActiveHostAsync(companion.AgentLoopEnabled && companion.IsConnected, false);
            TvFooter.Text = "已恢复 AI 控制（仅限已共享/授权标签页；随时按 Esc 可再次接管）。";
        }
        else
        {
            bridge.EmergencyTakeover();
            TvFooter.Text = "用户已接管本地浏览器，所有 AI 自动动作均已暂停。";
        }
        UpdateConnectionBadge();
    }

    private void UpdateConnectionBadge()
    {
        if (closed) return;
        var curAcct = bridge.GetCurrentAccount();
        var bound = curAcct != null && companion.HasAnyConnectedEndpoint && companion.ConnectedAccountId == curAcct.Id;
        if (companion.IsPausedByUser)
        {
            TvConnBadge.Text = "⏸ 用户已接管（已暂停）";
            TvConnBadge.Foreground = ResolveWarningStatusBrush();
            BtnTakeover.Content = "▶ 恢复 AI 控制";
            BtnTakeover.Background = new SolidColorBrush(Color.FromRgb(0x22, 0xA8, 0x49));
            return;
        }

        BtnTakeover.Content = "⏸ 暂停/接管 (Esc)";
        BtnTakeover.Background = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
        if (bound)
        {
            var modeTag = companion.ApprovalMode == BrowserApprovalMode.AutoAuthorizedTabs ? "全自动" : "需审批";
            var endpointReady = curAcct != null && bridge.GetAcceptedNativeBrowserToolCount(curAcct.Id) > 0;
            var nativeTag = endpointReady
                ? " · Muse 浏览器在线"
                : (companion.BrowserEndpointState is MuseNodeConnectionState.Connecting or MuseNodeConnectionState.Reconnecting
                    ? " · 注册中…"
                    : " · 待捕获凭据");
            TvConnBadge.Text = $"● 已连接 :{companion.CurrentPort} · {modeTag}{nativeTag}";
            TvConnBadge.Foreground = ResolvePositiveStatusBrush();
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
        if (closed || connectBusy || companion.HasAnyConnectedEndpoint) return;
        var acct = bridge.GetCurrentAccount();
        if (acct == null) return;
        var ep = await LocalBrowserCatalog.AutoDiscoverEndpointAsync(
            ParsePortOrDefault(),
            lifetime.Token,
            portFilter: p => LocalBrowserCatalog.CanAttachAccountToPort(p, acct.Id, acct.Proxy, acct.ForceProxy, out _));
        if (ep == null || closed || connectBusy || bridge.GetCurrentAccount()?.Id != acct.Id) return;
        if (!CanCurrentAccountAttachPort(ep.Port, out _)) return;
        EtPort.Text = ep.Port.ToString();
        RefreshProfileDirectoryDisplay();
        await companion.ConnectEndpointAsync(acct.Id, ep, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, lifetime.Token, accountName: acct.Name);
        bridge.ShowCompanionBar();
    }

    private void SetConnectButtonsBusy(bool busy)
    {
        connectBusy = busy;
        if (closed) return;
        BtnAttach.IsEnabled = !busy;
        BtnLaunch.IsEnabled = !busy && GetSelectedValidBrowser() != null;
    }

    private async void OnAttachClick(object sender, RoutedEventArgs e)
    {
        if (connectBusy) return;
        var acct = bridge.GetCurrentAccount();
        if (acct == null) { TvFooter.Text = "请先在主窗口选择一个账号"; return; }
        var originAcctId = acct.Id;
        var originProxy = (acct.Proxy ?? "").Trim();
        var originForceProxy = acct.ForceProxy;
        SetConnectButtonsBusy(true);
        TvFooter.Text = "正在扫描本机浏览器 CDP 调试端口…";
        try
        {
            var port = ParsePortOrDefault();
            var directEp = await LocalBrowserCatalog.ProbeEndpointAsync(port, lifetime.Token);
            if (closed) return;
            CdpBrowserEndpoint? ep = null;
            if (directEp != null)
            {
                if (!LocalBrowserCatalog.CanAttachAccountToPort(directEp.Port, originAcctId, originProxy, originForceProxy, out var directErr))
                {
                    TvFooter.Text = directErr ?? $"端口 {directEp.Port} 不允许当前账号连接";
                    return;
                }
                ep = directEp;
            }
            else
            {
                ep = await LocalBrowserCatalog.AutoDiscoverEndpointAsync(
                    port, lifetime.Token,
                    portFilter: p => LocalBrowserCatalog.CanAttachAccountToPort(p, originAcctId, originProxy, originForceProxy, out _));
            }
            if (closed) return;
            var latestAcct = bridge.GetCurrentAccount();
            if (latestAcct == null
                || latestAcct.Id != originAcctId
                || !string.Equals((latestAcct.Proxy ?? "").Trim(), originProxy, StringComparison.Ordinal)
                || latestAcct.ForceProxy != originForceProxy)
            {
                TvFooter.Text = "连接期间账号或代理配置发生变化，已取消连接。";
                return;
            }
            if (ep == null)
            {
                TvFooter.Text = originForceProxy || !string.IsNullOrWhiteSpace(originProxy)
                    ? $"未发现归属当前账号且代理匹配的受控浏览器，请点击「启动 {port}」由启动器托管代理启动。"
                    : $"未在端口 {port} 检测到可接入的浏览器。请点击「启动 {port}」一键开启稳定会话。";
                return;
            }
            EtPort.Text = ep.Port.ToString();
            RefreshProfileDirectoryDisplay();
            await companion.ConnectEndpointAsync(originAcctId, ep, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, lifetime.Token, accountName: latestAcct.Name);
            bridge.ShowCompanionBar();
            TvFooter.Text = $"已连接 {ep.BrowserVersion}（端口 {ep.Port}），请勾选要共享给 Muse 的标签页。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) TvFooter.Text = "连接失败：" + ex.Message; }
        finally { SetConnectButtonsBusy(false); }
    }

    private async void OnLaunchBrowserClick(object sender, RoutedEventArgs e)
    {
        if (connectBusy) return;
        var info = GetSelectedValidBrowser();
        if (info == null) { TvFooter.Text = "请先选择已安装的本地浏览器或点「选 .exe」指定路径"; return; }
        var acct = bridge.GetCurrentAccount();
        if (acct == null) { TvFooter.Text = "请先在主窗口选择一个账号"; return; }
        var originAcctId = acct.Id;
        var originProxy = (acct.Proxy ?? "").Trim();
        var originForceProxy = acct.ForceProxy;
        if (originForceProxy && string.IsNullOrWhiteSpace(originProxy))
        {
            TvFooter.Text = "当前账号已开启「强制代理」但未配置代理，已阻止启动本地浏览器直连。";
            return;
        }
        SetConnectButtonsBusy(true);
        var port = ParsePortOrDefault();
        SaveBrowserConfig();
        var profileDir = ResolveCurrentProfileDirectory();
        if (string.IsNullOrEmpty(profileDir))
        {
            SetConnectButtonsBusy(false);
            TvFooter.Text = "无法解析当前浏览器稳定会话目录";
            return;
        }
        var hasSessionBeforeLaunch = LocalBrowserCatalog.HasSavedSession(profileDir);
        TvFooter.Text = $"正在启动 {info.Label}（端口 {port} · 稳定会话目录：{profileDir}）…";
        try
        {
            var ep = await LocalBrowserCatalog.LaunchDebuggableBrowserAsync(
                info, port, "https://www.google.com/", lifetime.Token,
                accountId: originAcctId, accountProxy: originProxy, forceProxy: originForceProxy,
                blockWebRtc: true, customProfileRoot: browserConfig.StableProfileRoot,
                restoreLastSession: browserConfig.RestoreLastSession,
                keepAliveOnExit: browserConfig.KeepBrowserRunningOnExit);

            var originLatest = bridge.FindAccountById(originAcctId);
            var originDeletedOrDrifted = originLatest == null
                || !string.Equals((originLatest.Proxy ?? "").Trim(), originProxy, StringComparison.Ordinal)
                || originLatest.ForceProxy != originForceProxy;
            var latestCurrent = bridge.GetCurrentAccount();
            if (closed || latestCurrent == null || latestCurrent.Id != originAcctId || originDeletedOrDrifted)
            {
                if (originDeletedOrDrifted) LocalBrowserCatalog.CloseLaunchedBrowser(ep.Port);
                if (!closed)
                {
                    TvFooter.Text = originDeletedOrDrifted
                        ? "启动期间原账号已被删除或代理策略已变更，已自动关闭刚拉起的浏览器实例。"
                        : "启动期间主窗口已切换账号，未将原账号浏览器绑定到当前账号。";
                }
                return;
            }
            await companion.ConnectEndpointAsync(originAcctId, ep, autoAttachFirstTab: true, autoAuthorizeFirstTab: true, lifetime.Token, accountName: latestCurrent.Name);
            bridge.ShowCompanionBar();
            if (closed || bridge.GetCurrentAccount()?.Id != originAcctId) return;
            RefreshProfileDirectoryDisplay();
            TvFooter.Text = hasSessionBeforeLaunch
                ? $"已启动并恢复 {info.Label} 历史会话（端口 {ep.Port} · 已自动共享首个标签，可在主聊天或旁聊直接操作）。"
                : $"已启动并连接 {info.Label}（端口 {ep.Port} · 稳定目录：{profileDir}，已自动共享首个标签）。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) TvFooter.Text = "启动本地浏览器失败：" + ex.Message; }
        finally { SetConnectButtonsBusy(false); }
    }

    private async void OnPickCustomBrowserClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var ofd = new OpenFileDialog
            {
                Title = "选择本机 Chromium 内核浏览器可执行文件（chrome.exe / msedge.exe / brave.exe 等）",
                Filter = "浏览器程序 (*.exe)|*.exe",
                CheckFileExists = true,
            };
            if (ofd.ShowDialog(this) != true) return;
            if (!LocalBrowserCatalog.TryNormalizeLocalExecutablePath(ofd.FileName, out var normalizedExe)
                || LocalBrowserCatalog.IsUnsupportedNonChromiumExecutable(normalizedExe))
            {
                TvFooter.Text = "所选文件不是受支持的本地 Chromium 浏览器 .exe（已拒绝非本地盘、脚本或不支持 CDP 的程序）。";
                return;
            }
            browserConfig.CustomExecutablePath = normalizedExe;
            browserConfig.SelectedExecutablePath = normalizedExe;
            SaveBrowserConfig();
            await LoadDetectedBrowsersAsync(normalizedExe, normalizedExe, showSummaryInFooter: false);
            if (!closed) TvFooter.Text = "已记住自定义浏览器：" + normalizedExe;
        }
        catch (Exception ex) { if (!closed) TvFooter.Text = "选择自定义浏览器失败：" + ex.Message; }
    }

    private async void OnRefreshTabsClick(object sender, RoutedEventArgs e)
    {
        var curAcct = bridge.GetCurrentAccount();
        if (curAcct == null || !companion.HasAnyConnectedEndpoint || companion.ConnectedAccountId != curAcct.Id)
        {
            OnAttachClick(sender, e);
            return;
        }
        try
        {
            await companion.RefreshTabsAsync(curAcct.Id, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, ct: lifetime.Token);
        }
        catch (Exception ex) { if (!closed) TvFooter.Text = "刷新标签页失败：" + ex.Message; }
    }

    private void RenderTabsList()
    {
        if (closed) return;
        TabsListPanel.Children.Clear();
        var curAcct = bridge.GetCurrentAccount();
        var bound = curAcct != null && companion.HasAnyConnectedEndpoint && companion.ConnectedAccountId == curAcct.Id;
        var tabs = bound ? companion.GetTabsSnapshot() : Array.Empty<CdpTabTarget>();

        if (tabs.Count == 0)
        {
            TabsListPanel.Children.Add(new TextBlock
            {
                Text = "尚未连接到本地浏览器标签页。请先点击上方「连接已开」或「启动 9222」（关闭本窗口后已共享标签仍保持在线）。",
                Foreground = palette.MutedText,
                FontSize = 12,
                Margin = new Thickness(4, 14, 4, 14),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var tab in tabs)
        {
            var isActive = string.Equals(companion.Cdp.ActiveTabId, tab.Id, StringComparison.Ordinal);
            var isAuth = companion.Cdp.IsTabAuthorized(tab.Id);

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
                Content = "共享",
                IsChecked = isAuth,
                Foreground = isAuth ? palette.Accent : palette.SecondaryText,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                ToolTip = "勾选「共享」即实时同步给 Muse（支持主聊天与任意旁聊原生操作此标签页）",
            };
            chk.Checked += async (_, _) =>
            {
                var acct = bridge.GetCurrentAccount();
                if (acct == null || companion.ConnectedAccountId != acct.Id) return;
                try
                {
                    if (!companion.Cdp.IsConnected)
                    {
                        await companion.ShareTabAsync(acct.Id, tab, activateInBrowser: false, lifetime.Token);
                    }
                    else if (!companion.SetTabAuthorized(acct.Id, tab.Id, true))
                    {
                        if (!closed) TvFooter.Text = "目标标签页属于受限协议或内网/本机地址，已阻止共享授权。";
                        RenderTabsList();
                    }
                }
                catch (Exception ex) { if (!closed) TvFooter.Text = "共享标签失败：" + ex.Message; RenderTabsList(); }
            };
            chk.Unchecked += async (_, _) =>
            {
                var acct = bridge.GetCurrentAccount();
                if (acct == null || companion.ConnectedAccountId != acct.Id) return;
                try { await companion.UnshareTabAsync(acct.Id, tab.Id, lifetime.Token); }
                catch (Exception ex) { if (!closed) TvFooter.Text = "取消共享失败：" + ex.Message; }
            };
            DockPanel.SetDock(chk, Dock.Left);
            dock.Children.Add(chk);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(btns, Dock.Right);

            var btnTarget = MakeSmallRowBtn(isActive && isAuth ? "● 当前共享目标" : "共享并设为目标", isActive && isAuth);
            btnTarget.Click += async (_, _) =>
            {
                var acct = bridge.GetCurrentAccount();
                if (acct == null || companion.ConnectedAccountId != acct.Id)
                {
                    TvFooter.Text = "请先为当前账号连接或启动本地浏览器";
                    return;
                }
                try
                {
                    await companion.ShareTabAsync(acct.Id, tab, activateInBrowser: true, lifetime.Token);
                    TvFooter.Text = $"已共享并切换目标标签：{tab.Title}（已同步至 Muse 主聊天与旁聊）";
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!closed) TvFooter.Text = "切换标签失败：" + ex.Message; }
            };
            btns.Children.Add(btnTarget);

            var btnClose = MakeSmallRowBtn("✕", false);
            btnClose.Margin = new Thickness(5, 0, 0, 0);
            btnClose.ToolTip = "关闭该标签页";
            btnClose.Click += async (_, _) =>
            {
                var acct = bridge.GetCurrentAccount();
                if (acct == null || companion.ConnectedAccountId != acct.Id) return;
                try { await companion.CloseTabAsync(acct.Id, tab.Id, lifetime.Token); }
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
        var acct = bridge.GetCurrentAccount();
        if (acct == null || companion.ConnectedAccountId != acct.Id)
        {
            TvFooter.Text = "请先为当前账号连接或启动本地浏览器";
            return;
        }
        try
        {
            var created = await companion.CreateAndShareTabAsync(acct.Id, "https://www.google.com/", lifetime.Token);
            if (!closed && created == null) TvFooter.Text = "创建新共享标签失败";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) TvFooter.Text = "新建共享标签失败：" + ex.Message; }
    }

    private async void OnSendContextClick(object sender, RoutedEventArgs e)
    {
        if (!EnsureReadyForMuse()) return;
        var originAcct = bridge.GetCurrentAccount();
        var targetHost = bridge.GetActiveWebHost();
        if (originAcct == null || targetHost == null || targetHost.IsDisposed) return;

        BtnSendContext.IsEnabled = false;
        TvFooter.Text = "正在抓取当前共享标签页脱敏上下文…";
        try
        {
            var obs = await companion.Cdp.ObservePageAsync(lifetime.Token);
            if (closed || bridge.GetCurrentAccount()?.Id != originAcct.Id || !ReferenceEquals(bridge.GetActiveWebHost(), targetHost) || targetHost.IsDisposed)
            {
                if (!closed) TvFooter.Text = "账号已切换，已取消发送页面上下文";
                return;
            }
            var msg = LocalBrowserAgentProtocol.BuildContextShareMessage(obs, companion.BrowserVersion, EtTaskGoal.Text.Trim());
            var res = await targetHost.SendMuseChatMessageAsync(msg, autoSubmit: false);
            TvFooter.Text = res is "inserted" or "sent"
                ? "已将当前页面脱敏上下文填入 Muse 当前对话输入框（兼容主聊天与旁聊，密码已脱敏）"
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
            var shotRes = await companion.Cdp.ExecuteCommandAsync("browser.screenshot", empty.RootElement, bypassPauseCheck: true, lifetime.Token);
            if (!shotRes.Ok || shotRes.ScreenshotPng is not { Length: > 0 })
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
                ? $"已将本地浏览器截图（{shotRes.ScreenshotPng.Length / 1024} KB）直接注入 Muse 当前聊天框"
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
        var curAcct = bridge.GetCurrentAccount();
        if (curAcct == null || !companion.CanAccountInvoke(curAcct.Id))
        {
            TvFooter.Text = "请先为当前账号连接本地浏览器并勾选共享一个标签页";
            return;
        }
        try
        {
            var obs = await companion.Cdp.ObservePageAsync(lifetime.Token);
            if (closed || bridge.GetCurrentAccount()?.Id != curAcct.Id) return;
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
            companion.ResumeAgentControl();
            bridge.ResetFallbackStepCounter();

            var nativeReady = bridge.GetAcceptedNativeBrowserToolCount(originAcct.Id) > 0;
            var obs = nativeReady ? "{}" : await companion.Cdp.ObservePageAsync(lifetime.Token);
            if (closed || bridge.GetCurrentAccount()?.Id != originAcct.Id || !ReferenceEquals(bridge.GetActiveWebHost(), targetHost) || targetHost.IsDisposed)
            {
                if (!closed) TvFooter.Text = "账号已切换，已取消委派任务";
                return;
            }

            var prompt = LocalBrowserAgentProtocol.BuildSharedTabShareMessage(
                companion.Cdp.ActiveTabTitle,
                companion.Cdp.ActiveTabUrl,
                companion.Cdp.ActiveTabId,
                obs,
                companion.BrowserVersion,
                nativeBrowserToolsReady: nativeReady,
                userNote: goal,
                maxAutoSteps: MaxAutoStepsPerTask);

            if (!nativeReady)
            {
                companion.AgentLoopEnabled = true;
                CbAgentLoop.IsChecked = true;
                await bridge.SyncObserverToActiveHostAsync(true, true);
            }

            var sendStatus = await targetHost.SendMuseChatMessageAsync(prompt, autoSubmit: true);
            TvFooter.Text = sendStatus == "sent"
                ? (nativeReady
                    ? "已发送至当前 Muse 对话（browser.endpoint.v1 在线，按 Esc 随时接管）！"
                    : "已委派任务给 Muse（兼容模式已启动，按 Esc 随时接管）！")
                : ("委派任务失败：" + sendStatus);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closed) TvFooter.Text = "委派任务失败：" + ex.Message; }
        finally { if (!closed) BtnDelegateTask.IsEnabled = true; }
    }

    private void OnApprovePendingClick(object sender, RoutedEventArgs e) => ApprovalBanner.Visibility = Visibility.Collapsed;
    private void OnRejectPendingClick(object sender, RoutedEventArgs e) => ApprovalBanner.Visibility = Visibility.Collapsed;

    private void OnApprovalModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializingUi) return;
        companion.ApprovalMode = ApprovalModeCombo.SelectedIndex switch
        {
            1 => BrowserApprovalMode.ConfirmAll,
            2 => BrowserApprovalMode.AutoAuthorizedTabs,
            _ => BrowserApprovalMode.ConfirmWrites,
        };
        UpdateConnectionBadge();
    }

    private void OnAgentLoopToggled(object sender, RoutedEventArgs e)
    {
        if (initializingUi) return;
        var enabled = CbAgentLoop.IsChecked == true;
        companion.AgentLoopEnabled = enabled;
        _ = bridge.SyncObserverToActiveHostAsync(enabled && !companion.IsPausedByUser && companion.IsConnected, false);
    }

    private static void PruneOldScreenshots(string dir, int keepMax)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.png")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(keepMax);
            foreach (var f in files) { try { f.Delete(); } catch { } }
        }
        catch { }
    }

    private bool EnsureReadyForMuse()
    {
        var curAcct = bridge.GetCurrentAccount();
        if (curAcct == null || !companion.CanAccountInvoke(curAcct.Id))
        {
            TvFooter.Text = "请先为当前账号连接本地浏览器并勾选共享至少一个标签页";
            return false;
        }
        var host = bridge.GetActiveWebHost();
        if (host == null || host.IsDisposed || !MuseUrlHelper.IsMusePage(host.CurrentUrl))
        {
            TvFooter.Text = "请确保主窗口当前已打开 muse.ai 主聊天或旁聊页面";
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
            "browser.capture" => "{\n  \"image_format\": \"jpeg\"\n}",
            "browser.hover" or "browser.focus" => "{\n  \"ref\": \"@e1\"\n}",
            _ => "{}",
        };
    }

    private async void OnRunDebugCmdClick(object sender, RoutedEventArgs e)
    {
        if (DebugCmdCombo.SelectedItem is not string cmd) return;
        var curAcct = bridge.GetCurrentAccount();
        if (curAcct == null || !companion.HasAnyConnectedEndpoint || companion.ConnectedAccountId != curAcct.Id)
        {
            TvFooter.Text = "请先为当前账号连接本地浏览器后再执行调试命令";
            return;
        }
        BtnRunDebugCmd.IsEnabled = false;
        try
        {
            var rawArgs = string.IsNullOrWhiteSpace(EtDebugArgs.Text) ? "{}" : EtDebugArgs.Text.Trim();
            using var doc = JsonDocument.Parse(rawArgs);
            var res = await companion.Cdp.ExecuteCommandAsync(cmd, doc.RootElement, bypassPauseCheck: true, lifetime.Token);
            if (closed || bridge.GetCurrentAccount()?.Id != curAcct.Id) return;
            EtDebugOutput.Text = $"ok={res.Ok}\nsummary={res.Summary}\n"
                + (string.IsNullOrEmpty(res.Error) ? "" : $"error={res.Error}\n")
                + "\n" + PrettyJson(res.PayloadJson);
            TvFooter.Text = res.Ok ? $"单步执行成功：{res.Summary}" : $"单步执行失败：{res.Error}";
            if (cmd is "browser.open" or "browser.close" or "browser.switch_tab")
                await companion.RefreshTabsAsync(curAcct.Id, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, ct: lifetime.Token);
        }
        catch (Exception ex) { if (!closed) EtDebugOutput.Text = "参数或执行错误：\n" + ex.Message; }
        finally { if (!closed) BtnRunDebugCmd.IsEnabled = true; }
    }

    // ------------------- 透明活动审计日志 ------------------- //

    private void RenderExistingAuditEntries()
    {
        AuditListPanel.Children.Clear();
        var entries = companion.Cdp.GetActivityLog();
        foreach (var e in entries)
            AppendAuditEntryVisual(e);
        TabAudit.Content = $"📋 活动审计日志 ({entries.Count})";
    }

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
        item.Child = new TextBlock
        {
            Text = $"[{ts}] [{statusTxt}] {entry.Command} · {entry.TargetSummary}\n{entry.Url} — {entry.Detail}",
            Foreground = entry.Ok ? palette.Foreground : ResolveErrorStatusBrush(),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        };
        AuditListPanel.Children.Insert(0, item);
        if (AuditListPanel.Children.Count > 200)
            AuditListPanel.Children.RemoveAt(AuditListPanel.Children.Count - 1);
    }

    private string FormatAuditLogText()
    {
        var sb = new StringBuilder();
        foreach (var e in companion.Cdp.GetActivityLog())
            sb.AppendLine($"[{e.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}] [{(e.Ok ? "OK" : "ERR")}] {e.Command} | {e.Url} | {e.TargetSummary} | {e.Detail}");
        return sb.ToString();
    }

    private void OnCopyAuditClick(object sender, RoutedEventArgs e)
    {
        var txt = FormatAuditLogText();
        if (string.IsNullOrEmpty(txt)) { TvFooter.Text = "暂无审计日志"; return; }
        try
        {
            Clipboard.SetText(txt);
            TvFooter.Text = "已复制全部活动审计日志到剪贴板";
        }
        catch (Exception ex) { TvFooter.Text = "复制审计日志失败：" + ex.Message; }
    }

    private async void OnSendAuditToMuseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var txt = FormatAuditLogText();
            if (string.IsNullOrEmpty(txt)) { TvFooter.Text = "暂无审计日志"; return; }
            var host = bridge.GetActiveWebHost();
            if (host == null || host.IsDisposed || !MuseUrlHelper.IsMusePage(host.CurrentUrl))
            {
                TvFooter.Text = "请先在主窗口打开 muse.ai 对话页";
                return;
            }
            var msg = "以下是我本次本地浏览器接管的透明活动日志，请帮我汇总访问过的 URL 和完成的操作：\n```\n" + txt + "\n```";
            var res = await host.SendMuseChatMessageAsync(msg, autoSubmit: false);
            if (!closed)
                TvFooter.Text = res is "inserted" or "sent" ? "已将活动审计日志填入 Muse 对话框" : ("发送失败：" + res);
        }
        catch (Exception ex) { if (!closed) TvFooter.Text = "发送活动审计日志失败：" + ex.Message; }
    }

    private void OnClearAuditClick(object sender, RoutedEventArgs e)
    {
        companion.Cdp.ClearActivityLog();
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
