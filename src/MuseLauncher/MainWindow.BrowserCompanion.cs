using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// MainWindow 的「仿 Muse from Meta 旁聊 + 共享标签」常驻伴侣集成：
/// - 托管跨窗口常驻的 LocalBrowserCompanionService（关闭管理弹窗不断连、不丢共享标签）；
/// - 将当前账号共享标签动态注册为 Muse 原生 Noise XX browser.* 工具（主聊天 & 任意旁聊天然通用）；
/// - 提供一键切换「主聊天 / 旁聊列表 / + 新建旁聊」、Win32 左右并排「◧ 贴边伴侣」、一键共享标签与主界面内联审批横幅；
/// - 若某账号 VM 暂未开启原生 browser.* 或 Noise 离线，自动无缝回退至兼容多步指令闭环（同样兼容主聊天与旁聊）。
/// </summary>
public partial class MainWindow
{
    private const int FallbackMaxAutoStepsPerTask = 20;

    private sealed class CompTabItem
    {
        public required CdpTabTarget Tab { get; init; }
        public required bool IsShared { get; init; }
        public required bool IsActive { get; init; }
        public required bool IsSafeUrl { get; init; }

        public override string ToString()
        {
            var badge = IsActive && IsShared ? "● [共享目标] "
                : IsShared ? "✓ [已共享] "
                : !IsSafeUrl ? "⚠ [受限页] "
                : "○ ";
            var title = LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(Tab.Title, 52);
            if (string.IsNullOrWhiteSpace(title)) title = "(无标题)";
            var host = "";
            if (Uri.TryCreate(Tab.Url, UriKind.Absolute, out var u) && !string.IsNullOrWhiteSpace(u.Host))
                host = " — " + u.Host;
            return badge + title + host;
        }
    }

    private sealed class PendingBrowserApprovalItem
    {
        public required BrowserBridgeApprovalRequest Request { get; init; }
        public required TaskCompletionSource<BrowserBridgeApprovalDecision> Completion { get; init; }
        public CancellationTokenRegistration CancelReg { get; set; }
    }

    private LocalBrowserCompanionService browserCompanion = null!;
    private DispatcherTimer? compTabPollTimer;
    private readonly Queue<PendingBrowserApprovalItem> browserApprovalQueue = new();
    private PendingBrowserApprovalItem? activeBrowserApproval;
    private AccountWebHost? browserObservedHost;
    private CancellationTokenSource? fallbackActionCts;
    private bool fallbackActionExecuting;
    private int fallbackAutoStepCount;
    private bool compQuickBusy;
    private bool compUpdatingCombo;
    private bool compIsDocked;
    private DockRestoreSnapshot? compDockRestore;

    private void InitBrowserCompanion()
    {
        var initialBrowserCfg = LocalBrowserConfigStore.Load();
        browserCompanion = new LocalBrowserCompanionService
        {
            EndpointFullControl = initialBrowserCfg.EndpointFullControl,
            ApprovalHandler = EnqueueNativeBrowserApprovalAsync,
            SharedCapabilitiesChangedAsync = SyncBrowserCapabilitiesToNodeAsync,
        };
        browserCompanion.StateChanged += () =>
        {
            if (closing) return;
            _ = Dispatcher.BeginInvoke(RefreshBrowserCompanionBar);
        };
        browserCompanion.TabsChanged += () =>
        {
            if (closing) return;
            _ = Dispatcher.BeginInvoke(RefreshBrowserCompanionTabsUi);
        };

        compTabPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        compTabPollTimer.Tick += async (_, _) =>
        {
            if (closing || BrowserCompanionBar.Visibility != Visibility.Visible || !browserCompanion.HasAnyConnectedEndpoint)
                return;
            var cur = store.FindById(store.GetCurrentId());
            if (cur == null || browserCompanion.ConnectedAccountId != cur.Id) return;
            try
            {
                await browserCompanion.RefreshTabsAsync(cur.Id, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, ct: lifetime.Token);
            }
            catch { }
        };
    }

    private void AttachFilesNodePoolStateToCompanion()
    {
        // 本地浏览器改走独立的官方 Chrome 扩展风格 Noise 节点（browser.endpoint.v1），不再向文件节点注入伪造 browser.* 命令
    }

    private void StopBrowserCompanionOnClose()
    {
        compTabPollTimer?.Stop();
        CancelFallbackBrowserAction();
        CancelAllPendingBrowserApprovals();
        var comp = browserCompanion;
        if (comp != null)
        {
            _ = Task.Run(async () =>
            {
                try { await comp.DisposeAsync().ConfigureAwait(false); } catch { }
            });
        }
    }

    private MuseNodeEndpointConfig? BuildBrowserEndpointConfigForAccount(long accountId)
    {
        if (closing || accountId <= 0) return null;
        var acct = store.FindById(accountId);
        if (acct == null) return null;
        var rawProxy = (acct.Proxy ?? "").Trim();
        if (acct.ForceProxy && string.IsNullOrWhiteSpace(rawProxy))
            return null;
        var creds = jarvisStore.Load(accountId);
        if (!creds.HasNativeNoise) return null;

        var lang = FingerprintProfile.ResolveEffectiveAcceptLanguage(acct.FpLanguage, Strings.CurrentPreference);
        var ua = fingerprintIsolationEnabled
            ? FingerprintProfile.Resolve(acct.Id, acct.FpSeed, null, acct.FpTimezone, acct.FpLanguage, true).UserAgent
            : JarvisFsClient.DefaultUserAgent;
        var extClientId = LocalBrowserConfigStore.GetOrCreateExtensionClientId(acct.Id);
        var vmId = !string.IsNullOrWhiteSpace(creds.VmId)
            ? creds.VmId
            : (creds.VmHost.Contains('.') ? creds.VmHost[..creds.VmHost.IndexOf('.')] : "");
        if (string.IsNullOrWhiteSpace(vmId)) return null;

        return new MuseNodeEndpointConfig(
            acct.Id,
            acct.Name,
            extClientId,
            creds.HasValidBaseUrl ? creds.BaseUrl : "https://hatch.metaaivm.com/",
            vmId,
            creds.EffectiveNoiseJwt,
            creds.NotaryToken,
            ua,
            rawProxy,
            lang,
            browserCompanion.BrowserVersion);
    }

