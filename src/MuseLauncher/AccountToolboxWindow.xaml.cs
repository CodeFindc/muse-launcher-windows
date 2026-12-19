using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 全账号共用多标签工具箱（Windows 端完整同步 Android AccountToolboxHelper）：
/// 1. 隔离内置浏览器 / 实时请求抓包（POSIX cURL 导出）/ 共享 JS 脚本库；
/// 2. DPAPI 加密记事本（解密保护 + 落盘成功后提示 + React 一键插入）；
/// 3. 分类提示词库（内置预设 + 搜索 + 新建/编辑/删除 + 一键插入）；
/// 4. 跨账号交接包（提取源号上下文 + 可编辑预览 + 切号自动注入目标输入框）。
/// </summary>
public partial class AccountToolboxWindow : Window
{
    public sealed class HostBridge
    {
        public required Func<long, AccountWebHost?> GetWebHost { get; init; }
        public required Func<long, Task<AccountWebHost?>> EnsureWebHostAsync { get; init; }
        public required Func<IReadOnlyList<Account>> GetAllAccounts { get; init; }
        public required Func<long, Task> SwitchToAccountAsync { get; init; }
        public required Action<Account> OpenFileManager { get; init; }
    }

    private sealed record CaptureItem(string Method, string Url, Dictionary<string, string> Headers, string Time);

    private readonly Account account;
    private readonly ToolboxStore store;
    private readonly HostBridge bridge;
    private readonly ThemePalette palette;

    private readonly List<CaptureItem> captureLogs = new();
    private bool captureEnabled = true;
    private int sniffUiPending;
    private WebView2? miniWeb;
    private bool miniWebInitializing;
    private bool closed;

    private readonly List<ToolboxStore.NoteItem> notes = new();
    private bool notesDecryptBlocked;
    private readonly List<ToolboxStore.PromptItem> prompts = new();
    private string activePromptCategory = "全部";
    private readonly List<ToolboxStore.ScriptItem> scripts = new();

    private readonly List<Account> otherAccounts = new();
    private Account? selectedHandoffTarget;
    private bool handoffAutoLoaded;

    public AccountToolboxWindow(
        Account account,
        ToolboxStore store,
        HostBridge bridge,
        ThemePalette palette)
    {
        InitializeComponent();
        this.account = account;
        this.store = store;
        this.bridge = bridge;
        this.palette = palette;

        Title = $"工具箱 · {account.Name}";
        TvSubtitle.Text = $"当前触发账号：{account.Name}（数据区全账号共享）";
        ApplyTheme();

        prompts.AddRange(store.LoadPrompts());
        scripts.AddRange(store.LoadScripts());
        foreach (var a in bridge.GetAllAccounts())
        {
            if (a.Id != account.Id) otherAccounts.Add(a);
        }
        selectedHandoffTarget = otherAccounts.FirstOrDefault();

        RenderPromptCategories();
        RenderPrompts();
        RenderHandoffTargets();
        SelectTab(1); // 默认打开加密记事本，不打扰主浏览代理

        Closed += (_, _) =>
        {
            closed = true;
            DisposeMiniWeb();
        };

        Loaded += async (_, _) => await LoadNotesAsync();
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        TvTitle.Foreground = palette.Foreground;
        TvSubtitle.Foreground = palette.MutedText;
        TvFooterStatus.Foreground = palette.MutedText;
        TvNoteHint.Foreground = palette.MutedText;
        LblHandoffExtract.Foreground = palette.SecondaryText;

        BtnClose.Background = palette.ButtonBg;
        BtnClose.Foreground = palette.Foreground;
        BtnBack.Background = palette.ButtonBg;
        BtnBack.Foreground = palette.Foreground;
        BtnForward.Background = palette.ButtonBg;
        BtnForward.Foreground = palette.Foreground;
        BtnReload.Background = palette.ButtonBg;
        BtnReload.Foreground = palette.Foreground;
        BtnSniff.Background = palette.ButtonBg;
        BtnSniff.Foreground = palette.Foreground;
        BtnScripts.Background = palette.ButtonBg;
        BtnScripts.Foreground = palette.Foreground;
        BtnHandoff5.Background = palette.ButtonBg;
        BtnHandoff5.Foreground = palette.Foreground;
        BtnHandoff10.Background = palette.ButtonBg;
        BtnHandoff10.Foreground = palette.Foreground;
        BtnHandoffAll.Background = palette.ButtonBg;
        BtnHandoffAll.Foreground = palette.Foreground;

        MiniWebHostBorder.Background = palette.SurfaceBg;
        MiniWebHostBorder.BorderBrush = palette.BorderBrush;
        MiniWebPlaceholder.Foreground = palette.MutedText;

        StyleInput(EtUrl);
        StyleInput(EtNoteSearch);
        StyleInput(EtPromptSearch);
        StyleInput(EtHandoffInstruction);
        StyleInput(EtHandoffPreview);
    }

