using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// Windows 端本地文件节点管理与审批窗口（复用 Muse_6.20.0.0-Windows 原生 files.* 协议，支持多账号同时在线）：
/// - 各账号独立 Noise XX 加密隧道、独立代理租约、独立 5 分钟任务放行，切号不断连；
/// - 支持单账号独立连接/断开，以及「全部连接」「全部断开」批量管理；
/// - 配置目录范围（默认用户目录 ~ + 官方黑名单 / 严格白名单）、屏蔽目录与读/写审批策略；
/// - 实时排队弹出标注具体账号的写/改/删审批横幅，并提供 13 项指令本地试运行台与透明审计日志。
/// </summary>
public partial class LocalFilesNodeWindow : Window
{
    public sealed class HostBridge
    {
        public required Func<Account?> GetCurrentAccount { get; init; }
        public required Func<IReadOnlyList<Account>> GetAllAccounts { get; init; }
        public required Func<LocalFilesNodeConfig> GetConfig { get; init; }
        public required Action<LocalFilesNodeConfig> SaveConfig { get; init; }
        public required Func<long, Task> ConnectAccountAsync { get; init; }
        public required Func<long, Task> DisconnectAccountAsync { get; init; }
        public required Func<Task> ConnectAllReadyAsync { get; init; }
        public required Func<Task> DisconnectAllAsync { get; init; }
        public required Action<string> Toast { get; init; }
    }

    private sealed record PendingApprovalItem(
        LocalFileApprovalRequest Request,
        TaskCompletionSource<LocalFileApprovalDecision> Tcs);

    private readonly MuseFilesNodePool nodePool;
    private readonly HostBridge bridge;
    private readonly ThemePalette palette;
    private readonly Queue<PendingApprovalItem> approvalQueue = new();
    private readonly HashSet<long> busyToggleAccounts = new();
    private PendingApprovalItem? activeApproval;
    private bool loadingConfig;
    private bool closed;

    public LocalFilesNodeWindow(MuseFilesNodePool nodePool, HostBridge bridge, ThemePalette palette)
    {
        InitializeComponent();
        this.nodePool = nodePool;
        this.bridge = bridge;
        this.palette = palette;

        ApplyTheme();
        InitControls();
        SelectTab(0);
        SyncPoolVisuals(null);
        RebuildAuditVisuals();

        nodePool.AccountStateChanged += OnAccountStateChanged;
        nodePool.AccountTaskGrantChanged += OnAccountTaskGrantChanged;
        nodePool.AuditLogged += OnNodeAuditLogged;

        Closed += (_, _) =>
        {
            closed = true;
            nodePool.AccountStateChanged -= OnAccountStateChanged;
            nodePool.AccountTaskGrantChanged -= OnAccountTaskGrantChanged;
            nodePool.AuditLogged -= OnNodeAuditLogged;
            ResolveAllPendingApprovals(LocalFileApprovalDecision.Deny);
        };
    }

    public void SyncActiveAccountHeader()
    {
        if (closed) return;
        var acct = bridge.GetCurrentAccount();
        var cfg = bridge.GetConfig();
        string scopeDesc;
        if (cfg.ScopeMode == LocalFilesScopeMode.AllowlistOnly)
        {
            scopeDesc = cfg.AllowedFolders.Count > 0
                ? $"严格白名单：{string.Join("；", cfg.AllowedFolders.Take(3))}{(cfg.AllowedFolders.Count > 3 ? $" 等 {cfg.AllowedFolders.Count} 个目录" : "")}"
                : "严格白名单：尚未添加授权目录";
        }
        else
        {
            scopeDesc = $"主目录 ~ = {nodePool.Engine.Policy.HomeDirectory}";
        }
        TvSubtitle.Text = acct != null
            ? $"当前焦点账号：{acct.Name} · {scopeDesc}"
            : $"各账号独立代理并行注册 13 项原生 files.* 工具 · {scopeDesc}";
        SyncPoolVisuals(null);
    }