    internal void TrySyncBrowserEndpointIfConnected(long accountId)
    {
        if (closing || browserCompanion == null || accountId <= 0) return;
        if (browserCompanion.HasAnyConnectedEndpoint)
        {
            if (browserCompanion.ConnectedAccountId != accountId) return;
            if (browserCompanion.IsBrowserEndpointReadyForAccount(accountId)) return;
            _ = Task.Run(() => SyncBrowserCapabilitiesToNodeAsync(accountId));
            return;
        }
        // 若当前账号尚未在启动器内点开伴侣条，但已有本账号绑定的外部浏览器在 9222 运行，则在凭据就绪时自动静默接入并注册 browser.endpoint.v1
        if (store.GetCurrentId() == accountId)
            _ = Dispatcher.BeginInvoke(() => { if (!closing && !browserCompanion.HasAnyConnectedEndpoint) _ = TrySilentDiscoverBrowserForCompanionAsync(); });
    }

    private async Task SyncBrowserCapabilitiesToNodeAsync(long accountId)
    {
        if (closing || accountId <= 0 || browserCompanion == null) return;
        try
        {
            if (!browserCompanion.HasAnyConnectedEndpoint || browserCompanion.ConnectedAccountId != accountId)
            {
                if (browserCompanion.EndpointNode.ActiveAccountId == accountId)
                    await browserCompanion.EndpointNode.StopAsync(resetEngine: true).ConfigureAwait(false);
                return;
            }

            var ep = BuildBrowserEndpointConfigForAccount(accountId);
            if (ep == null)
            {
                if (browserCompanion.EndpointNode.ActiveAccountId == accountId)
                    await browserCompanion.EndpointNode.StopAsync(resetEngine: false).ConfigureAwait(false);
                return;
            }

            var node = browserCompanion.EndpointNode;
            var st = node.State;
            if (st is MuseNodeConnectionState.Registered or MuseNodeConnectionState.Connecting
                && node.MatchesEndpoint(ep))
            {
                return;
            }

            var myEpoch = browserCompanion.SessionEpoch;
            await node.StartAsync(
                ep,
                endpointRefresher: _ =>
                {
                    if (closing || !browserCompanion.HasAnyConnectedEndpoint || browserCompanion.ConnectedAccountId != accountId)
                        return Task.FromResult<MuseNodeEndpointConfig?>(null);
                    return Task.FromResult(BuildBrowserEndpointConfigForAccount(accountId));
                },
                canStart: () => !closing
                    && !browserCompanion.IsDisposed
                    && browserCompanion.SessionEpoch == myEpoch
                    && browserCompanion.HasAnyConnectedEndpoint
                    && browserCompanion.ConnectedAccountId == accountId).ConfigureAwait(false);
        }
        catch { }
    }