    private void StyleInput(TextBox tb)
    {
        tb.Background = palette.InputBg;
        tb.Foreground = palette.Foreground;
        tb.CaretBrush = palette.Foreground;
        tb.BorderBrush = palette.BorderBrush;
    }

    private void SelectTab(int idx)
    {
        var tabs = new[] { TabBrowser, TabNotes, TabPrompts, TabHandoff };
        var panes = new UIElement[] { PaneBrowser, PaneNotes, PanePrompts, PaneHandoff };
        for (var i = 0; i < tabs.Length; i++)
        {
            var sel = i == idx;
            panes[i].Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
            tabs[i].Background = sel ? palette.Accent : palette.ButtonBg;
            tabs[i].Foreground = sel ? Brushes.White : palette.SecondaryText;
        }
        if (idx == 3 && !handoffAutoLoaded)
        {
            handoffAutoLoaded = true;
            _ = ExtractHandoffAsync(5);
        }
    }

    private void OnTabBrowserClick(object sender, RoutedEventArgs e) => SelectTab(0);
    private void OnTabNotesClick(object sender, RoutedEventArgs e) => SelectTab(1);
    private void OnTabPromptsClick(object sender, RoutedEventArgs e) => SelectTab(2);
    private void OnTabHandoffClick(object sender, RoutedEventArgs e) => SelectTab(3);
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnOpenFilesClick(object sender, RoutedEventArgs e)
    {
        Close();
        bridge.OpenFileManager(account);
    }

    // ----------------------------------------------------------------------- //
    // 1. 隔离内置浏览器 / 抓包 / 共享脚本库
    // ----------------------------------------------------------------------- //

