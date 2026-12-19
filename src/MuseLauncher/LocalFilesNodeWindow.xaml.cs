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
/// Windows 端本地文件节点管理与审批窗口（复用 Muse_6.20.0.0-Windows 原生 files.* 协议）：
/// - 管理当前账号与 Muse VM 的 Noise XX 原生节点连接；
/// - 配置目录范围（默认用户目录 ~ + 官方黑名单 / 严格白名单）、屏蔽目录与读/写审批策略；
/// - 实时排队弹出写/改/删审批横幅（允许本次 / 本次任务放行 5 分钟 / 拒绝）；
/// - 提供 13 项指令本地试运行台与透明审计日志。
/// </summary>
public partial class LocalFilesNodeWindow : Window
{
    public sealed class HostBridge
    {
        public required Func<Account?> GetCurrentAccount { get; init; }
        public required Func<LocalFilesNodeConfig> GetConfig { get; init; }
        public required Action<LocalFilesNodeConfig> SaveConfig { get; init; }
        public required Func<Task> ConnectCurrentAccountAsync { get; init; }
        public required Func<Task> DisconnectAsync { get; init; }
        public required Action<string> Toast { get; init; }
    }

    private sealed record PendingApprovalItem(
        LocalFileApprovalRequest Request,
        TaskCompletionSource<LocalFileApprovalDecision> Tcs);

    private readonly MuseFilesNodeClient nodeClient;
    private readonly HostBridge bridge;
    private readonly ThemePalette palette;
    private readonly Queue<PendingApprovalItem> approvalQueue = new();
    private PendingApprovalItem? activeApproval;
    private bool loadingConfig;
    private bool closed;

    public LocalFilesNodeWindow(MuseFilesNodeClient nodeClient, HostBridge bridge, ThemePalette palette)
    {
        InitializeComponent();
        this.nodeClient = nodeClient;
        this.bridge = bridge;
        this.palette = palette;

        ApplyTheme();
        InitControls();
        SelectTab(0);
        SyncStateVisual(nodeClient.State, nodeClient.StatusMessage);
        RebuildAuditVisuals();

        nodeClient.StateChanged += OnNodeStateChanged;
        nodeClient.AuditLogged += OnNodeAuditLogged;

        Closed += (_, _) =>
        {
            closed = true;
            nodeClient.StateChanged -= OnNodeStateChanged;
            nodeClient.AuditLogged -= OnNodeAuditLogged;
            // 若窗口关闭时仍有未处理审批，避免永久挂起调用方，统一返回拒绝
            ResolveAllPendingApprovals(LocalFileApprovalDecision.Deny);
        };
    }

    public void SyncActiveAccountHeader()
    {
        if (closed) return;
        var acct = bridge.GetCurrentAccount();
        TvSubtitle.Text = acct != null
            ? $"当前协同账号：{acct.Name} · 主目录 ~ = {nodeClient.Engine.Policy.HomeDirectory}"
            : $"通过 Noise XX 向 Muse VM 注册原生 13 项 files.* 工具 · 主目录 ~ = {nodeClient.Engine.Policy.HomeDirectory}";
        BtnRevokeTaskGrant.Visibility = nodeClient.IsTaskGrantActive ? Visibility.Visible : Visibility.Collapsed;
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
            TvApprovalTitle.Text = next.Request.IsDestructive
                ? $"⚠ 高危审批：{next.Request.Command}（永久删除不可恢复）"
                : $"待审批本地文件操作：{next.Request.Command}";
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
        BtnRevokeTaskGrant.Visibility = (decision == LocalFileApprovalDecision.AllowForTask || nodeClient.IsTaskGrantActive)
            ? Visibility.Visible : Visibility.Collapsed;
        ShowNextApprovalIfIdle();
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
        nodeClient.RevokeTaskGrant();
        BtnRevokeTaskGrant.Visibility = Visibility.Collapsed;
        TvFooter.Text = "已撤销本次任务放行，后续写入操作将重新弹窗确认。";
    }