    private void ApplyBrowserCompanionTheme()
    {
        if (BrowserCompanionBar == null) return;
        BrowserCompanionBar.Background = palette.ExternalBarBg;
        BrowserCompanionBar.BorderBrush = palette.BorderBrush;
        CompStatusPill.Background = palette.CardBg;
        TvCompHint.Foreground = palette.MutedText;
        Resources["CompComboPopupBg"] = palette.CardBg;
        Resources["CompComboHoverBg"] = palette.RowActiveBg;
        Resources["CompComboText"] = palette.Foreground;
        CompTabCombo.Background = palette.InputBg;
        CompTabCombo.Foreground = palette.Foreground;
        CompTabCombo.BorderBrush = palette.BorderBrush;

        foreach (var btn in new[]
                 {
                     BtnCompMainChat, BtnCompSideChats, BtnCompManage,
                     BtnCompRefreshTabs, BtnCompFocusTab, BtnCompAttachToChat, BtnCompShotToChat
                 })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        BtnCompHide.Foreground = palette.MutedText;
        BtnCompDock.Background = compIsDocked ? palette.Accent : palette.ButtonBg;
        BtnCompDock.Foreground = compIsDocked ? Brushes.White : palette.Foreground;
        BtnCompNewSideChat.Background = isDarkTheme
            ? new SolidColorBrush(Color.FromRgb(0x22, 0x30, 0x4A))
            : new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
        BtnCompNewSideChat.Foreground = isDarkTheme
            ? new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD))
            : new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
        RefreshBrowserCompanionBar();
    }

    private void OnBrowserCompanionAccountChanged()
    {
        if (closing || browserCompanion == null) return;
        var cur = store.FindById(store.GetCurrentId());
        var nextId = cur?.Id ?? -1;

        if (browserCompanion.ConnectedAccountId > 0 && browserCompanion.ConnectedAccountId != nextId)
        {
            CancelFallbackBrowserAction();
            CancelAllPendingBrowserApprovals();
            _ = browserCompanion.ResetSessionAsync("已切换账号，为防跨号串用已自动断开原账号外部浏览器绑定，请按需重新连接。");
            _ = SyncBrowserObserverToActiveHostAsync(enabled: false);
        }
        else
        {
            _ = SyncBrowserObserverToActiveHostAsync(
                enabled: browserCompanion.AgentLoopEnabled && !browserCompanion.IsPausedByUser && browserCompanion.IsConnected);
        }

        RefreshBrowserCompanionBar();
        RefreshBrowserCompanionTabsUi();
        localBrowserWindow?.SyncActiveAccountHeader();
    }

    private void OnBrowserCompanionAccountInvalidated(long accountId)
    {
        if (closing || browserCompanion == null) return;
        if (browserCompanion.ConnectedAccountId == accountId)
        {
            CancelFallbackBrowserAction();
            CancelAllPendingBrowserApprovals();
            _ = browserCompanion.ResetSessionAsync("当前账号代理或配置已变更，已自动断开外部浏览器会话。");
            _ = SyncBrowserObserverToActiveHostAsync(enabled: false);
        }
        localBrowserWindow?.OnAccountInvalidated(accountId);
    }

    private bool TryHandleBrowserEscapeTakeover()
    {
        if (browserCompanion == null) return false;
        if (!browserCompanion.IsPausedByUser && (browserCompanion.IsConnected || activeBrowserApproval != null || fallbackActionExecuting))
        {
            TriggerBrowserEmergencyTakeover();
            return true;
        }
        return false;
    }

    private void TriggerBrowserEmergencyTakeover()
    {
        browserCompanion.PauseForUserTakeover("已按 Esc 紧急暂停 AI 操作，控制权已交回用户");
        CancelFallbackBrowserAction();
        CancelAllPendingBrowserApprovals();
        _ = SyncBrowserObserverToActiveHostAsync(enabled: false);
        RefreshBrowserCompanionBar();
        Toast("已按 Esc 紧急接管本地浏览器（所有 AI 动作已暂停）");
    }

    // ------------------- 顶栏伴侣条 UI 刷新 ------------------- //

    private void ToggleBrowserCompanionBar(bool? forceVisible = null)
    {
        var show = forceVisible ?? (BrowserCompanionBar.Visibility != Visibility.Visible);
        BrowserCompanionBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            compTabPollTimer?.Start();
            RefreshBrowserCompanionBar();
            RefreshBrowserCompanionTabsUi();
            if (!browserCompanion.HasAnyConnectedEndpoint)
                _ = TrySilentDiscoverBrowserForCompanionAsync();
        }
        else
        {
            compTabPollTimer?.Stop();
        }
    }

    private async Task TrySilentDiscoverBrowserForCompanionAsync()
    {
        if (closing || compQuickBusy || browserCompanion.HasAnyConnectedEndpoint) return;
        var acct = store.FindById(store.GetCurrentId());
        if (acct == null) return;
        try
        {
            var cfg = LocalBrowserConfigStore.Load();
            var ep = await LocalBrowserCatalog.AutoDiscoverEndpointAsync(
                cfg.DebugPort,
                lifetime.Token,
                portFilter: p => LocalBrowserCatalog.CanAttachAccountToPort(p, acct.Id, acct.Proxy, acct.ForceProxy, out _));
            if (ep == null || closing || compQuickBusy || browserCompanion.HasAnyConnectedEndpoint) return;
            if (store.GetCurrentId() != acct.Id) return;
            if (!LocalBrowserCatalog.CanAttachAccountToPort(ep.Port, acct.Id, acct.Proxy, acct.ForceProxy, out _)) return;
            await browserCompanion.ConnectEndpointAsync(acct.Id, ep, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, lifetime.Token, onlyIfDisconnected: true, accountName: acct.Name);
        }
        catch { }
    }

    private void RefreshBrowserCompanionBar()
    {
        if (closing || browserCompanion == null) return;
        var curAcct = store.FindById(store.GetCurrentId());
        var boundToCurrent = curAcct != null && browserCompanion.HasAnyConnectedEndpoint && browserCompanion.ConnectedAccountId == curAcct.Id;
        var sharedTabs = boundToCurrent ? browserCompanion.GetSharedTabsSnapshot() : Array.Empty<SharedBrowserTabSummary>();

        CompDisconnectedRow.Visibility = boundToCurrent ? Visibility.Collapsed : Visibility.Visible;
        CompConnectedRow.Visibility = boundToCurrent ? Visibility.Visible : Visibility.Collapsed;
        BtnCompTakeover.Visibility = boundToCurrent ? Visibility.Visible : Visibility.Collapsed;

        if (!boundToCurrent)
        {
            TvCompStatus.Text = "○ 未连接本地浏览器";
            TvCompStatus.Foreground = palette.MutedText;
            return;
        }

        if (browserCompanion.IsPausedByUser)
        {
            TvCompStatus.Text = $"⏸ 已接管 :{browserCompanion.CurrentPort}";
            TvCompStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            BtnCompTakeover.Content = "▶ 恢复";
            BtnCompTakeover.Background = new SolidColorBrush(Color.FromRgb(0x22, 0xA8, 0x49));
        }
        else
        {
            BtnCompTakeover.Content = "⏸ 接管";
            BtnCompTakeover.Background = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
            var endpointReady = curAcct != null && browserCompanion.IsBrowserEndpointReadyForAccount(curAcct.Id);
            var endpointState = browserCompanion.BrowserEndpointState;
            var grantTag = browserCompanion.IsTaskGrantActive ? " · 5m放行" : "";
            if (endpointReady)
            {
                var ctrlTag = browserCompanion.EndpointFullControl && browserCompanion.ApprovalMode != BrowserApprovalMode.ConfirmAll
                    ? "完全控制"
                    : "需确认";
                TvCompStatus.Text = sharedTabs.Count > 0
                    ? $"● Muse 浏览器在线 ({ctrlTag} · :{browserCompanion.CurrentPort} · {sharedTabs.Count}共享标签{grantTag})"
                    : $"● Muse 浏览器在线 ({ctrlTag} · :{browserCompanion.CurrentPort} · 支持自主新开访问{grantTag})";
                TvCompStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            }
            else if (endpointState is MuseNodeConnectionState.Connecting or MuseNodeConnectionState.Reconnecting)
            {
                TvCompStatus.Text = $"◌ 正在向 Muse 注册浏览器 (:{browserCompanion.CurrentPort})…";
                TvCompStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            }
            else if (sharedTabs.Count == 0)
            {
                TvCompStatus.Text = $"● :{browserCompanion.CurrentPort} · 等待 Muse 凭据 / 请共享标签";
                TvCompStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            }
            else
            {
                TvCompStatus.Text = $"● :{browserCompanion.CurrentPort} · 已共享 {sharedTabs.Count} 标签（等待 Muse 节点）";
                TvCompStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x60, 0xA5, 0xFA));
            }
        }

        UpdateCompShareToggleButton();
    }

    private void RefreshBrowserCompanionTabsUi()
    {
        if (closing || browserCompanion == null) return;
        var curAcct = store.FindById(store.GetCurrentId());
        var bound = curAcct != null && browserCompanion.HasAnyConnectedEndpoint && browserCompanion.ConnectedAccountId == curAcct.Id;
        var tabs = bound ? browserCompanion.GetTabsSnapshot() : Array.Empty<CdpTabTarget>();
        var activeTabId = browserCompanion.Cdp.ActiveTabId;
        var prevSelectedId = (CompTabCombo.SelectedItem as CompTabItem)?.Tab.Id;

        compUpdatingCombo = true;
        try
        {
            var items = tabs.Select(t => new CompTabItem
            {
                Tab = t,
                IsShared = browserCompanion.Cdp.IsTabAuthorized(t.Id),
                IsActive = string.Equals(t.Id, activeTabId, StringComparison.Ordinal),
                IsSafeUrl = LocalBrowserAgentProtocol.ValidateNavigationUrl(t.Url) != null,
            }).ToList();

            CompTabCombo.ItemsSource = items;
            var selectIdx = -1;
            if (!string.IsNullOrEmpty(prevSelectedId))
                selectIdx = items.FindIndex(x => string.Equals(x.Tab.Id, prevSelectedId, StringComparison.Ordinal));
            if (selectIdx < 0 && !string.IsNullOrEmpty(activeTabId))
                selectIdx = items.FindIndex(x => string.Equals(x.Tab.Id, activeTabId, StringComparison.Ordinal));
            if (selectIdx < 0 && items.Count > 0)
                selectIdx = items.FindIndex(x => x.IsSafeUrl);
            if (selectIdx < 0 && items.Count > 0)
                selectIdx = 0;
            CompTabCombo.SelectedIndex = selectIdx;
        }
        finally
        {
            compUpdatingCombo = false;
        }

        RenderSharedTabChips();
        UpdateCompShareToggleButton();
    }

    private void UpdateCompShareToggleButton()
    {
        var item = CompTabCombo.SelectedItem as CompTabItem;
        if (item == null)
        {
            BtnCompShareToggle.Content = "🔗 共享此标签";
            BtnCompShareToggle.Background = palette.Accent;
            BtnCompShareToggle.IsEnabled = false;
            return;
        }
        BtnCompShareToggle.IsEnabled = true;
        if (item.IsShared)
        {
            BtnCompShareToggle.Content = "✓ 已共享（取消）";
            BtnCompShareToggle.Background = new SolidColorBrush(Color.FromRgb(0x16, 0x80, 0x3C));
        }
        else
        {
            BtnCompShareToggle.Content = "🔗 共享此标签";
            BtnCompShareToggle.Background = palette.Accent;
        }
    }

    private void RenderSharedTabChips()
    {
        CompSharedChipsPanel.Children.Clear();
        var curAcct = store.FindById(store.GetCurrentId());
        if (curAcct == null || browserCompanion.ConnectedAccountId != curAcct.Id)
        {
            CompSharedChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var shared = browserCompanion.GetSharedTabsSnapshot();
        if (shared.Count == 0)
        {
            CompSharedChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        CompSharedChipsPanel.Visibility = Visibility.Visible;
        var allTabs = browserCompanion.GetTabsSnapshot();

        foreach (var st in shared)
        {
            var chipBorder = new Border
            {
                Background = st.IsActive ? palette.RowActiveBg : palette.CardBg,
                BorderBrush = st.IsActive ? palette.Accent : palette.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(8, 2, 5, 2),
                Margin = new Thickness(0, 0, 5, 3),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var hostLabel = "";
            if (Uri.TryCreate(st.Url, UriKind.Absolute, out var u) && !string.IsNullOrWhiteSpace(u.Host))
                hostLabel = u.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase);
            var labelText = string.IsNullOrWhiteSpace(st.Title)
                ? (string.IsNullOrWhiteSpace(hostLabel) ? st.TabId : hostLabel)
                : (st.Title.Length > 26 ? st.Title[..26] + "…" : st.Title);

            var btnSelect = new Button
            {
                Content = (st.IsActive ? "● " : "🌐 ") + labelText,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = st.IsActive ? palette.Foreground : palette.SecondaryText,
                FontSize = 10.5,
                FontWeight = st.IsActive ? FontWeights.SemiBold : FontWeights.Normal,
                Cursor = System.Windows.Input.Cursors.Hand,
                Padding = new Thickness(0, 0, 5, 0),
                ToolTip = $"点击切换为当前控制目标：\n{st.Title}\n{st.Url}",
            };
            btnSelect.Click += async (_, _) =>
            {
                var target = allTabs.FirstOrDefault(t => string.Equals(t.Id, st.TabId, StringComparison.Ordinal));
                if (target == null) return;
                try
                {
                    await browserCompanion.ShareTabAsync(curAcct.Id, target, activateInBrowser: true, lifetime.Token);
                    FocusConnectedBrowserWindow();
                    Toast($"已切换并前置共享目标：{labelText}");
                }
                catch (Exception ex) { Toast("切换共享标签失败：" + ex.Message); }
            };

            var btnRemove = new Button
            {
                Content = "✕",
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = palette.MutedText,
                FontSize = 10,
                Cursor = System.Windows.Input.Cursors.Hand,
                Padding = new Thickness(3, 0, 2, 0),
                ToolTip = "取消共享此标签页",
            };
            btnRemove.Click += async (_, _) =>
            {
                try
                {
                    await browserCompanion.UnshareTabAsync(curAcct.Id, st.TabId, lifetime.Token);
                    Toast("已取消共享该标签页");
                }
                catch (Exception ex) { Toast("取消共享失败：" + ex.Message); }
            };

            row.Children.Add(btnSelect);
            row.Children.Add(btnRemove);
            chipBorder.Child = row;
            CompSharedChipsPanel.Children.Add(chipBorder);
        }
    }

    // ------------------- 伴侣条交互事件 ------------------- //

    private async void OnCompMainChatClick(object sender, RoutedEventArgs e)
    {
        var host = GetActiveMuseWebHost();
        if (host == null) { Toast("请先打开一个 Muse 账号"); return; }
        await host.SwitchToMainChatAsync();
    }

    private async void OnCompSideChatsClick(object sender, RoutedEventArgs e)
    {
        var host = GetActiveMuseWebHost();
        if (host == null) { Toast("请先打开一个 Muse 账号"); return; }
        var r = await host.ToggleSideChatsDrawerAsync();
        if (r == "not_muse") Toast("当前页面不在 muse.ai，请先返回 Muse 对话页");
    }

    private async void OnCompNewSideChatClick(object sender, RoutedEventArgs e)
    {
        var host = GetActiveMuseWebHost();
        if (host == null) { Toast("请先打开一个 Muse 账号"); return; }
        await host.StartNewSideChatAsync();
        Toast("已进入新旁聊，可直接对话操作共享标签页");
    }

    private void OnCompToggleDockClick(object sender, RoutedEventArgs e)
    {
        if (compIsDocked)
        {
            BrowserWindowDockHelper.RestoreMainWindow(this, compDockRestore);
            compDockRestore = null;
            compIsDocked = false;
            BtnCompDock.Content = "◧ 贴边伴侣";
            ApplyBrowserCompanionTheme();
            Toast("已退出贴边伴侣布局");
            return;
        }

        CloseDrawer();
        var pid = 0;
        if (browserCompanion.CurrentPort > 0)
            LocalBrowserCatalog.TryGetManagedBrowserPid(browserCompanion.CurrentPort, out pid);
        var (movedBrowser, snap) = BrowserWindowDockHelper.DockSideBySide(this, pid, browserCompanion.BrowserVersion);
        compDockRestore = snap;
        compIsDocked = true;
        BtnCompDock.Content = "◧ 退出贴边";
        ApplyBrowserCompanionTheme();
        Toast(movedBrowser
            ? "已进入贴边伴侣模式（左浏览器 · 右 Muse 侧栏）"
            : "已将 Muse 吸附右侧边栏（请把外部浏览器移至左侧即可并排）");
    }

    private void OnCompTakeoverClick(object sender, RoutedEventArgs e)
    {
        if (browserCompanion.IsPausedByUser)
        {
            browserCompanion.ResumeAgentControl("已恢复 AI 操作本地浏览器");
            _ = SyncBrowserObserverToActiveHostAsync(enabled: browserCompanion.AgentLoopEnabled && browserCompanion.IsConnected);
            Toast("已恢复 AI 操作已共享标签页");
        }
        else
        {
            TriggerBrowserEmergencyTakeover();
        }
        RefreshBrowserCompanionBar();
    }

    private void OnCompOpenManagerClick(object sender, RoutedEventArgs e) => OpenLocalBrowserCompanionWindow();

    private void OnCompHideBarClick(object sender, RoutedEventArgs e) => ToggleBrowserCompanionBar(forceVisible: false);

    private async void OnCompQuickLaunchClick(object sender, RoutedEventArgs e)
    {
        if (compQuickBusy) return;
        var acct = store.FindById(store.GetCurrentId());
        if (acct == null) { Toast("请先选择一个 Muse 账号"); return; }
        var originProxy = (acct.Proxy ?? "").Trim();
        if (acct.ForceProxy && string.IsNullOrWhiteSpace(originProxy))
        {
            Toast("当前账号已开启「强制代理」但未配置代理，已阻止直连启动浏览器");
            return;
        }

        compQuickBusy = true;
        BtnCompQuickLaunch.IsEnabled = false;
        BtnCompQuickAttach.IsEnabled = false;
        try
        {
            var cfg = LocalBrowserConfigStore.Load();
            var detected = await Task.Run(() => WindowsBrowserScanner.DetectAllSupportedBrowsers(cfg.CustomExecutablePath), lifetime.Token);
            if (closing || store.GetCurrentId() != acct.Id) return;

            var chosen = !string.IsNullOrWhiteSpace(cfg.SelectedExecutablePath)
                ? detected.FirstOrDefault(b => string.Equals(b.ExecutablePath, cfg.SelectedExecutablePath, StringComparison.OrdinalIgnoreCase))
                : null;
            chosen ??= detected.FirstOrDefault(b => !string.IsNullOrEmpty(b.ExecutablePath));
            if (chosen == null)
            {
                Toast("未检测到支持的本机 Chromium 浏览器，请在「⚙ 浏览器」中手动选择 .exe");
                OpenLocalBrowserCompanionWindow();
                return;
            }

            var port = cfg.DebugPort is > 0 and <= 65535 ? cfg.DebugPort : LocalBrowserCatalog.DefaultDebugPort;
            Toast($"正在启动 {chosen.Label} (:{port})…");
            var ep = await LocalBrowserCatalog.LaunchDebuggableBrowserAsync(
                chosen,
                port,
                "https://www.google.com/",
                lifetime.Token,
                accountId: acct.Id,
                accountProxy: originProxy,
                forceProxy: acct.ForceProxy,
                blockWebRtc: true,
                customProfileRoot: cfg.StableProfileRoot,
                restoreLastSession: cfg.RestoreLastSession,
                keepAliveOnExit: cfg.KeepBrowserRunningOnExit);

            var latestOrigin = store.FindById(acct.Id);
            if (closing || latestOrigin == null
                || !string.Equals((latestOrigin.Proxy ?? "").Trim(), originProxy, StringComparison.Ordinal)
                || latestOrigin.ForceProxy != acct.ForceProxy)
            {
                LocalBrowserCatalog.CloseLaunchedBrowser(ep.Port);
                return;
            }
            if (store.GetCurrentId() != acct.Id) return;

            await browserCompanion.ConnectEndpointAsync(acct.Id, ep, autoAttachFirstTab: true, autoAuthorizeFirstTab: true, lifetime.Token, accountName: acct.Name);
            Toast($"已启动 {chosen.Label} (:{ep.Port}) 并自动注册 Muse 浏览器端点，可点「◧ 贴边伴侣」并排操作");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!closing) Toast("启动本地浏览器失败：" + ex.Message);
        }
        finally
        {
            compQuickBusy = false;
            if (!closing)
            {
                BtnCompQuickLaunch.IsEnabled = true;
                BtnCompQuickAttach.IsEnabled = true;
            }
        }
    }

    private async void OnCompQuickAttachClick(object sender, RoutedEventArgs e)
    {
        if (compQuickBusy) return;
        var acct = store.FindById(store.GetCurrentId());
        if (acct == null) { Toast("请先选择一个 Muse 账号"); return; }
        var originProxy = (acct.Proxy ?? "").Trim();
        var originForce = acct.ForceProxy;

        compQuickBusy = true;
        BtnCompQuickLaunch.IsEnabled = false;
        BtnCompQuickAttach.IsEnabled = false;
        try
        {
            var cfg = LocalBrowserConfigStore.Load();
            var port = cfg.DebugPort is > 0 and <= 65535 ? cfg.DebugPort : LocalBrowserCatalog.DefaultDebugPort;
            var ep = await LocalBrowserCatalog.ProbeEndpointAsync(port, lifetime.Token);
            if (ep != null && !LocalBrowserCatalog.CanAttachAccountToPort(ep.Port, acct.Id, originProxy, originForce, out var err))
            {
                Toast(err ?? $"端口 {ep.Port} 不允许当前账号接入");
                return;
            }
            ep ??= await LocalBrowserCatalog.AutoDiscoverEndpointAsync(
                port,
                lifetime.Token,
                portFilter: p => LocalBrowserCatalog.CanAttachAccountToPort(p, acct.Id, originProxy, originForce, out _));

            if (closing || store.GetCurrentId() != acct.Id) return;
            var latestAcct = store.FindById(acct.Id);
            if (latestAcct == null
                || !string.Equals((latestAcct.Proxy ?? "").Trim(), originProxy, StringComparison.Ordinal)
                || latestAcct.ForceProxy != originForce)
            {
                Toast("连接期间账号代理配置发生变化，已取消接入");
                return;
            }
            if (ep == null)
            {
                Toast($"未在端口 {port} 检测到可接入的外部浏览器，请点「🚀 启动本地浏览器 ({port})」");
                return;
            }
            await browserCompanion.ConnectEndpointAsync(acct.Id, ep, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, lifetime.Token, accountName: acct.Name);
            Toast($"已连接 {ep.BrowserVersion} (:{ep.Port})，已自动注册 Muse 浏览器端点，请选择标签后点「🔗 共享此标签」");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!closing) Toast("连接本地浏览器失败：" + ex.Message);
        }
        finally
        {
            compQuickBusy = false;
            if (!closing)
            {
                BtnCompQuickLaunch.IsEnabled = true;
                BtnCompQuickAttach.IsEnabled = true;
            }
        }
    }

    private async void OnCompRefreshTabsClick(object sender, RoutedEventArgs e)
    {
        var acct = store.FindById(store.GetCurrentId());
        if (acct == null || browserCompanion.ConnectedAccountId != acct.Id) return;
        try
        {
            await browserCompanion.RefreshTabsAsync(acct.Id, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, ct: lifetime.Token);
        }
        catch (Exception ex) { Toast("刷新标签页失败：" + ex.Message); }
    }

    private async void OnCompFocusTabClick(object sender, RoutedEventArgs e)
    {
        var acct = store.FindById(store.GetCurrentId());
        var item = CompTabCombo.SelectedItem as CompTabItem;
        if (acct == null || item == null || browserCompanion.ConnectedAccountId != acct.Id) return;
        try
        {
            await browserCompanion.FocusTabInBrowserAsync(acct.Id, item.Tab.Id, lifetime.Token);
            FocusConnectedBrowserWindow();
        }
        catch (Exception ex) { Toast("切换外部浏览器标签失败：" + ex.Message); }
    }

    private void FocusConnectedBrowserWindow()
    {
        var pid = 0;
        if (browserCompanion.CurrentPort > 0)
            LocalBrowserCatalog.TryGetManagedBrowserPid(browserCompanion.CurrentPort, out pid);
        BrowserWindowDockHelper.FocusExternalBrowserWindow(pid, browserCompanion.BrowserVersion);
    }

    private void OnCompTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (compUpdatingCombo) return;
        UpdateCompShareToggleButton();
    }

    private async void OnCompShareToggleClick(object sender, RoutedEventArgs e)
    {
        var acct = store.FindById(store.GetCurrentId());
        var item = CompTabCombo.SelectedItem as CompTabItem;
        if (acct == null || item == null || browserCompanion.ConnectedAccountId != acct.Id) return;

        BtnCompShareToggle.IsEnabled = false;
        try
        {
            if (item.IsShared)
            {
                await browserCompanion.UnshareTabAsync(acct.Id, item.Tab.Id, lifetime.Token);
                Toast("已取消共享该标签页");
            }
            else
            {
                await browserCompanion.ShareTabAsync(acct.Id, item.Tab, activateInBrowser: true, lifetime.Token);
                var endpointReady = browserCompanion.IsBrowserEndpointReadyForAccount(acct.Id);
                Toast(endpointReady
                    ? "已共享标签页！Muse 浏览器端点已在线，可在主聊天或任意旁聊直接让 Muse 查看与操作"
                    : "已共享标签页，正在同步 Muse 浏览器节点（也可点「📎 发给当前对话」）");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!closing) Toast("共享标签失败：" + ex.Message);
        }
        finally
        {
            if (!closing) UpdateCompShareToggleButton();
        }
    }

    private async void OnCompAttachToChatClick(object sender, RoutedEventArgs e)
    {
        var acct = store.FindById(store.GetCurrentId());
        var host = GetActiveMuseWebHost();
        if (acct == null || host == null || !MuseUrlHelper.IsMusePage(host.CurrentUrl))
        {
            Toast("请先确保当前显示的是 muse.ai 主聊天或旁聊页面");
            return;
        }
        if (browserCompanion.ConnectedAccountId != acct.Id)
        {
            Toast("请先为当前账号连接外部浏览器");
            return;
        }

        BtnCompAttachToChat.IsEnabled = false;
        try
        {
            // 若选中的标签尚未共享，一键自动共享并附着
            var selItem = CompTabCombo.SelectedItem as CompTabItem;
            if (selItem != null && (!selItem.IsShared || !string.Equals(browserCompanion.Cdp.ActiveTabId, selItem.Tab.Id, StringComparison.Ordinal)))
            {
                await browserCompanion.ShareTabAsync(acct.Id, selItem.Tab, activateInBrowser: true, lifetime.Token);
            }
            if (!browserCompanion.Cdp.IsConnected || !browserCompanion.Cdp.IsTabAuthorized(browserCompanion.Cdp.ActiveTabId))
            {
                Toast("请先选择一个公网网页标签并点击「🔗 共享此标签」");
                return;
            }
            // 将当前标签页置顶到 browser.endpoint.v1 待接管队列，确保即使任务已有其他标签页，Muse 下次 create_target 仍直接接管查看此页
            browserCompanion.EndpointEngine.QueueUserSharedTab(browserCompanion.Cdp.ActiveTabId);

            var nativeReady = browserCompanion.IsBrowserEndpointReadyForAccount(acct.Id);
            var obsJson = nativeReady ? "{}" : await browserCompanion.Cdp.ObservePageAsync(lifetime.Token);
            if (closing || store.GetCurrentId() != acct.Id || !ReferenceEquals(GetActiveMuseWebHost(), host)) return;

            var msg = LocalBrowserAgentProtocol.BuildSharedTabShareMessage(
                browserCompanion.Cdp.ActiveTabTitle,
                browserCompanion.Cdp.ActiveTabUrl,
                browserCompanion.Cdp.ActiveTabId,
                obsJson,
                browserCompanion.BrowserVersion,
                nativeBrowserToolsReady: nativeReady);

            if (!nativeReady)
            {
                browserCompanion.ResumeAgentControl();
                browserCompanion.AgentLoopEnabled = true;
                fallbackAutoStepCount = 0;
                await SyncBrowserObserverToActiveHostAsync(enabled: true, resetBaseline: true);
            }

            var res = await host.SendMuseChatMessageAsync(msg, autoSubmit: false);
            Toast(res is "inserted" or "sent"
                ? (nativeReady
                    ? "已填入共享标签信息（Muse 浏览器端点 browser.endpoint.v1 已在线），输入需求发送即可"
                    : "已将共享标签与兼容操控协议填入当前输入框，补充需求发送即可自动操作")
                : ("填入输入框失败：" + res));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!closing) Toast("附带共享标签失败：" + ex.Message);
        }
        finally
        {
            if (!closing) BtnCompAttachToChat.IsEnabled = true;
        }
    }

    private async void OnCompShotToChatClick(object sender, RoutedEventArgs e)
    {
        var acct = store.FindById(store.GetCurrentId());
        var host = GetActiveMuseWebHost();
        if (acct == null || host == null || !MuseUrlHelper.IsMusePage(host.CurrentUrl))
        {
            Toast("请先打开 muse.ai 对话页");
            return;
        }
        if (!browserCompanion.CanAccountInvoke(acct.Id))
        {
            Toast("请先共享至少一个本地浏览器标签页");
            return;
        }

        BtnCompShotToChat.IsEnabled = false;
        try
        {
            using var empty = JsonDocument.Parse("{}");
            var shotRes = await browserCompanion.Cdp.ExecuteCommandAsync("browser.screenshot", empty.RootElement, bypassPauseCheck: true, lifetime.Token);
            if (!shotRes.Ok || shotRes.ScreenshotPng is not { Length: > 0 })
            {
                Toast("截图失败：" + (shotRes.Error ?? "空图像"));
                return;
            }
            var dir = Path.Combine(LocalBrowserCatalog.ProfilesRoot, "screenshots");
            Directory.CreateDirectory(dir);
            var pngPath = Path.Combine(dir, $"shared_tab_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            await File.WriteAllBytesAsync(pngPath, shotRes.ScreenshotPng, lifetime.Token);
            PruneCompanionScreenshots(dir, keepMax: 30);

            if (closing || store.GetCurrentId() != acct.Id || !ReferenceEquals(GetActiveMuseWebHost(), host)) return;
            var feed = await host.FeedFilesAsync(new[] { pngPath });
            Toast(feed.Mode == SharedFeedMode.DirectInjected
                ? $"已将共享标签截图（{shotRes.ScreenshotPng.Length / 1024} KB）注入当前对话"
                : feed.Mode == SharedFeedMode.ArmedChooserIntercept
                    ? "截图已就绪，点击页面「+」附件按钮即可填入"
                    : ("截图发送失败：" + (feed.ErrorMessage ?? "")));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!closing) Toast("截图失败：" + ex.Message); }
        finally { if (!closing) BtnCompShotToChat.IsEnabled = true; }
    }

    // ------------------- 内联审批队列（原生 Noise & 兼容闭环共用） ------------------- //

    private Task<BrowserBridgeApprovalDecision> EnqueueNativeBrowserApprovalAsync(
        BrowserBridgeApprovalRequest req,
        CancellationToken ct)
    {
        if (closing) return Task.FromResult(BrowserBridgeApprovalDecision.Deny);
        var tcs = new TaskCompletionSource<BrowserBridgeApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new PendingBrowserApprovalItem { Request = req, Completion = tcs };

        if (ct.CanBeCanceled)
        {
            item.CancelReg = ct.Register(() =>
            {
                tcs.TrySetResult(BrowserBridgeApprovalDecision.Deny);
                _ = Dispatcher.BeginInvoke(() => RemoveOrAdvanceBrowserApproval(item));
            });
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (closing || tcs.Task.IsCompleted)
            {
                tcs.TrySetResult(BrowserBridgeApprovalDecision.Deny);
                try { item.CancelReg.Dispose(); } catch { }
                return;
            }
            browserApprovalQueue.Enqueue(item);
            ShowNextBrowserApprovalIfIdle();
        });

        return tcs.Task;
    }

    private void ShowNextBrowserApprovalIfIdle()
    {
        if (closing || activeBrowserApproval != null) return;
        while (browserApprovalQueue.Count > 0)
        {
            var next = browserApprovalQueue.Dequeue();
            if (next.Completion.Task.IsCompleted)
            {
                try { next.CancelReg.Dispose(); } catch { }
                continue;
            }
            activeBrowserApproval = next;
            var r = next.Request;
            TvCompApprovalTitle.Text = $"Muse 请求操作共享标签 [{r.Command}]（账号：{r.AccountName}）";
            TvCompApprovalDetail.Text = r.Description;
            BtnCompApproveTask.Visibility = r.Command == "browser.close" ? Visibility.Collapsed : Visibility.Visible;
            BrowserApprovalBanner.Visibility = Visibility.Visible;
            if (BrowserCompanionBar.Visibility != Visibility.Visible)
                ToggleBrowserCompanionBar(forceVisible: true);
            Activate();
            return;
        }
        BrowserApprovalBanner.Visibility = Visibility.Collapsed;
    }

    private void ResolveActiveBrowserApproval(BrowserBridgeApprovalDecision decision)
    {
        var cur = activeBrowserApproval;
        activeBrowserApproval = null;
        if (cur != null)
        {
            try { cur.CancelReg.Dispose(); } catch { }
            cur.Completion.TrySetResult(decision);
        }
        BrowserApprovalBanner.Visibility = Visibility.Collapsed;
        ShowNextBrowserApprovalIfIdle();
    }

    private void RemoveOrAdvanceBrowserApproval(PendingBrowserApprovalItem item)
    {
        if (ReferenceEquals(activeBrowserApproval, item))
        {
            activeBrowserApproval = null;
            try { item.CancelReg.Dispose(); } catch { }
            BrowserApprovalBanner.Visibility = Visibility.Collapsed;
            ShowNextBrowserApprovalIfIdle();
        }
    }

    private void CancelAllPendingBrowserApprovals()
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(CancelAllPendingBrowserApprovals);
            return;
        }
        if (activeBrowserApproval != null)
        {
            var cur = activeBrowserApproval;
            activeBrowserApproval = null;
            try { cur.CancelReg.Dispose(); } catch { }
            cur.Completion.TrySetResult(BrowserBridgeApprovalDecision.Deny);
        }
        while (browserApprovalQueue.Count > 0)
        {
            var item = browserApprovalQueue.Dequeue();
            try { item.CancelReg.Dispose(); } catch { }
            item.Completion.TrySetResult(BrowserBridgeApprovalDecision.Deny);
        }
        BrowserApprovalBanner.Visibility = Visibility.Collapsed;
    }

    private void OnCompApproveOnceClick(object sender, RoutedEventArgs e)
        => ResolveActiveBrowserApproval(BrowserBridgeApprovalDecision.AllowOnce);

    private void OnCompApproveTaskClick(object sender, RoutedEventArgs e)
        => ResolveActiveBrowserApproval(BrowserBridgeApprovalDecision.AllowForTask);

    private void OnCompRejectActionClick(object sender, RoutedEventArgs e)
        => ResolveActiveBrowserApproval(BrowserBridgeApprovalDecision.Deny);

    // ------------------- 兼容模式观察器 & 多步回传（脱离管理弹窗也可独立运行） ------------------- //

    internal async Task SyncBrowserObserverToActiveHostAsync(bool enabled, bool resetBaseline = false)
    {
        var host = GetActiveMuseWebHost();
        if (browserObservedHost != null && !ReferenceEquals(browserObservedHost, host) && !browserObservedHost.IsDisposed)
        {
            try { await browserObservedHost.SetLocalBrowserObserverEnabledAsync(false); } catch { }
        }
        browserObservedHost = enabled ? host : null;
        if (host != null && !host.IsDisposed)
            await host.SetLocalBrowserObserverEnabledAsync(enabled, cooldownMs: 0, resetBaseline: resetBaseline);
    }

    private void CancelFallbackBrowserAction()
    {
        var cts = Interlocked.Exchange(ref fallbackActionCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private void HandleFallbackMuseActionProposal(long accountId, string rawActionJson)
    {
        if (closing || browserCompanion == null || !browserCompanion.AgentLoopEnabled) return;
        var currentAcct = store.FindById(store.GetCurrentId());
        if (currentAcct == null || currentAcct.Id != accountId) return;

        var parsed = LocalBrowserAgentProtocol.TryParseActionJson(rawActionJson);
        if (parsed == null) return;

        _ = Dispatcher.BeginInvoke(async () =>
        {
            if (closing || !browserCompanion.AgentLoopEnabled) return;
            if (store.GetCurrentId() != accountId || !browserCompanion.CanAccountInvoke(accountId)) return;

            if (parsed.Done && string.IsNullOrEmpty(parsed.Command))
            {
                var doneMsg = string.IsNullOrWhiteSpace(parsed.FinalSummary)
                    ? "Muse 已报告本地浏览器任务完成"
                    : ("Muse 已完成任务：" + parsed.FinalSummary);
                Toast(doneMsg);
                localBrowserWindow?.SetFooterStatus(doneMsg);
                return;
            }

            if (browserCompanion.IsPausedByUser)
            {
                Toast($"已拦截 AI 动作（用户接管中）：{LocalBrowserAgentProtocol.DescribeAction(parsed)}");
                return;
            }

            if (fallbackAutoStepCount >= FallbackMaxAutoStepsPerTask)
            {
                browserCompanion.PauseForUserTakeover($"已达单次自动上限 ({FallbackMaxAutoStepsPerTask} 步)");
                Toast($"已达到单次任务自动上限（{FallbackMaxAutoStepsPerTask} 步），已自动暂停并交回控制权");
                return;
            }

            await ExecuteFallbackActionAndFeedbackAsync(parsed, accountId, currentAcct.Name);
        });
    }

    private async Task ExecuteFallbackActionAndFeedbackAsync(BrowserActionRequest req, long originAccountId, string accountName)
    {
        if (fallbackActionExecuting || closing) return;
        var preHost = GetActiveMuseWebHost();
        if (store.GetCurrentId() != originAccountId || !browserCompanion.CanAccountInvoke(originAccountId)
            || preHost == null || preHost.AccountId != originAccountId)
            return;

        fallbackActionExecuting = true;
        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var prev = Interlocked.Exchange(ref fallbackActionCts, stepCts);
        if (prev != null) { try { prev.Cancel(); } catch { } }

        try
        {
            if (LocalBrowserAgentProtocol.RequiresConfirmation(req.Command, browserCompanion.ApprovalMode)
                && !browserCompanion.IsTaskGrantActive)
            {
                var approvalReq = new BrowserBridgeApprovalRequest(
                    string.IsNullOrEmpty(req.InvokeId) ? Guid.NewGuid().ToString("N") : req.InvokeId,
                    originAccountId,
                    accountName,
                    req.Command,
                    LocalBrowserAgentProtocol.DescribeAction(req) + (string.IsNullOrWhiteSpace(req.Reason) ? "" : $"（{req.Reason}）"),
                    req.Args.GetRawText(),
                    !LocalBrowserAgentProtocol.IsReadOnlyCommand(req.Command));
                var decision = await EnqueueNativeBrowserApprovalAsync(approvalReq, stepCts.Token);
                if (closing || store.GetCurrentId() != originAccountId || !browserCompanion.CanAccountInvoke(originAccountId) || browserCompanion.IsPausedByUser)
                    return;
                if (decision == BrowserBridgeApprovalDecision.Deny)
                {
                    var hostAfterDeny = GetActiveMuseWebHost();
                    if (hostAfterDeny != null && hostAfterDeny.AccountId == originAccountId)
                    {
                        var denied = new BrowserActionResult(false, req.Command, "用户拒绝了本次操作", "{}", Error: "User rejected this action");
                        var fb = LocalBrowserAgentProtocol.BuildObservationFeedbackMessage(denied, fallbackAutoStepCount, FallbackMaxAutoStepsPerTask);
                        await hostAfterDeny.SendMuseChatMessageAsync(fb, autoSubmit: true);
                    }
                    return;
                }
                if (decision == BrowserBridgeApprovalDecision.AllowForTask)
                    browserCompanion.GrantTaskApproval(req.Command);
            }

            fallbackAutoStepCount++;
            localBrowserWindow?.SetStepCounter(fallbackAutoStepCount, FallbackMaxAutoStepsPerTask);
            localBrowserWindow?.SetFooterStatus($"正在执行 AI 指令 #{fallbackAutoStepCount}：{LocalBrowserAgentProtocol.DescribeAction(req)}…");

            var result = await browserCompanion.Cdp.ExecuteCommandAsync(req.Command, req.Args, bypassPauseCheck: false, stepCts.Token);
            localBrowserWindow?.SetDebugOutputJson(result.PayloadJson);
            if (req.Command is "browser.open" or "browser.close" or "browser.switch_tab" or "browser.click")
                await browserCompanion.RefreshTabsAsync(originAccountId, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, ct: stepCts.Token);

            var host = GetActiveMuseWebHost();
            if (host != null && store.GetCurrentId() == originAccountId && host.AccountId == originAccountId
                && !browserCompanion.IsPausedByUser && browserCompanion.AgentLoopEnabled && !stepCts.IsCancellationRequested)
            {
                if (result.ScreenshotPng is { Length: > 0 })
                {
                    var dir = Path.Combine(LocalBrowserCatalog.ProfilesRoot, "screenshots");
                    Directory.CreateDirectory(dir);
                    var pngPath = Path.Combine(dir, $"step_{fallbackAutoStepCount}_{DateTime.Now:HHmmss}.png");
                    await File.WriteAllBytesAsync(pngPath, result.ScreenshotPng, stepCts.Token);
                    PruneCompanionScreenshots(dir, keepMax: 30);
                    await host.FeedFilesAsync(new[] { pngPath });
                }
                var feedback = LocalBrowserAgentProtocol.BuildObservationFeedbackMessage(result, fallbackAutoStepCount, FallbackMaxAutoStepsPerTask);
                await host.SendMuseChatMessageAsync(feedback, autoSubmit: true);
            }
            localBrowserWindow?.SetFooterStatus(result.Ok
                ? $"已完成 #{fallbackAutoStepCount}：{result.Summary}"
                : $"步骤 #{fallbackAutoStepCount} 失败：{result.Error}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!closing) Toast("执行浏览器动作异常：" + ex.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref fallbackActionCts, null, stepCts);
            fallbackActionExecuting = false;
        }
    }

    internal void ResetFallbackStepCounter()
    {
        fallbackAutoStepCount = 0;
        localBrowserWindow?.SetStepCounter(0, FallbackMaxAutoStepsPerTask);
    }

    private AccountWebHost? GetActiveMuseWebHost()
    {
        var cur = store.GetCurrentId();
        return cur > 0 && sessions.Snapshot().TryGetValue(cur, out var h) && !h.IsDisposed ? h : null;
    }

    private static void PruneCompanionScreenshots(string dir, int keepMax)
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
}