    private async Task<WebView2?> EnsureMiniWebAsync()
    {
        if (miniWeb != null && miniWeb.CoreWebView2 != null) return miniWeb;
        if (miniWebInitializing || closed) return null;
        miniWebInitializing = true;
        TvFooterStatus.Text = $"正在启动「{account.Name}」隔离内置浏览器...";
        try
        {
            // 复用当前账号已隔离的 CoreWebView2Environment（含独立 Profile 与账号代理桥接，零目录冲突、零串 IP）
            var acctHost = await bridge.EnsureWebHostAsync(account.Id);
            if (closed) return null;
            if (acctHost?.WebViewEnvironment == null)
            {
                TvFooterStatus.Text = "无法初始化账号隔离环境（请检查代理配置）";
                return null;
            }

            var wv = new WebView2
            {
                DefaultBackgroundColor = palette.WebViewBgColor,
            };
            MiniWebHost.Children.Clear();
            MiniWebHost.Children.Add(wv);
            await wv.EnsureCoreWebView2Async(acctHost.WebViewEnvironment);
            if (closed)
            {
                wv.Dispose();
                return null;
            }

            var core = wv.CoreWebView2;
            acctHost.AttachProxyAuthHandler(core);
            await AccountWebHost.ApplyFingerprintIsolationAsync(
                core,
                acctHost.Fingerprint,
                acctHost.RealBrowserUserAgent,
                acctHost.BlockWebRtcLeak,
                acctHost.HasPlainHttpProxy);
            core.NavigationStarting += (_, e) =>
            {
                if (closed) { e.Cancel = true; return; }
                var uriStr = e.Uri ?? "";
                if (uriStr.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return;
                if (!Uri.TryCreate(uriStr, UriKind.Absolute, out var u)
                    || (u.Scheme != "http" && u.Scheme != "https"))
                {
                    // 拦截 file://、content://、javascript: 等非 http(s) 跳转
                    e.Cancel = true;
                }
            };
            core.NavigationCompleted += (_, _) =>
            {
                if (closed) return;
                var src = core.Source ?? "";
                if (!string.IsNullOrEmpty(src) && !src.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
                    EtUrl.Text = src;
            };
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (!captureEnabled || closed || e.Request == null) return;
                var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var h in e.Request.Headers)
                        hdrs[h.Key] = h.Value;
                }
                catch { }
                var method = string.IsNullOrEmpty(e.Request.Method) ? "GET" : e.Request.Method;
                var urlStr = e.Request.Uri ?? "";
                lock (captureLogs)
                {
                    var ts = DateTime.Now.ToString("HH:mm:ss");
                    if (captureLogs.Count >= 300) captureLogs.RemoveAt(0);
                    captureLogs.Add(new CaptureItem(method, urlStr, hdrs, ts));
                }
                // 150ms 节流刷新抓包按钮计数，防子资源加载洪泛 UI 线程
                if (Interlocked.CompareExchange(ref sniffUiPending, 1, 0) == 0)
                {
                    _ = Task.Delay(150).ContinueWith(_ =>
                    {
                        Interlocked.Exchange(ref sniffUiPending, 0);
                        if (closed) return;
                        int count;
                        lock (captureLogs) count = captureLogs.Count;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!closed) BtnSniff.Content = $"抓包 ({count})";
                        });
                    });
                }
            };

            miniWeb = wv;
            TvFooterStatus.Text = $"已就绪（复用账号「{account.Name}」隔离环境与代理）";
            return wv;
        }
        catch (Exception ex)
        {
            TvFooterStatus.Text = "内置浏览器启动失败: " + ex.Message;
            return null;
        }
        finally
        {
            miniWebInitializing = false;
        }
    }

    private void DisposeMiniWeb()
    {
        var wv = miniWeb;
        miniWeb = null;
        if (wv == null) return;
        try
        {
            if (wv.Parent is Panel panel) panel.Children.Remove(wv);
            wv.Dispose();
        }
        catch { }
    }

    private async Task LoadBrowserUrlAsync()
    {
        var raw = EtUrl.Text.Trim();
        if (string.IsNullOrEmpty(raw)) return;
        var lower = raw.ToLowerInvariant();
        string target;
        if (lower.StartsWith("http://") || lower.StartsWith("https://"))
        {
            target = raw;
        }
        else if (raw.Contains("://", StringComparison.Ordinal)
            || lower.StartsWith("javascript:") || lower.StartsWith("file:")
            || lower.StartsWith("data:") || lower.StartsWith("about:"))
        {
            TvFooterStatus.Text = "内置浏览器仅支持 http(s) 网址";
            return;
        }
        else
        {
            target = "https://" + raw;
        }

        var wv = await EnsureMiniWebAsync();
        if (wv?.CoreWebView2 == null || closed) return;
        wv.CoreWebView2.Navigate(target);
    }

    private async void OnWebGoClick(object sender, RoutedEventArgs e) => await LoadBrowserUrlAsync();

    private async void OnUrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await LoadBrowserUrlAsync();
        }
    }

    private void OnWebBackClick(object sender, RoutedEventArgs e)
    {
        if (miniWeb?.CoreWebView2?.CanGoBack == true) miniWeb.CoreWebView2.GoBack();
    }

    private void OnWebForwardClick(object sender, RoutedEventArgs e)
    {
        if (miniWeb?.CoreWebView2?.CanGoForward == true) miniWeb.CoreWebView2.GoForward();
    }

    private void OnWebReloadClick(object sender, RoutedEventArgs e)
    {
        miniWeb?.CoreWebView2?.Reload();
    }

    private void OnOpenSnifferClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Window
        {
            Title = "抓包记录（点击条目可复制 POSIX 安全 cURL）",
            Width = 700,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = palette.DrawerBg,
        };
        var root = new DockPanel { Margin = new Thickness(14) };

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(top, Dock.Top);
        var btnToggle = new Button
        {
            Content = captureEnabled ? "拦截中" : "已暂停",
            Style = (Style)Resources["TbPillBtn"],
            Background = captureEnabled ? palette.Accent : palette.ButtonBg,
            Foreground = captureEnabled ? Brushes.White : palette.Foreground,
            Margin = new Thickness(8, 0, 0, 0),
        };
        DockPanel.SetDock(btnToggle, Dock.Right);
        var etFilter = new TextBox { Height = 30, Padding = new Thickness(8, 4, 8, 4), VerticalContentAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1) };
        StyleInput(etFilter);
        top.Children.Add(btnToggle);
        top.Children.Add(etFilter);
        root.Children.Add(top);

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var btnClear = new Button { Content = "清空", Style = (Style)Resources["TbPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground, Margin = new Thickness(0, 0, 8, 0) };
        var btnClose = new Button { Content = "关闭", Style = (Style)Resources["TbPillBtn"], Background = palette.Accent, Foreground = Brushes.White };
        footer.Children.Add(btnClear);
        footer.Children.Add(btnClose);
        root.Children.Add(footer);

        var listPanel = new StackPanel();
        var sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listPanel };
        root.Children.Add(sv);

        void Render()
        {
            listPanel.Children.Clear();
            var q = etFilter.Text.Trim();
            List<CaptureItem> snap;
            lock (captureLogs) snap = new List<CaptureItem>(captureLogs);
            var shown = 0;
            for (var i = snap.Count - 1; i >= 0; i--)
            {
                var c = snap[i];
                if (!string.IsNullOrEmpty(q)
                    && !c.Url.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !c.Method.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;
                shown++;
                var card = new Border
                {
                    Background = palette.RowBg,
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 5),
                    Cursor = Cursors.Hand,
                    Child = new TextBlock
                    {
                        Text = $"[{c.Time}] {c.Method}  {c.Url}",
                        Foreground = palette.Foreground,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                };
                card.MouseLeftButtonUp += (_, _) => ShowCaptureDetail(dlg, c);
                listPanel.Children.Add(card);
            }
            if (shown == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "暂无匹配的抓包记录",
                    Foreground = palette.MutedText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 30, 0, 0),
                });
            }
        }

        btnToggle.Click += (_, _) =>
        {
            captureEnabled = !captureEnabled;
            btnToggle.Content = captureEnabled ? "拦截中" : "已暂停";
            btnToggle.Background = captureEnabled ? palette.Accent : palette.ButtonBg;
            btnToggle.Foreground = captureEnabled ? Brushes.White : palette.Foreground;
        };
        etFilter.TextChanged += (_, _) => Render();
        btnClear.Click += (_, _) =>
        {
            lock (captureLogs) captureLogs.Clear();
            BtnSniff.Content = "抓包 (0)";
            Render();
        };
        btnClose.Click += (_, _) => dlg.Close();
        Render();

        dlg.Content = root;
        dlg.ShowDialog();
    }

    private void ShowCaptureDetail(Window owner, CaptureItem item)
    {
        var curl = ToolboxStore.BuildCurlCommand(item.Method, item.Url, item.Headers);
        var sb = new StringBuilder().Append(item.Method).Append(' ').AppendLine(item.Url).AppendLine().AppendLine("Headers:");
        foreach (var kv in item.Headers) sb.Append(kv.Key).Append(": ").AppendLine(kv.Value);

        var dlg = new Window
        {
            Title = "请求详情",
            Width = 600,
            Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = palette.DrawerBg,
        };
        var dp = new DockPanel { Margin = new Thickness(14) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var btnUrl = new Button { Content = "复制 URL", Style = (Style)Resources["TbPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground, Margin = new Thickness(0, 0, 6, 0) };
        var btnCurl = new Button { Content = "复制 cURL", Style = (Style)Resources["TbPillBtn"], Background = palette.Accent, Foreground = Brushes.White, Margin = new Thickness(0, 0, 6, 0) };
        var btnClose = new Button { Content = "关闭", Style = (Style)Resources["TbPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground };
        btnUrl.Click += (_, _) => { Clipboard.SetText(item.Url); TvFooterStatus.Text = "已复制 URL"; };
        btnCurl.Click += (_, _) => { Clipboard.SetText(curl); TvFooterStatus.Text = "已复制安全转义的 cURL"; };
        btnClose.Click += (_, _) => dlg.Close();
        footer.Children.Add(btnUrl);
        footer.Children.Add(btnCurl);
        footer.Children.Add(btnClose);
        dp.Children.Add(footer);

        var tb = new TextBox
        {
            Text = sb.ToString(),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Padding = new Thickness(10),
            BorderThickness = new Thickness(1),
        };
        StyleInput(tb);
        dp.Children.Add(tb);
        dlg.Content = dp;
        dlg.ShowDialog();
    }

    private void OnOpenScriptsClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Window
        {
            Title = "共享脚本库（全账号共用）",
            Width = 640,
            Height = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = palette.DrawerBg,
        };
        var root = new DockPanel { Margin = new Thickness(14) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var btnNew = new Button { Content = "+ 新建脚本", Style = (Style)Resources["TbPillBtn"], Background = palette.Accent, Foreground = Brushes.White, Margin = new Thickness(0, 0, 8, 0) };
        var btnClose = new Button { Content = "关闭", Style = (Style)Resources["TbPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground };
        footer.Children.Add(btnNew);
        footer.Children.Add(btnClose);
        root.Children.Add(footer);

        var listPanel = new StackPanel();
        root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listPanel });

        void Render()
        {
            listPanel.Children.Clear();
            foreach (var s in scripts)
            {
                var card = new Border
                {
                    Background = palette.CardBg,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 8),
                };
                var sp = new StackPanel();
                sp.Children.Add(new TextBlock { Text = s.Name, Foreground = palette.Foreground, FontSize = 13.5, FontWeight = FontWeights.Bold });
                sp.Children.Add(new TextBlock
                {
                    Text = s.Code,
                    Foreground = palette.MutedText,
                    FontSize = 11.5,
                    FontFamily = new FontFamily("Consolas"),
                    MaxHeight = 36,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 4, 0, 8),
                });
                var acts = new StackPanel { Orientation = Orientation.Horizontal };
                acts.Children.Add(MakeCardBtn("账号页执行", primary: true, async () =>
                {
                    var host = bridge.GetWebHost(account.Id);
                    if (host?.Control.CoreWebView2 == null)
                    {
                        TvFooterStatus.Text = "当前账号尚未加载 WebView2";
                        return;
                    }
                    var res = await host.Control.CoreWebView2.ExecuteScriptAsync(s.Code);
                    ShowScriptResult(dlg, s.Name, res);
                }));
                acts.Children.Add(MakeCardBtn("内置页执行", false, async () =>
                {
                    if (miniWeb?.CoreWebView2 == null)
                    {
                        TvFooterStatus.Text = "请先在内置浏览器打开网页";
                        return;
                    }
                    var res = await miniWeb.CoreWebView2.ExecuteScriptAsync(s.Code);
                    ShowScriptResult(dlg, s.Name, res);
                }));
                acts.Children.Add(MakeCardBtn("编辑", false, () =>
                {
                    if (ShowTwoFieldEditor(dlg, "编辑 JS 脚本", "脚本名称", s.Name, "JavaScript 代码", s.Code, out var n, out var c))
                    {
                        s.Name = n;
                        s.Code = c;
                        store.SaveScripts(scripts);
                        Render();
                    }
                }));
                acts.Children.Add(MakeCardBtn("删除", false, () =>
                {
                    scripts.Remove(s);
                    store.SaveScripts(scripts);
                    Render();
                }, danger: true));
                sp.Children.Add(acts);
                card.Child = sp;
                listPanel.Children.Add(card);
            }
        }

        btnNew.Click += (_, _) =>
        {
            if (ShowTwoFieldEditor(dlg, "新建 JS 脚本", "脚本名称", "", "JavaScript 代码", "", out var n, out var c))
            {
                scripts.Insert(0, new ToolboxStore.ScriptItem { Name = n, Code = c });
                store.SaveScripts(scripts);
                Render();
            }
        };
        btnClose.Click += (_, _) => dlg.Close();
        Render();

        dlg.Content = root;
        dlg.ShowDialog();
    }

    private void ShowScriptResult(Window owner, string name, string? rawJson)
    {
        var text = UnescapeJsJson(rawJson);
        var dlg = new Window
        {
            Title = "脚本返回值 · " + name,
            Width = 540,
            Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = palette.DrawerBg,
        };
        var dp = new DockPanel { Margin = new Thickness(14) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var copy = new Button { Content = "复制结果", Style = (Style)Resources["TbPillBtn"], Background = palette.Accent, Foreground = Brushes.White, Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "关闭", Style = (Style)Resources["TbPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground };
        copy.Click += (_, _) => { Clipboard.SetText(text); TvFooterStatus.Text = "已复制脚本结果"; };
        close.Click += (_, _) => dlg.Close();
        footer.Children.Add(copy);
        footer.Children.Add(close);
        dp.Children.Add(footer);

        var tb = new TextBox
        {
            Text = string.IsNullOrEmpty(text) ? "(无返回值)" : text,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Padding = new Thickness(10),
            BorderThickness = new Thickness(1),
        };
        StyleInput(tb);
        dp.Children.Add(tb);
        dlg.Content = dp;
        dlg.ShowDialog();
    }

    // ----------------------------------------------------------------------- //
    // 2. DPAPI 加密记事本
    // ----------------------------------------------------------------------- //

    private async Task LoadNotesAsync()
    {
        var res = await Task.Run(() => store.LoadNotes());
        if (closed) return;
        notesDecryptBlocked = res.DecryptFailed;
        notes.Clear();
        notes.AddRange(res.Notes);
        if (notesDecryptBlocked)
            TvNoteHint.Text = "旧加密笔记解密失败，已锁定写入以保护原密文不被覆盖";
        RenderNotes();
    }

    private void SaveNotesAsync(string? successStatus)
    {
        if (notesDecryptBlocked)
        {
            TvFooterStatus.Text = "旧密文解密异常，为防数据丢失已阻止覆盖";
            return;
        }
        var snapshot = notes.Select(n => new ToolboxStore.NoteItem
        {
            Id = n.Id, Title = n.Title, Content = n.Content, UpdatedAt = n.UpdatedAt,
        }).ToList();

        _ = Task.Run(() => store.TrySaveNotes(snapshot)).ContinueWith(t =>
        {
            if (closed) return;
            var ok = !t.IsFaulted && t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (closed) return;
                if (!ok) TvFooterStatus.Text = "DPAPI 加密或落盘失败，已保留原笔记";
                else if (!string.IsNullOrEmpty(successStatus)) TvFooterStatus.Text = successStatus;
            });
        });
    }

    private void RenderNotes()
    {
        NotesListPanel.Children.Clear();
        var q = EtNoteSearch.Text.Trim();
        var shown = 0;
        foreach (var n in notes)
        {
            if (!string.IsNullOrEmpty(q)
                && !n.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !n.Content.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            shown++;

            var card = new Border
            {
                Background = palette.CardBg,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 8),
            };
            var sp = new StackPanel();
            var hdr = new DockPanel();
            var timeStr = DateTimeOffset.FromUnixTimeMilliseconds(n.UpdatedAt).LocalDateTime.ToString("MM-dd HH:mm");
            var tvTime = new TextBlock { Text = timeStr, Foreground = palette.MutedText, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(tvTime, Dock.Right);
            hdr.Children.Add(tvTime);
            hdr.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(n.Title) ? "未命名笔记" : n.Title,
                Foreground = palette.Foreground,
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            sp.Children.Add(hdr);
            sp.Children.Add(new TextBlock
            {
                Text = n.Content,
                Foreground = palette.SecondaryText,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 56,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 0, 8),
            });

            var acts = new StackPanel { Orientation = Orientation.Horizontal };
            acts.Children.Add(MakeCardBtn("插入对话", true, () => _ = InsertToAccountChatAsync(account.Id, n.Content, copyOnce: true)));
            acts.Children.Add(MakeCardBtn("编辑", false, () =>
            {
                if (ShowTwoFieldEditor(this, "编辑加密笔记", "标题（可选）", n.Title, "正文（DPAPI 加密）", n.Content, out var t, out var c, allowEmptyFirst: true))
                {
                    n.Title = string.IsNullOrWhiteSpace(t) ? (c.Length > 18 ? c[..18] + "…" : c) : t;
                    n.Content = c;
                    n.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    RenderNotes();
                    SaveNotesAsync("已加密保存（全账号共享）");
                }
            }));
            acts.Children.Add(MakeCardBtn("复制", false, () => { Clipboard.SetText(n.Content); TvFooterStatus.Text = "已复制笔记内容"; }));
            acts.Children.Add(MakeCardBtn("删除", false, () =>
            {
                if (MessageBox.Show(this, $"确定删除笔记「{n.Title}」？", "删除加密笔记", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    notes.Remove(n);
                    RenderNotes();
                    SaveNotesAsync("已删除并更新加密存储");
                }
            }, danger: true));
            sp.Children.Add(acts);
            card.Child = sp;
            NotesListPanel.Children.Add(card);
        }
        if (shown == 0)
        {
            NotesListPanel.Children.Add(new TextBlock
            {
                Text = "暂无加密笔记，点击右上角「+ 新建笔记」随手记",
                Foreground = palette.MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 36, 0, 0),
            });
        }
    }

    private void OnNoteSearchChanged(object sender, TextChangedEventArgs e) => RenderNotes();

    private void OnAddNoteClick(object sender, RoutedEventArgs e)
    {
        if (notesDecryptBlocked)
        {
            TvFooterStatus.Text = "旧密文解密异常，为防覆盖已暂禁写入";
            return;
        }
        if (ShowTwoFieldEditor(this, "新建加密笔记", "标题（可选）", "", "正文（Windows DPAPI 加密）", "", out var t, out var c, allowEmptyFirst: true))
        {
            var title = string.IsNullOrWhiteSpace(t) ? (c.Length > 18 ? c[..18] + "…" : c) : t;
            notes.Insert(0, new ToolboxStore.NoteItem { Title = title, Content = c, UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            RenderNotes();
            SaveNotesAsync("已加密保存（全账号共享）");
        }
    }

    // ----------------------------------------------------------------------- //
    // 3. 提示词库
    // ----------------------------------------------------------------------- //

    private void RenderPromptCategories()
    {
        PromptCategoriesPanel.Children.Clear();
        foreach (var cat in ToolboxStore.PromptCategories)
        {
            var sel = cat == activePromptCategory;
            var pill = new Button
            {
                Content = cat,
                Style = (Style)Resources["TbPillBtn"],
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 0),
                Background = sel ? palette.Accent : palette.ButtonBg,
                Foreground = sel ? Brushes.White : palette.SecondaryText,
            };
            pill.Click += (_, _) =>
            {
                activePromptCategory = cat;
                RenderPromptCategories();
                RenderPrompts();
            };
            PromptCategoriesPanel.Children.Add(pill);
        }
    }

    private void RenderPrompts()
    {
        PromptsListPanel.Children.Clear();
        var q = EtPromptSearch.Text.Trim();
        var shown = 0;
        foreach (var p in prompts)
        {
            if (activePromptCategory != "全部" && !string.Equals(p.Category, activePromptCategory, StringComparison.Ordinal))
                continue;
            if (!string.IsNullOrEmpty(q)
                && !p.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !p.Content.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            shown++;

            var card = new Border
            {
                Background = palette.CardBg,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 8),
            };
            var sp = new StackPanel();
            var hdr = new DockPanel();
            var badge = new Border
            {
                Background = palette.RowActiveBg,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock { Text = p.Category, Foreground = palette.Accent, FontSize = 10.5, FontWeight = FontWeights.Bold },
            };
            DockPanel.SetDock(badge, Dock.Right);
            hdr.Children.Add(badge);
            hdr.Children.Add(new TextBlock
            {
                Text = p.Title,
                Foreground = palette.Foreground,
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            sp.Children.Add(hdr);
            sp.Children.Add(new TextBlock
            {
                Text = p.Content,
                Foreground = palette.SecondaryText,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 56,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 5, 0, 8),
            });
            var acts = new StackPanel { Orientation = Orientation.Horizontal };
            acts.Children.Add(MakeCardBtn("一键插入", true, () => _ = InsertToAccountChatAsync(account.Id, p.Content, copyOnce: true)));
            acts.Children.Add(MakeCardBtn("复制", false, () => { Clipboard.SetText(p.Content); TvFooterStatus.Text = "已复制提示词"; }));
            acts.Children.Add(MakeCardBtn("编辑", false, () =>
            {
                if (ShowPromptEditor(p))
                {
                    store.SavePrompts(prompts);
                    RenderPrompts();
                }
            }));
            acts.Children.Add(MakeCardBtn("删除", false, () =>
            {
                prompts.Remove(p);
                store.SavePrompts(prompts);
                RenderPrompts();
            }, danger: true));
            sp.Children.Add(acts);
            card.Child = sp;
            PromptsListPanel.Children.Add(card);
        }
        if (shown == 0)
        {
            PromptsListPanel.Children.Add(new TextBlock
            {
                Text = "当前分类暂无提示词模板",
                Foreground = palette.MutedText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 36, 0, 0),
            });
        }
    }

    private void OnPromptSearchChanged(object sender, TextChangedEventArgs e) => RenderPrompts();

    private void OnAddPromptClick(object sender, RoutedEventArgs e)
    {
        var fresh = new ToolboxStore.PromptItem
        {
            Category = activePromptCategory == "全部" ? "通用" : activePromptCategory,
        };
        if (ShowPromptEditor(fresh))
        {
            prompts.Insert(0, fresh);
            store.SavePrompts(prompts);
            RenderPrompts();
        }
    }

    private bool ShowPromptEditor(ToolboxStore.PromptItem item)
    {
        var dlg = new Window
        {
            Title = string.IsNullOrEmpty(item.Title) ? "新增提示词模板" : "编辑提示词模板",
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = palette.DrawerBg,
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = "标题", Foreground = palette.SecondaryText, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var etTitle = new TextBox { Text = item.Title, Height = 32, Padding = new Thickness(8, 4, 8, 4), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 8) };
        StyleInput(etTitle);
        sp.Children.Add(etTitle);

        sp.Children.Add(new TextBlock { Text = "分类（总结 / 代码 / 翻译 / 写作 / 通用）", Foreground = palette.SecondaryText, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var etCat = new TextBox { Text = item.Category, Height = 32, Padding = new Thickness(8, 4, 8, 4), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 8) };
        StyleInput(etCat);
        sp.Children.Add(etCat);

        sp.Children.Add(new TextBlock { Text = "正文", Foreground = palette.SecondaryText, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var etBody = new TextBox { Text = item.Content, Height = 150, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8), BorderThickness = new Thickness(1) };
        StyleInput(etBody);
        sp.Children.Add(etBody);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "取消", Style = (Style)Resources["TbPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground, Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = "保存", Style = (Style)Resources["TbPillBtn"], Background = palette.Accent, Foreground = Brushes.White };
        cancel.Click += (_, _) => dlg.DialogResult = false;
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(etTitle.Text) || string.IsNullOrWhiteSpace(etBody.Text))
            {
                MessageBox.Show(dlg, "请填写标题和正文", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            item.Title = etTitle.Text.Trim();
            item.Category = string.IsNullOrWhiteSpace(etCat.Text) ? "通用" : etCat.Text.Trim();
            item.Content = etBody.Text.Trim();
            dlg.DialogResult = true;
        };
        row.Children.Add(cancel);
        row.Children.Add(save);
        sp.Children.Add(row);
        dlg.Content = sp;
        return dlg.ShowDialog() == true;
    }

    // ----------------------------------------------------------------------- //
    // 4. 跨账号交接包
    // ----------------------------------------------------------------------- //

    private void RenderHandoffTargets()
    {
        HandoffTargetsPanel.Children.Clear();
        if (otherAccounts.Count == 0)
        {
            HandoffTargetsPanel.Children.Add(new TextBlock
            {
                Text = "暂无其他账号，发送时将复制交接包到剪贴板",
                Foreground = palette.MutedText,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            });
            return;
        }
        foreach (var a in otherAccounts)
        {
            var sel = selectedHandoffTarget != null && selectedHandoffTarget.Id == a.Id;
            var pill = new Button
            {
                Content = a.Name,
                Style = (Style)Resources["TbPillBtn"],
                Padding = new Thickness(11, 5, 11, 5),
                FontSize = 12,
                Margin = new Thickness(0, 0, 6, 0),
                Background = sel ? palette.Accent : palette.ButtonBg,
                Foreground = sel ? Brushes.White : palette.Foreground,
            };
            pill.Click += (_, _) =>
            {
                selectedHandoffTarget = a;
                RenderHandoffTargets();
            };
            HandoffTargetsPanel.Children.Add(pill);
        }
    }

    private async Task ExtractHandoffAsync(int maxMessages)
    {
        var srcHost = bridge.GetWebHost(account.Id);
        if (srcHost?.Control.CoreWebView2 == null)
        {
            TvFooterStatus.Text = "源账号尚未加载页面，可直接粘贴交接内容";
            return;
        }
        TvFooterStatus.Text = "正在提取源账号对话...";
        var js = "(function(){var els=document.querySelectorAll('article, [data-message-author-role], .message, p');"
            + "var out=[];for(var i=Math.max(0,els.length-" + maxMessages + ");i<els.length;i++){"
            + "var t=(els[i].innerText||'').trim();if(t)out.push(t);}return out.join('\\n---\\n');})();";
        try
        {
            var raw = await srcHost.Control.CoreWebView2.ExecuteScriptAsync(js);
            if (closed) return;
            var text = UnescapeJsJson(raw);
            EtHandoffPreview.Text = text;
            TvFooterStatus.Text = string.IsNullOrEmpty(text)
                ? "未自动提取到对话文本，可手动粘贴编辑"
                : $"已提取 {text.Length} 字符，可编辑后发送到目标账号";
        }
        catch (Exception ex)
        {
            TvFooterStatus.Text = "提取失败: " + ex.Message;
        }
    }

    private void OnExtract5Click(object sender, RoutedEventArgs e) => _ = ExtractHandoffAsync(5);
    private void OnExtract10Click(object sender, RoutedEventArgs e) => _ = ExtractHandoffAsync(10);
    private void OnExtractAllClick(object sender, RoutedEventArgs e) => _ = ExtractHandoffAsync(999);

    private async void OnSendHandoffClick(object sender, RoutedEventArgs e)
    {
        var body = EtHandoffPreview.Text.Trim();
        if (string.IsNullOrEmpty(body))
        {
            TvFooterStatus.Text = "交接内容不能为空";
            return;
        }
        var inst = EtHandoffInstruction.Text.Trim();
        var handoffText = $"【跨账号交接包 · 来自 {account.Name}】\n{body}\n\n{(string.IsNullOrEmpty(inst) ? "请基于以上上下文继续处理：" : inst)}";
        // 仅在首次复制一次剪贴板，绝不在重试中反复刷剪贴板
        Clipboard.SetText(handoffText);

        var target = selectedHandoffTarget;
        if (target == null)
        {
            TvFooterStatus.Text = "已复制交接包到剪贴板";
            return;
        }

        Close();
        await bridge.SwitchToAccountAsync(target.Id);
        await InsertToAccountChatAsync(target.Id, handoffText, copyOnce: false);
    }

    private async Task InsertToAccountChatAsync(long targetAccountId, string text, bool copyOnce)
    {
        if (copyOnce) Clipboard.SetText(text);
        if (!closed && targetAccountId == account.Id) Close();

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var host = bridge.GetWebHost(targetAccountId);
            if (host?.Control.CoreWebView2 != null && MuseUrlHelper.IsMusePage(host.CurrentUrl))
            {
                var ok = await host.InjectPromptTextAsync(text, autoSend: false);
                if (ok) return;
            }
            await Task.Delay(500);
        }
    }

    // ------------------- 通用控件辅助 ------------------- //

    private Button MakeCardBtn(string label, bool primary, Action onClick, bool danger = false)
    {
        var btn = new Button
        {
            Content = label,
            Style = (Style)Resources["TbPillBtn"],
            Padding = new Thickness(9, 4, 9, 4),
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 6, 0),
            Background = danger ? palette.ErrorBadgeBg : (primary ? palette.Accent : palette.ButtonBg),
            Foreground = danger ? palette.ErrorBadgeFg : (primary ? Brushes.White : palette.Foreground),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private bool ShowTwoFieldEditor(
        Window owner, string title, string l1, string v1, string l2, string v2,
        out string out1, out string out2, bool allowEmptyFirst = false)
    {
        var dlg = new Window
        {
            Title = title,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            Background = palette.DrawerBg,
        };
        var sp = new StackPanel { Margin = new Thickness(16) };
        sp.Children.Add(new TextBlock { Text = l1, Foreground = palette.SecondaryText, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var tb1 = new TextBox { Text = v1, Height = 32, Padding = new Thickness(8, 4, 8, 4), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 8) };
        StyleInput(tb1);
        sp.Children.Add(tb1);

        sp.Children.Add(new TextBlock { Text = l2, Foreground = palette.SecondaryText, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) });
        var tb2 = new TextBox { Text = v2, Height = 160, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(8), BorderThickness = new Thickness(1) };
        StyleInput(tb2);
        sp.Children.Add(tb2);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = "取消", Style = (Style)Resources["TbPillBtn"], Background = palette.ButtonBg, Foreground = palette.Foreground, Margin = new Thickness(0, 0, 8, 0) };
        var ok = new Button { Content = "保存", Style = (Style)Resources["TbPillBtn"], Background = palette.Accent, Foreground = Brushes.White };
        var r1 = "";
        var r2 = "";
        cancel.Click += (_, _) => dlg.DialogResult = false;
        ok.Click += (_, _) =>
        {
            if ((!allowEmptyFirst && string.IsNullOrWhiteSpace(tb1.Text)) || string.IsNullOrWhiteSpace(tb2.Text))
            {
                MessageBox.Show(dlg, "内容不能为空", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            r1 = tb1.Text.Trim();
            r2 = tb2.Text.Trim();
            dlg.DialogResult = true;
        };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        sp.Children.Add(row);
        dlg.Content = sp;
        var accepted = dlg.ShowDialog() == true;
        out1 = r1;
        out2 = r2;
        return accepted;
    }

    private static string UnescapeJsJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "null") return "";
        try { return JsonSerializer.Deserialize<string>(raw) ?? ""; }
        catch { return raw; }
    }
}
