using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// Windows WPF 代理订阅管理与节点匹配选择弹窗（与 Android 版交互一致，DPAPI 加密敏感订阅凭据）。
/// </summary>
public static class ProxySubscriptionDialogs
{
    private const string DpapiPrefix = "DPAPI1:";

    public static ProxySubscriptionStore CreateDefaultStore()
    {
        var kv = new FileKeyValueStore(ProxySubscriptionStore.DefaultStorePath);
        return new ProxySubscriptionStore(kv, ProtectDpapi, UnprotectDpapi);
    }

    private static string ProtectDpapi(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            var raw = Encoding.UTF8.GetBytes(plain);
            var enc = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            return DpapiPrefix + Convert.ToBase64String(enc);
        }
        catch { return plain; }
    }

    private static string UnprotectDpapi(string stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
            return stored;
        try
        {
            var enc = Convert.FromBase64String(stored[DpapiPrefix.Length..]);
            var raw = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch { return ""; }
    }

    public static void ShowManageDialog(
        Window owner,
        ProxySubscriptionStore subStore,
        AccountsStore accountsStore,
        string? currentProxy,
        ThemePalette palette,
        Action? onChanged = null)
    {
        subStore.Reload();
        var win = new Window
        {
            Title = Strings.IsChinese ? "代理订阅管理（sing-box）" : "Proxy Subscriptions (sing-box)",
            Width = 580,
            Height = 540,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = palette.DrawerBg,
            ResizeMode = ResizeMode.CanResize,
        };
        using var dialogCts = new CancellationTokenSource();
        win.Closed += (_, _) => { try { dialogCts.Cancel(); } catch { } };

        var root = new DockPanel { Margin = new Thickness(16) };

        var topBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(topBar, Dock.Top);
        var btnAdd = MakeBtn(Strings.IsChinese ? "+ 添加订阅 / 节点" : "+ Add Subscription", palette, accent: true);
        var btnRefreshAll = MakeBtn(Strings.IsChinese ? "全部刷新" : "Refresh All", palette, accent: false);
        btnRefreshAll.Margin = new Thickness(8, 0, 0, 0);
        topBar.Children.Add(btnAdd);
        topBar.Children.Add(btnRefreshAll);
        root.Children.Add(topBar);

        var kernelCard = new Border
        {
            Background = palette.CardBg,
            BorderBrush = palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 10),
        };
        var kernelDock = new DockPanel { LastChildFill = true };
        var kernelBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(kernelBtns, Dock.Right);
        var btnDownloadKernel = MakeBtn(
            Strings.IsChinese ? $"下载官方 v{SingBoxProcessBridge.RecommendedVersion}" : $"Download v{SingBoxProcessBridge.RecommendedVersion}",
            palette, accent: true);
        btnDownloadKernel.Padding = new Thickness(10, 5, 10, 5);
        btnDownloadKernel.FontSize = 11.5;
        var btnImportKernel = MakeBtn(Strings.IsChinese ? "导入本地" : "Import .exe", palette, accent: false);
        btnImportKernel.Padding = new Thickness(10, 5, 10, 5);
        btnImportKernel.FontSize = 11.5;
        btnImportKernel.Margin = new Thickness(6, 0, 0, 0);
        kernelBtns.Children.Add(btnDownloadKernel);
        kernelBtns.Children.Add(btnImportKernel);
        kernelDock.Children.Add(kernelBtns);

        var kernelHint = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        kernelDock.Children.Add(kernelHint);
        kernelCard.Child = kernelDock;
        DockPanel.SetDock(kernelCard, Dock.Top);
        root.Children.Add(kernelCard);

        void RefreshKernelUi()
        {
            if (MuseBoxNativeBridge.IsAvailable)
            {
                var ver = MuseBoxNativeBridge.GetVersion();
                var verTag = string.IsNullOrWhiteSpace(ver) ? "" : $" v{ver}";
                kernelHint.Text = Strings.IsChinese
                    ? $"● 内置进程引擎 muse_box.dll{verTag} 已就绪（零子进程 · 零临时配置 · 无 VPN 本地桥接）"
                    : $"● Embedded muse_box.dll{verTag} ready (in-process, no-VPN local bridge)";
                kernelHint.Foreground = palette.Accent;
                kernelHint.ToolTip = MuseBoxNativeBridge.LoadedPath;
                kernelBtns.Visibility = Visibility.Collapsed;
                return;
            }
            kernelBtns.Visibility = Visibility.Visible;
            var exe = SingBoxProcessBridge.FindExecutable();
            if (exe != null)
            {
                kernelHint.Text = Strings.IsChinese
                    ? "● 外部 sing-box.exe 已就绪（每账号独立无 VPN 本地桥接）"
                    : "● External sing-box.exe ready (per-account no-VPN local bridge)";
                kernelHint.Foreground = palette.Accent;
                kernelHint.ToolTip = exe;
                btnDownloadKernel.Content = Strings.IsChinese ? "重下内核" : "Reinstall";
                btnDownloadKernel.Background = palette.ButtonBg;
                btnDownloadKernel.Foreground = palette.Foreground;
            }
            else
            {
                kernelHint.Text = Strings.IsChinese
                    ? "○ 当前开发构建未内置 muse_box.dll，可按需下载官方 sing-box（SHA-256 校验）或导入本地内核；HTTP/SOCKS5 已可直接用"
                    : "○ Embedded muse_box.dll not found in this dev build; download verified sing-box or import .exe (HTTP/SOCKS5 ready)";
                kernelHint.Foreground = palette.MutedText;
                kernelHint.ToolTip = SingBoxProcessBridge.ManagedKernelPath;
                btnDownloadKernel.Content = Strings.IsChinese
                    ? $"下载官方 v{SingBoxProcessBridge.RecommendedVersion}"
                    : $"Download v{SingBoxProcessBridge.RecommendedVersion}";
                btnDownloadKernel.Background = palette.Accent;
                btnDownloadKernel.Foreground = Brushes.White;
            }
        }
        RefreshKernelUi();

        var statusLine = new TextBlock
        {
            Foreground = palette.MutedText,
            FontSize = 11.5,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        DockPanel.SetDock(statusLine, Dock.Bottom);
        root.Children.Add(statusLine);

        btnDownloadKernel.Click += async (_, _) =>
        {
            btnDownloadKernel.IsEnabled = false;
            btnImportKernel.IsEnabled = false;
            statusLine.Text = Strings.IsChinese
                ? $"正在从 GitHub 官方源下载 sing-box v{SingBoxProcessBridge.RecommendedVersion}（含 SHA-256 校验）…"
                : $"Downloading official sing-box v{SingBoxProcessBridge.RecommendedVersion} (SHA-256 verified)…";
            try
            {
                var prog = new Progress<(long Downloaded, long Total)>(p =>
                {
                    if (dialogCts.IsCancellationRequested) return;
                    if (p.Total > 0)
                    {
                        var pct = (int)((p.Downloaded * 100L) / p.Total);
                        statusLine.Text = Strings.IsChinese
                            ? $"正在下载官方 sing-box ({pct}% · {p.Downloaded / (1024 * 1024.0):0.1} / {p.Total / (1024 * 1024.0):0.1} MB)…"
                            : $"Downloading sing-box ({pct}% · {p.Downloaded / (1024 * 1024.0):0.1} / {p.Total / (1024 * 1024.0):0.1} MB)…";
                    }
                });
                var installed = await SingBoxProcessBridge.DownloadAndInstallOfficialKernelAsync(currentProxy, prog, dialogCts.Token);
                if (!dialogCts.IsCancellationRequested)
                {
                    statusLine.Text = Strings.IsChinese
                        ? $"SHA-256 校验通过，已安装至 {installed}"
                        : $"SHA-256 verified and installed to {installed}";
                    RefreshKernelUi();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!dialogCts.IsCancellationRequested)
                    statusLine.Text = (Strings.IsChinese ? "下载或校验失败：" : "Download/verify failed: ") + ex.Message;
            }
            finally
            {
                if (!dialogCts.IsCancellationRequested)
                {
                    btnDownloadKernel.IsEnabled = true;
                    btnImportKernel.IsEnabled = true;
                }
            }
        };

        btnImportKernel.Click += (_, _) =>
        {
            var ofd = new OpenFileDialog
            {
                Title = Strings.IsChinese ? "选择本地 sing-box.exe" : "Select local sing-box.exe",
                Filter = "sing-box.exe|sing-box.exe|Executable (*.exe)|*.exe",
                CheckFileExists = true,
                Multiselect = false,
            };
            if (ofd.ShowDialog(win) != true) return;
            try
            {
                var installed = SingBoxProcessBridge.ImportLocalKernel(ofd.FileName);
                statusLine.Text = Strings.IsChinese
                    ? $"已导入 sing-box.exe 至 {installed}"
                    : $"Imported sing-box.exe to {installed}";
                RefreshKernelUi();
            }
            catch (Exception ex)
            {
                statusLine.Text = (Strings.IsChinese ? "导入失败：" : "Import failed: ") + ex.Message;
            }
        };

        var listPanel = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = listPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        root.Children.Add(scroll);
        win.Content = root;

        void RenderList()
        {
            listPanel.Children.Clear();
            var subs = subStore.AllSubscriptions();
            btnRefreshAll.IsEnabled = subs.Any(s => s.IsRemote);
            if (subs.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = Strings.IsChinese
                        ? "暂无订阅。点击「+ 添加订阅 / 节点」输入订阅 URL 或粘贴 VLESS / Clash YAML / sing-box JSON / Base64。"
                        : "No subscriptions yet. Click '+ Add Subscription' to import a URL or paste nodes.",
                    Foreground = palette.MutedText,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 24, 4, 24),
                });
                return;
            }
            foreach (var sub in subs)
            {
                var card = new Border
                {
                    Background = palette.CardBg,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12, 10, 12, 10),
                    Margin = new Thickness(0, 0, 0, 8),
                };
                var dock = new DockPanel();
                var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(btns, Dock.Right);

                if (sub.IsRemote)
                {
                    var btnRef = MakeBtn(Strings.IsChinese ? "刷新" : "Refresh", palette, false);
                    btnRef.Click += async (_, _) =>
                    {
                        btnRef.IsEnabled = false;
                        statusLine.Text = Strings.IsChinese ? "正在拉取订阅…" : "Fetching subscription…";
                        try
                        {
                            var res = await SubscriptionFetcher.FetchAsync(sub.Url, currentProxy);
                            var parsed = SubscriptionParser.Parse(res.Body, sub.Id);
                            if (parsed.Nodes.Count == 0)
                                throw new InvalidDataException(Strings.IsChinese ? "未解析到有效代理节点" : "No valid nodes found");
                            var updated = new ProxySubscription(sub.Id, sub.Name, sub.Url,
                                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), parsed.Nodes.Count, parsed.Format, res.TrafficInfo);
                            subStore.UpsertSubscription(updated, parsed.Nodes);
                            var synced = subStore.SyncBoundAccounts(accountsStore, sub.Id);
                            statusLine.Text = Strings.IsChinese
                                ? $"已更新 {parsed.Nodes.Count} 个节点（{parsed.Format}）" + (synced > 0 ? $" · 同步 {synced} 个账号" : "")
                                : $"Updated {parsed.Nodes.Count} nodes ({parsed.Format})" + (synced > 0 ? $" · synced {synced} account(s)" : "");
                            RenderList();
                            onChanged?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            statusLine.Text = (Strings.IsChinese ? "拉取失败：" : "Fetch failed: ") + ex.Message;
                            btnRef.IsEnabled = true;
                        }
                    };
                    btns.Children.Add(btnRef);
                }

                var btnDel = MakeBtn(Strings.IsChinese ? "删除" : "Delete", palette, false);
                btnDel.Margin = new Thickness(6, 0, 0, 0);
                btnDel.Click += (_, _) =>
                {
                    var ok = MessageBox.Show(win,
                        Strings.IsChinese ? $"确定删除订阅「{sub.Name}」及其缓存节点吗？" : $"Delete subscription \"{sub.Name}\"?",
                        Strings.IsChinese ? "删除订阅" : "Delete Subscription",
                        MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (ok == MessageBoxResult.Yes)
                    {
                        subStore.RemoveSubscription(sub.Id);
                        RenderList();
                        onChanged?.Invoke();
                    }
                };
                btns.Children.Add(btnDel);
                dock.Children.Add(btns);

                var infoCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                infoCol.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrEmpty(sub.Name) ? sub.Id : sub.Name,
                    Foreground = palette.Foreground,
                    FontSize = 13.5,
                    FontWeight = FontWeights.Bold,
                });
                var ts = sub.UpdatedAtMs > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(sub.UpdatedAtMs).ToLocalTime().ToString("MM-dd HH:mm")
                    : "-";
                var meta = $"{sub.NodeCount} nodes · {(string.IsNullOrEmpty(sub.Format) ? "-" : sub.Format)} · {ts}";
                if (!string.IsNullOrEmpty(sub.TrafficInfo)) meta += " · " + sub.TrafficInfo;
                infoCol.Children.Add(new TextBlock
                {
                    Text = meta,
                    Foreground = palette.MutedText,
                    FontSize = 11.5,
                    Margin = new Thickness(0, 3, 0, 0),
                });
                dock.Children.Add(infoCol);
                card.Child = dock;
                listPanel.Children.Add(card);
            }
        }

        btnAdd.Click += (_, _) =>
        {
            ShowAddSubscriptionDialog(win, subStore, accountsStore, currentProxy, palette, msg =>
            {
                statusLine.Text = msg;
                RenderList();
                onChanged?.Invoke();
            });
        };

        btnRefreshAll.Click += async (_, _) =>
        {
            btnRefreshAll.IsEnabled = false;
            statusLine.Text = Strings.IsChinese ? "正在刷新全部订阅…" : "Refreshing all subscriptions…";
            int okSubs = 0, totalNodes = 0, synced = 0;
            string? lastErr = null;
            foreach (var sub in subStore.AllSubscriptions().Where(s => s.IsRemote))
            {
                try
                {
                    var res = await SubscriptionFetcher.FetchAsync(sub.Url, currentProxy);
                    var parsed = SubscriptionParser.Parse(res.Body, sub.Id);
                    if (parsed.Nodes.Count > 0)
                    {
                        var updated = new ProxySubscription(sub.Id, sub.Name, sub.Url,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), parsed.Nodes.Count, parsed.Format, res.TrafficInfo);
                        subStore.UpsertSubscription(updated, parsed.Nodes);
                        synced += subStore.SyncBoundAccounts(accountsStore, sub.Id);
                        okSubs++;
                        totalNodes += parsed.Nodes.Count;
                    }
                }
                catch (Exception ex) { lastErr = ex.Message; }
            }
            statusLine.Text = okSubs > 0
                ? (Strings.IsChinese ? $"已刷新 {okSubs} 个订阅，共 {totalNodes} 个节点" + (synced > 0 ? $" · 同步 {synced} 个账号" : "")
                    : $"Updated {okSubs} sub(s), {totalNodes} node(s)" + (synced > 0 ? $" · synced {synced} account(s)" : ""))
                : ((Strings.IsChinese ? "刷新失败：" : "Refresh failed: ") + (lastErr ?? "no nodes"));
            RenderList();
            onChanged?.Invoke();
        };

        RenderList();
        win.ShowDialog();
    }

    private static void ShowAddSubscriptionDialog(
        Window owner,
        ProxySubscriptionStore subStore,
        AccountsStore accountsStore,
        string? currentProxy,
        ThemePalette palette,
        Action<string> onImported)
    {
        var dlg = new Window
        {
            Title = Strings.IsChinese ? "添加订阅 / 导入节点" : "Add Subscription / Import Nodes",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = palette.DrawerBg,
            ResizeMode = ResizeMode.NoResize,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };

        panel.Children.Add(MakeLabel(Strings.IsChinese ? "名称（可选）" : "Name (optional)", palette));
        var nameInput = MakeInput(palette, multiline: false);
        panel.Children.Add(nameInput);

        panel.Children.Add(MakeLabel(Strings.IsChinese ? "订阅链接（https://...）" : "Subscription URL (https://...)", palette, top: 10));
        var urlInput = MakeInput(palette, multiline: false);
        panel.Children.Add(urlInput);

        panel.Children.Add(MakeLabel(
            Strings.IsChinese ? "或直接粘贴节点（Base64 / 多行 URI / Clash YAML / sing-box JSON）："
                : "Or paste content directly (Base64 / URI lines / Clash YAML / sing-box JSON):",
            palette, top: 10));
        var contentInput = MakeInput(palette, multiline: true);
        contentInput.Height = 130;
        panel.Children.Add(contentInput);

        var errText = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(errText);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var btnCancel = MakeBtn(Strings.BtnCancel, palette, false);
        btnCancel.Click += (_, _) => dlg.Close();
        var btnOk = MakeBtn(Strings.IsChinese ? "导入" : "Import", palette, true);
        btnOk.Margin = new Thickness(8, 0, 0, 0);
        btnOk.Click += async (_, _) =>
        {
            var rawName = nameInput.Text.Trim();
            var url = urlInput.Text.Trim();
            var pasted = contentInput.Text.Trim();
            if (string.IsNullOrEmpty(url) && string.IsNullOrEmpty(pasted))
            {
                errText.Text = Strings.IsChinese ? "请输入订阅链接或粘贴节点内容" : "Enter a URL or paste node content";
                return;
            }
            var subId = ProxySubscriptionStore.NewSubscriptionId();
            var subName = !string.IsNullOrEmpty(rawName)
                ? rawName
                : (string.IsNullOrEmpty(url) ? (Strings.IsChinese ? "手动导入节点" : "Imported Nodes") : DeriveName(url));

            if (!string.IsNullOrEmpty(pasted))
            {
                var parsed = SubscriptionParser.Parse(pasted, subId);
                if (parsed.Nodes.Count == 0)
                {
                    errText.Text = Strings.IsChinese ? "未解析到有效代理节点" : "No valid proxy nodes found";
                    return;
                }
                subStore.UpsertSubscription(new ProxySubscription(subId, subName, "",
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), parsed.Nodes.Count, parsed.Format, ""), parsed.Nodes);
                onImported(Strings.IsChinese ? $"已导入 {parsed.Nodes.Count} 个节点（{parsed.Format}）" : $"Imported {parsed.Nodes.Count} nodes ({parsed.Format})");
                dlg.Close();
                return;
            }

            btnOk.IsEnabled = false;
            errText.Foreground = palette.MutedText;
            errText.Text = Strings.IsChinese ? "正在拉取订阅…" : "Fetching subscription…";
            try
            {
                var res = await SubscriptionFetcher.FetchAsync(url, currentProxy);
                var parsed = SubscriptionParser.Parse(res.Body, subId);
                if (parsed.Nodes.Count == 0)
                    throw new InvalidDataException(Strings.IsChinese ? "未解析到有效代理节点" : "No valid proxy nodes found");
                subStore.UpsertSubscription(new ProxySubscription(subId, subName, url,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), parsed.Nodes.Count, parsed.Format, res.TrafficInfo), parsed.Nodes);
                subStore.SyncBoundAccounts(accountsStore, subId);
                onImported(Strings.IsChinese ? $"已导入 {parsed.Nodes.Count} 个节点（{parsed.Format}）" : $"Imported {parsed.Nodes.Count} nodes ({parsed.Format})");
                dlg.Close();
            }
            catch (Exception ex)
            {
                errText.Foreground = Brushes.IndianRed;
                errText.Text = (Strings.IsChinese ? "拉取失败：" : "Fetch failed: ") + ex.Message;
                btnOk.IsEnabled = true;
            }
        };
        btnRow.Children.Add(btnCancel);
        btnRow.Children.Add(btnOk);
        panel.Children.Add(btnRow);

        dlg.Content = panel;
        dlg.ShowDialog();
    }

    public static ProxyNode? ShowNodePickerDialog(
        Window owner,
        ProxySubscriptionStore subStore,
        AccountsStore accountsStore,
        string? currentProxy,
        ThemePalette palette)
    {
        subStore.Reload();
        ProxyNode? picked = null;
        var win = new Window
        {
            Title = Strings.IsChinese ? "选择代理节点" : "Select Proxy Node",
            Width = 540,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = palette.DrawerBg,
            ResizeMode = ResizeMode.CanResize,
        };

        var root = new DockPanel { Margin = new Thickness(14) };

        var searchInput = MakeInput(palette, multiline: false);
        searchInput.ToolTip = Strings.IsChinese ? "输入关键词（支持空格分词，如：美国 vless）" : "Filter by name, region, protocol (e.g. US vless)";
        DockPanel.SetDock(searchInput, Dock.Top);
        root.Children.Add(searchInput);

        var chipPanel = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
        DockPanel.SetDock(chipPanel, Dock.Top);
        root.Children.Add(chipPanel);

        var countLabel = new TextBlock { Foreground = palette.MutedText, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(countLabel, Dock.Top);
        root.Children.Add(countLabel);

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        DockPanel.SetDock(footer, Dock.Bottom);
        var btnManage = MakeBtn(Strings.IsChinese ? "管理订阅" : "Manage Subscriptions", palette, false);
        var btnCancel = MakeBtn(Strings.BtnCancel, palette, false);
        DockPanel.SetDock(btnCancel, Dock.Right);
        btnCancel.Click += (_, _) => win.Close();
        footer.Children.Add(btnManage);
        footer.Children.Add(btnCancel);
        root.Children.Add(footer);

        var listBox = new StackPanel();
        var scroll = new ScrollViewer { Content = listBox, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(scroll);
        win.Content = root;

        var activeSubId = "";

        void Render()
        {
            var subs = subStore.AllSubscriptions();
            var subNames = subs.ToDictionary(s => s.Id, s => s.Name, StringComparer.Ordinal);

            chipPanel.Children.Clear();
            var allBtn = MakeBtn(Strings.IsChinese ? "全部" : "All", palette, string.IsNullOrEmpty(activeSubId));
            allBtn.Margin = new Thickness(0, 0, 6, 4);
            allBtn.Click += (_, _) => { activeSubId = ""; Render(); };
            chipPanel.Children.Add(allBtn);
            foreach (var s in subs)
            {
                var c = MakeBtn($"{s.Name} ({s.NodeCount})", palette, s.Id == activeSubId);
                c.Margin = new Thickness(0, 0, 6, 4);
                c.Click += (_, _) => { activeSubId = s.Id; Render(); };
                chipPanel.Children.Add(c);
            }

            var matched = subStore.SearchNodes(searchInput.Text, activeSubId);
            countLabel.Text = Strings.IsChinese
                ? $"已匹配 {matched.Count} / 共 {subStore.TotalNodeCount} 个节点"
                : $"Showing {matched.Count} of {subStore.TotalNodeCount} node(s)";
            listBox.Children.Clear();

            if (matched.Count == 0)
            {
                listBox.Children.Add(new TextBlock
                {
                    Text = subStore.TotalNodeCount == 0
                        ? (Strings.IsChinese ? "暂无订阅节点，点击左下角「管理订阅」先添加订阅。" : "No subscription nodes yet. Click 'Manage Subscriptions' below.")
                        : (Strings.IsChinese ? "没有匹配条件的节点" : "No nodes match your filter"),
                    Foreground = palette.MutedText,
                    FontSize = 12.5,
                    Margin = new Thickness(4, 24, 4, 24),
                });
                return;
            }

            foreach (var node in matched.Take(250))
            {
                var card = new Border
                {
                    Background = palette.CardBg,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 6),
                    Cursor = System.Windows.Input.Cursors.Hand,
                };
                var row = new DockPanel();
                var badge = new Border
                {
                    Background = palette.ButtonBg,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 3, 7, 3),
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = node.ProtocolDisplayLabel,
                        Foreground = palette.Accent,
                        FontSize = 10.5,
                        FontWeight = FontWeights.Bold,
                    },
                };
                DockPanel.SetDock(badge, Dock.Left);
                row.Children.Add(badge);

                var col = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                col.Children.Add(new TextBlock
                {
                    Text = node.DisplayName,
                    Foreground = palette.Foreground,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                subNames.TryGetValue(node.SubscriptionId, out var sName);
                var subLine = !string.IsNullOrEmpty(sName)
                    ? (string.IsNullOrEmpty(node.EndpointSummary) ? sName : $"{node.EndpointSummary} · {sName}")
                    : node.EndpointSummary;
                if (!string.IsNullOrEmpty(subLine))
                {
                    col.Children.Add(new TextBlock
                    {
                        Text = subLine,
                        Foreground = palette.MutedText,
                        FontSize = 11,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }
                row.Children.Add(col);
                card.Child = row;
                card.MouseLeftButtonUp += (_, _) =>
                {
                    picked = node;
                    win.Close();
                };
                listBox.Children.Add(card);
            }
        }

        searchInput.TextChanged += (_, _) => Render();
        btnManage.Click += (_, _) =>
        {
            ShowManageDialog(win, subStore, accountsStore, currentProxy, palette, () =>
            {
                subStore.Reload();
                Render();
            });
        };

        Render();
        win.ShowDialog();
        return picked;
    }

    private static string DeriveName(string url)
    {
        try { var u = new Uri(url); if (!string.IsNullOrEmpty(u.Host)) return u.Host; } catch { }
        return "Subscription";
    }

    private static TextBlock MakeLabel(string text, ThemePalette palette, double top = 0) => new()
    {
        Text = text,
        Foreground = palette.Foreground,
        FontSize = 12.5,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, top, 0, 5),
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBox MakeInput(ThemePalette palette, bool multiline) => new()
    {
        Foreground = palette.Foreground,
        CaretBrush = palette.Foreground,
        Background = palette.InputBg,
        BorderBrush = palette.BorderBrush,
        BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 6, 8, 6),
        FontSize = 13,
        AcceptsReturn = multiline,
        TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
        VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
    };

    private static Button MakeBtn(string text, ThemePalette palette, bool accent) => new()
    {
        Content = text,
        Background = accent ? palette.Accent : palette.ButtonBg,
        Foreground = accent ? Brushes.White : palette.Foreground,
        FontSize = 12,
        Padding = new Thickness(12, 6, 12, 6),
        BorderThickness = new Thickness(0),
        Cursor = System.Windows.Input.Cursors.Hand,
    };
}