    public Task<LocalFileApprovalDecision> EnqueueApprovalAsync(LocalFileApprovalRequest req, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<LocalFileApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new PendingApprovalItem(req, tcs);
        CancellationTokenRegistration reg = default;
        if (ct.CanBeCanceled)
        {
            reg = ct.Register(() =>
            {
                if (tcs.TrySetResult(LocalFileApprovalDecision.Deny))
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (closed) return;
                        if (ReferenceEquals(activeApproval, item))
                        {
                            activeApproval = null;
                            ShowNextApprovalIfIdle();
                        }
                    });
                }
            });
            _ = tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (closed || tcs.Task.IsCompleted)
            {
                tcs.TrySetResult(LocalFileApprovalDecision.Deny);
                return;
            }
            approvalQueue.Enqueue(item);
            ShowNextApprovalIfIdle();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        });

        return tcs.Task;
    }

    private void ShowNextApprovalIfIdle()
    {
        if (activeApproval != null) return;
        while (approvalQueue.Count > 0)
        {
            var next = approvalQueue.Dequeue();
            if (next.Tcs.Task.IsCompleted) continue;
            activeApproval = next;
            var acctTag = string.IsNullOrWhiteSpace(next.Request.AccountName)
                ? "" : $"[{next.Request.AccountName}] ";
            TvApprovalTitle.Text = next.Request.IsDestructive
                ? $"⚠ 高危审批 · {acctTag}{next.Request.Command}（永久删除不可恢复）"
                : $"待审批本地文件操作 · {acctTag}{next.Request.Command}";
            TvApprovalDetail.Text = $"{next.Request.ActionSummary}\n参数：{Truncate(next.Request.Detail, 300)}";
            BtnApproveTask.Visibility = next.Request.IsDestructive ? Visibility.Collapsed : Visibility.Visible;
            ApprovalBanner.Visibility = Visibility.Visible;
            return;
        }
        ApprovalBanner.Visibility = Visibility.Collapsed;
    }

    private void ResolveActiveApproval(LocalFileApprovalDecision decision)
    {
        var cur = activeApproval;
        activeApproval = null;
        if (cur != null) cur.Tcs.TrySetResult(decision);
        BtnRevokeTaskGrant.Visibility = (decision == LocalFileApprovalDecision.AllowForTask || nodePool.AnyTaskGrantActive)
            ? Visibility.Visible : Visibility.Collapsed;
        ShowNextApprovalIfIdle();
        RenderAccountsPanel();
    }

    private void ResolveAllPendingApprovals(LocalFileApprovalDecision decision)
    {
        if (activeApproval != null)
        {
            activeApproval.Tcs.TrySetResult(decision);
            activeApproval = null;
        }
        while (approvalQueue.Count > 0)
            approvalQueue.Dequeue().Tcs.TrySetResult(decision);
    }

    private void OnApproveOnceClick(object sender, RoutedEventArgs e) => ResolveActiveApproval(LocalFileApprovalDecision.AllowOnce);
    private void OnApproveTaskClick(object sender, RoutedEventArgs e) => ResolveActiveApproval(LocalFileApprovalDecision.AllowForTask);
    private void OnDenyActionClick(object sender, RoutedEventArgs e) => ResolveActiveApproval(LocalFileApprovalDecision.Deny);

    private void OnRevokeTaskGrantClick(object sender, RoutedEventArgs e)
    {
        nodePool.RevokeAllTaskGrants();
        BtnRevokeTaskGrant.Visibility = Visibility.Collapsed;
        RenderAccountsPanel();
        TvFooter.Text = "已撤销全部账号的本次任务放行，后续写入操作将重新弹窗确认。";
    }

    private void OnAccountStateChanged(long accountId, MuseNodeConnectionState state, string msg)
    {
        if (closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (closed) return;
            var acct = bridge.GetAllAccounts().FirstOrDefault(a => a.Id == accountId);
            var prefix = acct != null ? $"[{acct.Name}] " : "";
            SyncPoolVisuals(string.IsNullOrWhiteSpace(msg) ? null : prefix + msg);
        });
    }

    private void OnAccountTaskGrantChanged(long accountId)
    {
        if (closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (closed) return;
            BtnRevokeTaskGrant.Visibility = nodePool.AnyTaskGrantActive ? Visibility.Visible : Visibility.Collapsed;
            RenderAccountsPanel();
        });
    }

    private void OnNodeAuditLogged(LocalFileAuditEntry entry)
    {
        if (closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (closed) return;
            InsertAuditEntryVisual(entry);
            TabAudit.Content = $"📋 透明审计日志 ({nodePool.GetAuditLog().Count})";
            BtnRevokeTaskGrant.Visibility = nodePool.AnyTaskGrantActive ? Visibility.Visible : Visibility.Collapsed;
            RenderAccountsPanel();
        });
    }

    private void SyncPoolVisuals(string? footerMsg)
    {
        if (!string.IsNullOrWhiteSpace(footerMsg))
            TvFooter.Text = footerMsg;

        var accounts = bridge.GetAllAccounts();
        var regCount = nodePool.RegisteredCount;
        var activeCount = nodePool.ActiveCount;

        if (regCount > 0)
        {
            TvStatusBadge.Text = $"● {regCount}/{accounts.Count} 个账号在线";
            TvStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        }
        else if (activeCount > 0)
        {
            TvStatusBadge.Text = $"◌ {activeCount} 个账号连接中…";
            TvStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
        }
        else
        {
            TvStatusBadge.Text = $"○ 0/{accounts.Count} 个账号在线";
            TvStatusBadge.Foreground = palette.MutedText;
        }

        BtnDisconnectAll.Visibility = activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnRevokeTaskGrant.Visibility = nodePool.AnyTaskGrantActive ? Visibility.Visible : Visibility.Collapsed;
        TvAccountsSummary.Text = regCount > 0
            ? $"已同时在线 {regCount} 个账号 · 每账号独立代理与隔离隧道"
            : "支持多账号同时在线 · 切号不断连";

        RenderAccountsPanel();
    }

    private void RenderAccountsPanel()
    {
        AccountsListPanel.Children.Clear();
        var accounts = bridge.GetAllAccounts();
        var currentId = bridge.GetCurrentAccount()?.Id ?? -1;

        if (accounts.Count == 0)
        {
            AccountsListPanel.Children.Add(new TextBlock
            {
                Text = "尚未创建任何 Muse 账号，请先在主窗口添加账号。",
                Foreground = palette.MutedText,
                FontSize = 12,
                Margin = new Thickness(2, 4, 2, 4),
            });
            return;
        }

        foreach (var acct in accounts)
        {
            var st = nodePool.GetState(acct.Id);
            var msg = nodePool.GetStatusMessage(acct.Id);
            var client = nodePool.GetClient(acct.Id);
            var isActive = st is MuseNodeConnectionState.Registered
                or MuseNodeConnectionState.Connecting
                or MuseNodeConnectionState.Reconnecting;

            var (dot, statusBrush) = st switch
            {
                MuseNodeConnectionState.Registered => ("● 已注册", new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99))),
                MuseNodeConnectionState.Connecting => ("◌ 连接中", new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24))),
                MuseNodeConnectionState.Reconnecting => ("◌ 重连中", new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24))),
                MuseNodeConnectionState.Failed => ("✕ 失败", new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))),
                MuseNodeConnectionState.Unpaired => ("✕ 已解绑", new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))),
                _ => ("○ 未连接", palette.MutedText),
            };

            var row = new Border
            {
                Background = palette.SurfaceBg,
                BorderBrush = acct.Id == currentId ? palette.Accent : palette.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 6),
            };

            var dock = new DockPanel { LastChildFill = true };

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            DockPanel.SetDock(actions, Dock.Right);

            if (client is { IsTaskGrantActive: true })
            {
                var acctIdForRevoke = acct.Id;
                var btnRevoke = new Button
                {
                    Content = "撤销放行",
                    Style = (Style)Resources["LfBtn"],
                    Padding = new Thickness(8, 4, 8, 4),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 6, 0),
                    Background = palette.ButtonBg,
                    Foreground = palette.Foreground,
                };
                btnRevoke.Click += (_, _) =>
                {
                    nodePool.RevokeTaskGrant(acctIdForRevoke);
                    SyncPoolVisuals($"[{acct.Name}] 已撤销本次任务放行");
                };
                actions.Children.Add(btnRevoke);
            }

            var targetId = acct.Id;
            var isBusy = busyToggleAccounts.Contains(targetId);
            var btnToggle = new Button
            {
                Content = isActive ? "⏹ 断开" : "▶ 连接",
                Style = (Style)Resources["LfBtn"],
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                IsEnabled = !isBusy,
                Background = isActive
                    ? new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26))
                    : palette.Accent,
                Foreground = Brushes.White,
            };
            btnToggle.Click += async (_, _) =>
            {
                if (!busyToggleAccounts.Add(targetId)) return;
                btnToggle.IsEnabled = false;
                try
                {
                    if (nodePool.IsAccountActive(targetId))
                        await bridge.DisconnectAccountAsync(targetId);
                    else
                        await bridge.ConnectAccountAsync(targetId);
                }
                catch (Exception ex)
                {
                    if (!closed) TvFooter.Text = $"[{acct.Name}] 操作失败：{ex.Message}";
                }
                finally
                {
                    busyToggleAccounts.Remove(targetId);
                    if (!closed) RenderAccountsPanel();
                }
            };
            actions.Children.Add(btnToggle);
            dock.Children.Add(actions);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
            titleLine.Children.Add(new TextBlock
            {
                Text = acct.Name,
                Foreground = palette.Foreground,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (acct.Id == currentId)
            {
                titleLine.Children.Add(new Border
                {
                    Background = palette.RowActiveBg,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = "当前",
                        FontSize = 10.5,
                        Foreground = palette.Accent,
                        FontWeight = FontWeights.SemiBold,
                    },
                });
            }
            titleLine.Children.Add(new TextBlock
            {
                Text = $"  {dot}",
                Foreground = statusBrush,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
            });
            info.Children.Add(titleLine);

            var proxyBrief = string.IsNullOrWhiteSpace(acct.Proxy)
                ? (acct.ForceProxy ? "强制代理(未配置·已阻断)" : "直连")
                : "独立代理";
            info.Children.Add(new TextBlock
            {
                Text = $"{proxyBrief} · {msg}",
                Foreground = palette.MutedText,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0),
                ToolTip = msg,
            });

            dock.Children.Add(info);
            row.Child = dock;
            AccountsListPanel.Children.Add(row);
        }
    }

    private async void OnConnectAllClick(object sender, RoutedEventArgs e)
    {
        BtnConnectAll.IsEnabled = false;
        try
        {
            await bridge.ConnectAllReadyAsync();
        }
        catch (Exception ex)
        {
            if (!closed) TvFooter.Text = "批量连接失败：" + ex.Message;
        }
        finally
        {
            if (!closed) BtnConnectAll.IsEnabled = true;
        }
    }

    private async void OnDisconnectAllClick(object sender, RoutedEventArgs e)
    {
        BtnDisconnectAll.IsEnabled = false;
        try
        {
            await bridge.DisconnectAllAsync();
        }
        catch (Exception ex)
        {
            if (!closed) TvFooter.Text = "全部断开失败：" + ex.Message;
        }
        finally
        {
            if (!closed) BtnDisconnectAll.IsEnabled = true;
        }
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        Foreground = palette.Foreground;
        Resources["LfComboPopupBg"] = palette.CardBg;
        Resources["LfComboHoverBg"] = palette.RowActiveBg;
        Resources["LfComboText"] = palette.Foreground;

        TvTitle.Foreground = palette.Foreground;
        TvSubtitle.Foreground = palette.MutedText;
        TvFooter.Foreground = palette.MutedText;
        LblAccountsHeader.Foreground = palette.Foreground;
        TvAccountsSummary.Foreground = palette.MutedText;
        LblPolicyHeader.Foreground = palette.Foreground;
        LblScopeMode.Foreground = palette.MutedText;
        LblApprovalMode.Foreground = palette.MutedText;
        LblAllowed.Foreground = palette.Foreground;
        LblBlocked.Foreground = palette.Foreground;
        LblTestHint.Foreground = palette.MutedText;
        LblAuditTitle.Foreground = palette.Foreground;
        TvSafetyHint.Foreground = palette.MutedText;
        CbAutoConnect.Foreground = palette.SecondaryText;
        CbConfirmDelete.Foreground = palette.SecondaryText;

        foreach (var card in new[] { CardAccounts, CardPolicy, CardAllowed, CardBlocked, PaneTester, PaneAudit })
        {
            card.Background = palette.CardBg;
            card.BorderBrush = palette.BorderBrush;
        }
        foreach (var tb in new[] { EtTestArgs, EtTestOutput })
        {
            tb.Background = palette.InputBg;
            tb.Foreground = palette.Foreground;
            tb.CaretBrush = palette.Foreground;
            tb.BorderBrush = palette.BorderBrush;
        }
        foreach (var cb in new[] { ScopeModeCombo, ApprovalModeCombo, TestCmdCombo })
        {
            cb.Background = palette.InputBg;
            cb.Foreground = palette.Foreground;
            cb.BorderBrush = palette.BorderBrush;
        }
        foreach (var btn in new[] { BtnAddAllowed, BtnAddBlocked, BtnCopyAudit, BtnClearAudit, BtnRevokeTaskGrant })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        StatusPill.Background = palette.SurfaceBg;
        BtnConnectAll.Background = palette.Accent;
    }

    private void InitControls()
    {
        loadingConfig = true;
        try
        {
            ScopeModeCombo.ItemsSource = new[]
            {
                $"用户目录 ~ ({nodePool.Engine.Policy.HomeDirectory}) + 官方黑名单（默认）",
                "严格白名单模式（仅允许下方添加的授权目录）",
            };
            ApprovalModeCombo.ItemsSource = new[]
            {
                "读/列/搜索自动放行 · 写/改/删弹窗确认（默认）",
                "授权范围内全自动执行",
                "每次文件操作（含列表与读取）均弹窗确认",
            };

            var cfg = bridge.GetConfig();
            ScopeModeCombo.SelectedIndex = cfg.ScopeMode == LocalFilesScopeMode.AllowlistOnly ? 1 : 0;
            ApprovalModeCombo.SelectedIndex = cfg.ApprovalMode switch
            {
                LocalFilesApprovalMode.AutoAll => 1,
                LocalFilesApprovalMode.ConfirmAll => 2,
                _ => 0,
            };
            CbAutoConnect.IsChecked = cfg.AutoConnect;
            CbConfirmDelete.IsChecked = cfg.ConfirmPermanentDeleteEvenInAuto;

            TestCmdCombo.ItemsSource = LocalFilesCommandEngine.AllCommandNames;
            TestCmdCombo.SelectedIndex = 0;

            RenderFolderLists();
        }
        finally
        {
            loadingConfig = false;
        }
    }

    private void OnConfigChanged(object sender, RoutedEventArgs e)
    {
        if (loadingConfig) return;
        var prev = bridge.GetConfig();
        var cfg = prev.Clone();
        cfg.ScopeMode = ScopeModeCombo.SelectedIndex == 1
            ? LocalFilesScopeMode.AllowlistOnly
            : LocalFilesScopeMode.UserHomeWithDenylist;
        var nextApproval = ApprovalModeCombo.SelectedIndex switch
        {
            1 => LocalFilesApprovalMode.AutoAll,
            2 => LocalFilesApprovalMode.ConfirmAll,
            _ => LocalFilesApprovalMode.ConfirmWrites,
        };
        var scopeRelaxed = prev.ScopeMode == LocalFilesScopeMode.AllowlistOnly
            && cfg.ScopeMode == LocalFilesScopeMode.UserHomeWithDenylist;
        if ((nextApproval != prev.ApprovalMode && nextApproval != LocalFilesApprovalMode.AutoAll) || scopeRelaxed)
        {
            nodePool.RevokeAllTaskGrants();
            BtnRevokeTaskGrant.Visibility = Visibility.Collapsed;
        }
        cfg.ApprovalMode = nextApproval;
        cfg.AutoConnect = CbAutoConnect.IsChecked == true;
        cfg.ConfirmPermanentDeleteEvenInAuto = CbConfirmDelete.IsChecked == true;
        bridge.SaveConfig(cfg);
        var scopeChanged = cfg.ScopeMode != prev.ScopeMode;
        SyncActiveAccountHeader();
        RenderFolderLists();
        if (scopeChanged)
        {
            ApplyDefaultTestArgsForSelectedCommand();
            if (nodePool.ActiveCount > 0)
                _ = nodePool.ReregisterAllCapabilitiesAsync();
            TvFooter.Text = "已保存本地文件节点权限与审批策略，并同步到全部在线账号。";
        }
        else
        {
            TvFooter.Text = "已保存本地文件节点审批与自动连接策略。";
        }
    }

    private void OnAddAllowedClick(object sender, RoutedEventArgs e)
    {
        var dir = PickFolder("选择允许 Muse AI 访问的本地文件夹");
        if (string.IsNullOrEmpty(dir)) return;
        var cfg = bridge.GetConfig().Clone();
        if (!cfg.AllowedFolders.Any(x => string.Equals(x, dir, StringComparison.OrdinalIgnoreCase)))
        {
            cfg.AllowedFolders.Add(dir);
            bridge.SaveConfig(cfg);
            // 放宽访问目录时自动撤销既有 5 分钟任务放行，避免旧授权静默扩散至新目录
            nodePool.RevokeAllTaskGrants();
            SyncActiveAccountHeader();
            RenderFolderLists();
            ApplyDefaultTestArgsForSelectedCommand();
            if (nodePool.ActiveCount > 0)
                _ = nodePool.ReregisterAllCapabilitiesAsync();
        }
    }

    private void OnAddBlockedClick(object sender, RoutedEventArgs e)
    {
        var dir = PickFolder("选择禁止 Muse AI 访问的屏蔽文件夹");
        if (string.IsNullOrEmpty(dir)) return;
        var cfg = bridge.GetConfig().Clone();
        if (!cfg.BlockedFolders.Any(x => string.Equals(x, dir, StringComparison.OrdinalIgnoreCase)))
        {
            cfg.BlockedFolders.Add(dir);
            bridge.SaveConfig(cfg);
            RenderFolderLists();
        }
    }

    private string? PickFolder(string title)
    {
        var dlg = new OpenFolderDialog { Title = title };
        return dlg.ShowDialog(this) == true ? LocalFilesPolicy.NormalizeDir(dlg.FolderName) : null;
    }

    private void RenderFolderLists()
    {
        var cfg = bridge.GetConfig().Clone();
        RenderFolderPanel(AllowedListPanel, cfg.AllowedFolders,
            emptyHint: cfg.ScopeMode == LocalFilesScopeMode.AllowlistOnly
                ? "当前为严格白名单模式，请至少添加一个授权目录。"
                : "默认已覆盖用户目录 ~；可在此额外添加其他盘符的工作目录。",
            onRemove: path =>
            {
                var next = bridge.GetConfig().Clone();
                next.AllowedFolders.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
                bridge.SaveConfig(next);
                SyncActiveAccountHeader();
                RenderFolderLists();
                ApplyDefaultTestArgsForSelectedCommand();
                if (nodePool.ActiveCount > 0)
                    _ = nodePool.ReregisterAllCapabilitiesAsync();
            });

        RenderFolderPanel(BlockedListPanel, cfg.BlockedFolders,
            emptyHint: "尚未添加额外屏蔽目录（系统目录/凭证/.ssh/浏览器数据已内置强制拦截）。",
            onRemove: path =>
            {
                var next = bridge.GetConfig().Clone();
                next.BlockedFolders.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
                bridge.SaveConfig(next);
                // 移除屏蔽目录属于放宽边界，撤销既有 5 分钟任务放行
                nodePool.RevokeAllTaskGrants();
                SyncActiveAccountHeader();
                RenderFolderLists();
            });
    }

    private void RenderFolderPanel(StackPanel panel, List<string> items, string emptyHint, Action<string> onRemove)
    {
        panel.Children.Clear();
        if (items.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = emptyHint,
                Foreground = palette.MutedText,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 6, 2, 6),
            });
            return;
        }
        foreach (var path in items)
        {
            var row = new Border
            {
                Background = palette.SurfaceBg,
                BorderBrush = palette.BorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 5, 6, 5),
                Margin = new Thickness(0, 0, 0, 5),
            };
            var dock = new DockPanel();
            var del = new Button
            {
                Content = "移除",
                Style = (Style)Resources["LfBtn"],
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11,
                Background = palette.ButtonBg,
                Foreground = palette.Foreground,
            };
            del.Click += (_, _) => onRemove(path);
            DockPanel.SetDock(del, Dock.Right);
            dock.Children.Add(del);

            dock.Children.Add(new TextBlock
            {
                Text = path,
                Foreground = palette.Foreground,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 6, 0),
                ToolTip = path,
            });
            row.Child = dock;
            panel.Children.Add(row);
        }
    }

    private void SelectTab(int idx)
    {
        var tabs = new[] { TabPolicy, TabTester, TabAudit };
        var panes = new UIElement[] { PanePolicy, PaneTester, PaneAudit };
        for (var i = 0; i < tabs.Length; i++)
        {
            var sel = i == idx;
            panes[i].Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
            tabs[i].Background = sel ? palette.Accent : palette.ButtonBg;
            tabs[i].Foreground = sel ? Brushes.White : palette.SecondaryText;
        }
    }

    private void OnTabPolicyClick(object sender, RoutedEventArgs e) => SelectTab(0);
    private void OnTabTesterClick(object sender, RoutedEventArgs e) => SelectTab(1);
    private void OnTabAuditClick(object sender, RoutedEventArgs e) => SelectTab(2);

    private void OnTestCmdChanged(object sender, SelectionChangedEventArgs e)
        => ApplyDefaultTestArgsForSelectedCommand();

    private void ApplyDefaultTestArgsForSelectedCommand()
    {
        if (TestCmdCombo.SelectedItem is not string cmd) return;
        var cfg = bridge.GetConfig();
        var useAllowRoot = cfg.ScopeMode == LocalFilesScopeMode.AllowlistOnly && cfg.AllowedFolders.Count > 0;
        var rawRoot = useAllowRoot ? cfg.AllowedFolders[0].Trim() : "~";
        var root = useAllowRoot
            ? (rawRoot.Length > 3 ? rawRoot.TrimEnd('\\', '/') : rawRoot)
            : "~";
        var sep = useAllowRoot ? "\\" : "/";
        string J(string p) => JsonSerializer.Serialize(p);
        string Child(string name) => root.EndsWith('\\') || root.EndsWith('/') ? (root + name) : (root + sep + name);
        string PathsArr(string item) => JsonSerializer.Serialize(JsonSerializer.Serialize(new[] { item }));

        EtTestArgs.Text = cmd switch
        {
            "files.list" => $"{{\n  \"path\": {J(root)},\n  \"sort\": \"modified_desc\",\n  \"limit\": 10\n}}",
            "files.search" => $"{{\n  \"path\": {J(useAllowRoot ? root : "~/Downloads")},\n  \"query\": \"*\",\n  \"limit\": 10\n}}",
            "files.read" => $"{{\n  \"path\": {J(Child("notes.txt"))},\n  \"offset\": 1,\n  \"limit\": 100\n}}",
            "files.write" => $"{{\n  \"path\": {J(Child("muse_test.txt"))},\n  \"content\": \"Hello from Muse Local Files Node!\"\n}}",
            "files.edit" => $"{{\n  \"path\": {J(Child("muse_test.txt"))},\n  \"old_text\": \"Hello\",\n  \"new_text\": \"Hi\"\n}}",
            "files.mkdir" => $"{{\n  \"path\": {J(Child("muse_test_dir"))},\n  \"create_intermediates\": true\n}}",
            "files.rename" => $"{{\n  \"from_path\": {J(Child("muse_test.txt"))},\n  \"to_path\": {J(Child("muse_test_renamed.txt"))}\n}}",
            "files.copy" => $"{{\n  \"from_path\": {J(Child("muse_test.txt"))},\n  \"to_path\": {J(Child("muse_test_copy.txt"))}\n}}",
            "files.trash" => $"{{\n  \"paths_json\": {PathsArr(Child("muse_test.txt"))}\n}}",
            "files.delete" => $"{{\n  \"paths_json\": {PathsArr(Child("muse_test_copy.txt"))}\n}}",
            "files.restore" => $"{{\n  \"path\": {J(Child("muse_test.txt"))}\n}}",
            "files.upload" => $"{{\n  \"path\": {J(Child("muse_test.txt"))}\n}}",
            "files.download" => $"{{\n  \"vm_path\": \"workspace/report.txt\",\n  \"path\": {J(useAllowRoot ? Child("report.txt") : "~/Downloads/report.txt")}\n}}",
            _ => "{}",
        };
    }

    private async void OnRunTestClick(object sender, RoutedEventArgs e)
    {
        if (TestCmdCombo.SelectedItem is not string cmd) return;
        BtnRunTest.IsEnabled = false;
        try
        {
            var raw = string.IsNullOrWhiteSpace(EtTestArgs.Text) ? "{}" : EtTestArgs.Text.Trim();
            var args = JsonNode.Parse(raw) as JsonObject ?? new JsonObject();
            var res = await Task.Run(() => nodePool.Engine.ExecuteAsync(cmd, args, vmBridge: null));
            var outObj = MuseNodeProtocol.BuildInvokeResultPayload("local-test", "test-" + Guid.NewGuid().ToString("N")[..8], cmd, res);
            EtTestOutput.Text = outObj.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            TvFooter.Text = res.Ok ? $"本地试运行成功：{res.Summary}" : $"本地试运行拦截/失败：{res.ErrorCode} — {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            EtTestOutput.Text = "JSON 参数或执行错误：\n" + ex.Message;
        }
        finally
        {
            if (!closed) BtnRunTest.IsEnabled = true;
        }
    }

    private void RebuildAuditVisuals()
    {
        AuditListPanel.Children.Clear();
        var log = nodePool.GetAuditLog();
        foreach (var e in log) InsertAuditEntryVisual(e);
        TabAudit.Content = $"📋 透明审计日志 ({log.Count})";
    }

    private void InsertAuditEntryVisual(LocalFileAuditEntry entry)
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
        var acctTag = string.IsNullOrWhiteSpace(entry.AccountName) ? "" : $"[{entry.AccountName}] ";
        item.Child = new TextBlock
        {
            Text = $"[{ts}] [{(entry.Ok ? "OK" : "ERR")}] {acctTag}{entry.Command} ({entry.DurationMs}ms) · {entry.TargetPath}\n{entry.Summary}",
            Foreground = entry.Ok ? palette.Foreground : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        };
        AuditListPanel.Children.Insert(0, item);
        if (AuditListPanel.Children.Count > 200)
            AuditListPanel.Children.RemoveAt(AuditListPanel.Children.Count - 1);
    }

    private void OnCopyAuditClick(object sender, RoutedEventArgs e)
    {
        var log = nodePool.GetAuditLog();
        if (log.Count == 0) { TvFooter.Text = "暂无审计日志"; return; }
        var sb = new StringBuilder();
        foreach (var x in log)
        {
            var acctTag = string.IsNullOrWhiteSpace(x.AccountName) ? "" : $"[{x.AccountName}] ";
            sb.AppendLine($"[{x.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}] [{(x.Ok ? "OK" : "ERR")}] {acctTag}{x.Command} ({x.DurationMs}ms) | {x.TargetPath} | {x.Summary}");
        }
        Clipboard.SetText(sb.ToString());
        TvFooter.Text = "已复制全部账号的本地文件节点审计日志。";
    }

    private void OnClearAuditClick(object sender, RoutedEventArgs e)
    {
        nodePool.ClearAuditLog();
        AuditListPanel.Children.Clear();
        TabAudit.Content = "📋 透明审计日志 (0)";
        TvFooter.Text = "已清空审计日志。";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : (s[..max] + "…");
}