    private void OnNodeStateChanged(MuseNodeConnectionState state, string msg)
    {
        if (closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!closed) SyncStateVisual(state, msg);
        });
    }

    private void OnNodeAuditLogged(LocalFileAuditEntry entry)
    {
        if (closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (closed) return;
            InsertAuditEntryVisual(entry);
            TabAudit.Content = $"📋 透明审计日志 ({nodeClient.GetAuditLog().Count})";
            BtnRevokeTaskGrant.Visibility = nodeClient.IsTaskGrantActive ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private void SyncStateVisual(MuseNodeConnectionState state, string msg)
    {
        TvFooter.Text = msg;
        switch (state)
        {
            case MuseNodeConnectionState.Registered:
                TvStatusBadge.Text = $"● 已注册 {nodeClient.RegisteredCommandCount} 项工具";
                TvStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
                BtnConnectToggle.Content = "⏹ 断开文件节点";
                BtnConnectToggle.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
                break;
            case MuseNodeConnectionState.Connecting:
            case MuseNodeConnectionState.Reconnecting:
                TvStatusBadge.Text = state == MuseNodeConnectionState.Connecting ? "◌ 连接中…" : "◌ 重连中…";
                TvStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
                BtnConnectToggle.Content = "⏹ 取消连接";
                BtnConnectToggle.Background = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
                break;
            case MuseNodeConnectionState.Failed:
            case MuseNodeConnectionState.Unpaired:
                TvStatusBadge.Text = state == MuseNodeConnectionState.Unpaired ? "✕ 已被移除配对" : "✕ 连接失败";
                TvStatusBadge.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                BtnConnectToggle.Content = "▶ 重新连接并注册";
                BtnConnectToggle.Background = palette.Accent;
                break;
            default:
                TvStatusBadge.Text = "○ 未连接";
                TvStatusBadge.Foreground = palette.MutedText;
                BtnConnectToggle.Content = "▶ 连接并注册 13 项文件工具";
                BtnConnectToggle.Background = palette.Accent;
                break;
        }
    }

    private async void OnConnectToggleClick(object sender, RoutedEventArgs e)
    {
        BtnConnectToggle.IsEnabled = false;
        try
        {
            if (nodeClient.State is MuseNodeConnectionState.Registered or MuseNodeConnectionState.Connecting or MuseNodeConnectionState.Reconnecting)
                await bridge.DisconnectAsync();
            else
                await bridge.ConnectCurrentAccountAsync();
        }
        finally
        {
            if (!closed) BtnConnectToggle.IsEnabled = true;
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

        foreach (var card in new[] { CardPolicy, CardAllowed, CardBlocked, PaneTester, PaneAudit })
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
    }

    private void InitControls()
    {
        loadingConfig = true;
        try
        {
            ScopeModeCombo.ItemsSource = new[]
            {
                $"用户目录 ~ ({nodeClient.Engine.Policy.HomeDirectory}) + 官方黑名单（默认）",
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
        if (nextApproval != prev.ApprovalMode && nextApproval != LocalFilesApprovalMode.AutoAll)
        {
            nodeClient.RevokeTaskGrant();
            BtnRevokeTaskGrant.Visibility = Visibility.Collapsed;
        }
        cfg.ApprovalMode = nextApproval;
        cfg.AutoConnect = CbAutoConnect.IsChecked == true;
        cfg.ConfirmPermanentDeleteEvenInAuto = CbConfirmDelete.IsChecked == true;
        bridge.SaveConfig(cfg);
        TvFooter.Text = "已保存本地文件节点权限与审批策略。";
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
            RenderFolderLists();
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
                RenderFolderLists();
            });

        RenderFolderPanel(BlockedListPanel, cfg.BlockedFolders,
            emptyHint: "尚未添加额外屏蔽目录（系统目录/凭证/.ssh/浏览器数据已内置强制拦截）。",
            onRemove: path =>
            {
                var next = bridge.GetConfig().Clone();
                next.BlockedFolders.RemoveAll(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
                bridge.SaveConfig(next);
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
    {
        if (TestCmdCombo.SelectedItem is not string cmd) return;
        EtTestArgs.Text = cmd switch
        {
            "files.list" => "{\n  \"path\": \"~\",\n  \"sort\": \"modified_desc\",\n  \"limit\": 10\n}",
            "files.search" => "{\n  \"path\": \"~/Downloads\",\n  \"query\": \"*.pdf\",\n  \"limit\": 10\n}",
            "files.read" => "{\n  \"path\": \"~/notes.txt\",\n  \"offset\": 1,\n  \"limit\": 100\n}",
            "files.write" => "{\n  \"path\": \"~/muse_test.txt\",\n  \"content\": \"Hello from Muse Local Files Node!\"\n}",
            "files.edit" => "{\n  \"path\": \"~/muse_test.txt\",\n  \"old_text\": \"Hello\",\n  \"new_text\": \"Hi\"\n}",
            "files.mkdir" => "{\n  \"path\": \"~/muse_test_dir\",\n  \"create_intermediates\": true\n}",
            "files.rename" => "{\n  \"from_path\": \"~/muse_test.txt\",\n  \"to_path\": \"~/muse_test_renamed.txt\"\n}",
            "files.copy" => "{\n  \"from_path\": \"~/muse_test.txt\",\n  \"to_path\": \"~/muse_test_copy.txt\"\n}",
            "files.trash" => "{\n  \"paths_json\": \"[\\\"~/muse_test.txt\\\"]\"\n}",
            "files.delete" => "{\n  \"paths_json\": \"[\\\"~/muse_test_copy.txt\\\"]\"\n}",
            "files.restore" => "{\n  \"path\": \"~/muse_test.txt\"\n}",
            "files.upload" => "{\n  \"path\": \"~/muse_test.txt\"\n}",
            "files.download" => "{\n  \"vm_path\": \"workspace/report.txt\",\n  \"path\": \"~/Downloads/report.txt\"\n}",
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
            var res = await Task.Run(() => nodeClient.Engine.ExecuteAsync(cmd, args, vmBridge: null));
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
        var log = nodeClient.GetAuditLog();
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
        item.Child = new TextBlock
        {
            Text = $"[{ts}] [{(entry.Ok ? "OK" : "ERR")}] {entry.Command} ({entry.DurationMs}ms) · {entry.TargetPath}\n{entry.Summary}",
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
        var log = nodeClient.GetAuditLog();
        if (log.Count == 0) { TvFooter.Text = "暂无审计日志"; return; }
        var sb = new StringBuilder();
        foreach (var x in log)
            sb.AppendLine($"[{x.TimestampUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}] [{(x.Ok ? "OK" : "ERR")}] {x.Command} ({x.DurationMs}ms) | {x.TargetPath} | {x.Summary}");
        Clipboard.SetText(sb.ToString());
        TvFooter.Text = "已复制全部本地文件节点审计日志。";
    }

    private void OnClearAuditClick(object sender, RoutedEventArgs e)
    {
        nodeClient.ClearAuditLog();
        AuditListPanel.Children.Clear();
        TabAudit.Content = "📋 透明审计日志 (0)";
        TvFooter.Text = "已清空审计日志。";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : (s[..max] + "…");
}
