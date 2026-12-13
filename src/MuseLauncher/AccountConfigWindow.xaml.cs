using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>配置采用独立草稿，保存失败不会修改正在运行的账号。</summary>
public partial class AccountConfigWindow : Window
{
    private static readonly Uri TestUri = new("https://www.gstatic.com/generate_204");
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private readonly Account? original;
    private readonly long accountId;
    private readonly MergedAccountPool? originalPool;
    private readonly Account? poolFallbackMember;
    private readonly string avatarDirectory;
    private readonly Action<Account>? save;
    private readonly Action<MergedAccountPool, bool>? savePool;
    private readonly ThemePalette palette;
    private readonly CancellationTokenSource lifetime = new();
    private bool testing;
    private bool detecting;
    private string avatarImagePath = "";
    private string selectedProxySubId = "";
    private string selectedProxyNodeName = "";
    private bool updatingProxyProgrammatically;
    private readonly ProxySubscriptionStore subStore = ProxySubscriptionDialogs.CreateDefaultStore();
    private readonly AccountsStore? accountsStore;

    public bool Saved { get; private set; }
    public bool ProxyChanged { get; private set; }

    public AccountConfigWindow(Account account, Action<Account> save, string? avatarDirectory = null, ThemePalette? palette = null, AccountsStore? accountsStore = null)
    {
        original = account.Clone();
        accountId = account.Id;
        this.accountsStore = accountsStore;
        this.avatarDirectory = Path.GetFullPath(avatarDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher", "Avatars"));
        this.save = save;
        this.palette = palette ?? ThemePalette.Dark;
        InitializeComponent();
        ApplyLanguage();
        ApplyTheme();

        AvatarInput.Text = account.Avatar;
        LoadAvatarImage(account.AvatarImage);
        NameInput.Text = account.Name;
        selectedProxySubId = account.ProxySubId ?? "";
        selectedProxyNodeName = account.ProxyNodeName ?? "";
        updatingProxyProgrammatically = true;
        ProxyInput.Text = account.Proxy;
        updatingProxyProgrammatically = false;
        UpdateProxyNodeBadge();
        ForceProxyCheck.IsChecked = account.ForceProxy;
        TagsInput.Text = string.Join(", ", account.Tags);
        UpdateTile();
        Loaded += (_, _) => NameInput.Focus();
        Closed += (_, _) => lifetime.Cancel();
    }

    /// <summary>合并工作组配置入口：与普通账号共用完全一致的配置面板（头像/名称/统一代理/标签/桌面快捷方式）。</summary>
    public AccountConfigWindow(
        MergedAccountPool pool,
        Account? activeMember,
        Action<MergedAccountPool, bool> savePool,
        string? avatarDirectory = null,
        ThemePalette? palette = null)
    {
        originalPool = pool;
        poolFallbackMember = activeMember;
        this.avatarDirectory = Path.GetFullPath(avatarDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher", "Avatars"));
        this.savePool = savePool;
        this.palette = palette ?? ThemePalette.Dark;
        InitializeComponent();
        ApplyLanguage();
        ApplyTheme();

        var initAvatar = !string.IsNullOrWhiteSpace(pool.Avatar) ? pool.Avatar : (activeMember?.Avatar ?? "m");
        var initImg = !string.IsNullOrWhiteSpace(pool.AvatarImage) ? pool.AvatarImage : "";
        var initProxy = !string.IsNullOrWhiteSpace(pool.Proxy) ? pool.Proxy : (activeMember?.Proxy ?? "");
        var initForce = !string.IsNullOrWhiteSpace(pool.Proxy) ? pool.ForceProxy : (activeMember?.ForceProxy == true);

        AvatarInput.Text = initAvatar;
        LoadAvatarImage(initImg);
        NameInput.Text = pool.Name;
        updatingProxyProgrammatically = true;
        ProxyInput.Text = initProxy;
        updatingProxyProgrammatically = false;
        UpdateProxyNodeBadge();
        ForceProxyCheck.IsChecked = initForce;
        TagsInput.Text = string.Join(", ", pool.Tags);
        UpdateTile();
        Loaded += (_, _) => NameInput.Focus();
        Closed += (_, _) => lifetime.Cancel();
    }

    private void ApplyLanguage()
    {
        Title = Strings.ConfigTitle;
        LblAvatar.Text = Strings.ConfigAvatar;
        UploadAvatarBtn.Content = Strings.ConfigAvatarPick;
        ClearAvatarBtn.Content = Strings.ConfigAvatarReset;
        HintAvatar.Text = Strings.ConfigAvatarHint;
        LblName.Text = Strings.ConfigName;
        LblProxy.Text = Strings.ConfigProxy;
        PickNodeBtn.Content = Strings.IsChinese ? "选节点" : "Nodes";
        DetectBtn.Content = Strings.ConfigProxyDetect;
        TestBtn.Content = Strings.ConfigProxyTest;
        ForceProxyCheck.Content = Strings.ConfigProxyForceCheck;
        HintProxy1.Text = Strings.ConfigProxyHint;
        HintProxy2.Text = Strings.ConfigProxyHint2;
        LblTags.Text = Strings.ConfigTags;
        HintTags.Text = Strings.ConfigTagsFullHint;
        ShortcutBtn.Content = Strings.ConfigShortcutBtn;
        ShortcutBtn.ToolTip = Strings.ConfigShortcutTooltip;
        SaveBtn.Content = Strings.ConfigSave;
        CancelBtn.Content = Strings.BtnCancel;
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        TilePreview.Background = palette.TileBg;
        TileText.Foreground = palette.Accent;
        foreach (var label in new[] { LblAvatar, LblName, LblProxy, LblTags })
            label.Foreground = palette.Foreground;
        foreach (var hint in new[] { HintAvatar, HintProxy1, HintProxy2, HintTags, TestStatus })
            hint.Foreground = palette.MutedText;
        ForceProxyCheck.Foreground = palette.SecondaryText;

        foreach (var input in new[] { AvatarInput, NameInput, ProxyInput, TagsInput })
        {
            input.Foreground = palette.Foreground;
            input.CaretBrush = palette.Foreground;
            input.Background = palette.InputBg;
            input.BorderBrush = palette.BorderBrush;
        }
        foreach (var btn in new[] { UploadAvatarBtn, ClearAvatarBtn, PickNodeBtn, DetectBtn, TestBtn, ShortcutBtn, CancelBtn })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        SaveBtn.Background = palette.Accent;
    }

    private static string LimitText(string text, int length)
    {
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        var elements = new List<string>();
        while (elements.Count < length && enumerator.MoveNext()) elements.Add(enumerator.GetTextElement());
        return string.Concat(elements);
    }

    private void LoadAvatarImage(string path)
    {
        avatarImagePath = path ?? "";
        AvatarImagePreview.Source = null;
        if (avatarImagePath.Length > 0)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 128;
                using var stream = File.OpenRead(avatarImagePath);
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                AvatarImagePreview.Source = image;
            }
            catch (Exception ex) when (ex is IOException or FileFormatException or UnauthorizedAccessException or NotSupportedException
                or InvalidOperationException or ArgumentException or FormatException or OutOfMemoryException)
            {
                // 暂时不可读时保留路径，避免仅编辑名称就清掉原头像配置。
            }
        }
        if (AvatarImagePreview.Source == null && originalPool == null && accountId > 0)
        {
            var museBmp = AvatarStore.LoadMuseAvatar(accountId);
            if (museBmp != null) AvatarImagePreview.Source = museBmp;
        }
        AvatarImagePreview.Visibility = AvatarImagePreview.Source == null
            ? Visibility.Collapsed : Visibility.Visible;
        TileText.Visibility = AvatarImagePreview.Source == null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTile()
    {
        if (TileText == null) return;
        var avatar = LimitText(AvatarInput.Text.Trim(), 2);
        var display = string.IsNullOrEmpty(avatar) ? "m" : avatar;
        TileText.Text = display;
        var count = new StringInfo(display).LengthInTextElements;
        var hasWide = display.Any(ch => ch > 0x2E7F || char.IsSurrogate(ch));
        TileText.FontSize = display == "m" ? 24 : count <= 1 ? (hasWide ? 20 : 22) : (hasWide ? 15 : 18);
    }

    private void OnAvatarChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateTile();

    private void OnChooseAvatarClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.ConfigAvatarDialogTitle,
            Filter = Strings.ConfigAvatarDialogFilter,
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) == true)
        {
            try
            {
                var extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
                if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
                    throw new InvalidDataException(Strings.ConfigAvatarInvalidType);
                if (new FileInfo(dialog.FileName).Length > 5 * 1024 * 1024)
                    throw new InvalidDataException(Strings.ConfigAvatarTooLarge);
                var previous = avatarImagePath;
                LoadAvatarImage(dialog.FileName);
                if (AvatarImagePreview.Source == null)
                {
                    LoadAvatarImage(previous);
                    TestStatus.Text = Strings.ConfigAvatarReadCorrupt;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                TestStatus.Text = Strings.F(nameof(Strings.ConfigAvatarReadFailedFmt), ex.Message);
            }
        }
    }

    private void OnResetAvatarClick(object sender, RoutedEventArgs e)
    {
        AvatarInput.Text = "m";
        LoadAvatarImage("");
    }

    private void OnCreateShortcutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var avatar = LimitText(AvatarInput.Text.Trim(), 2);
            if (originalPool != null)
            {
                var previewPool = new MergedAccountPool
                {
                    Id = originalPool.Id,
                    Name = LimitText(NameInput.Text.Trim(), 24),
                    Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar,
                    AvatarImage = avatarImagePath,
                };
                if (string.IsNullOrWhiteSpace(previewPool.Name)) previewPool.Name = originalPool.Name;
                var poolPath = DesktopShortcutHelper.CreatePoolShortcut(previewPool, poolFallbackMember, palette);
                TestStatus.Text = Strings.F(nameof(Strings.ConfigShortcutCreatedFmt), Path.GetFileName(poolPath));
                return;
            }
            var preview = original!.Clone();
            preview.Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar;
            preview.AvatarImage = avatarImagePath;
            var name = LimitText(NameInput.Text.Trim(), 16);
            if (!string.IsNullOrEmpty(name)) preview.Name = name;

            var path = DesktopShortcutHelper.CreateAccountShortcut(preview, palette);
            TestStatus.Text = Strings.F(nameof(Strings.ConfigShortcutCreatedFmt), Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            TestStatus.Text = Strings.F(nameof(Strings.ConfigShortcutFailedFmt), ex.Message);
            Log.I("Shortcut", "create failed: " + ex.GetType().Name);
        }
    }

    private string StoreAvatarImage(string existingImage, string prefix, out string? createdPath)
    {
        createdPath = null;
        if (avatarImagePath.Length == 0) return "";
        if (avatarImagePath == existingImage) return existingImage;
        var source = Path.GetFullPath(avatarImagePath);
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
            throw new InvalidDataException(Strings.ConfigAvatarInvalidType);
        var info = new FileInfo(source);
        if (!info.Exists || info.Length > 5 * 1024 * 1024)
            throw new InvalidDataException(Strings.ConfigAvatarMissingOrLarge);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        Directory.CreateDirectory(avatarDirectory);
        var destination = Path.Combine(avatarDirectory, prefix + "-" + hash + extension);
        if (!File.Exists(destination))
        {
            File.Copy(source, destination);
            createdPath = destination;
        }
        return destination;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string? createdAvatar = null;
        try
        {
            var avatar = LimitText(AvatarInput.Text.Trim(), 2);
            var proxy = ProxyInput.Text.Trim();
            var forceProxy = ForceProxyCheck.IsChecked == true;
            var isSingBox = ProxyUriParser.IsBridgeProtocol(proxy);
            if (isSingBox)
            {
                _ = ProxyUriParser.ToSingBoxOutbound(proxy);
            }
            else
            {
                var configuration = ProxyConfiguration.Parse(proxy);
                if (forceProxy && configuration == null)
                    throw new FormatException(Strings.ConfigProxyForceRequiresAddr);
            }
            var tags = TagsInput.Text.Split(',', '，').Select(t => LimitText(t.Trim(), 8))
                .Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (originalPool != null && savePool != null)
            {
                var safeId = new string(originalPool.Id.Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
                var draftPool = new MergedAccountPool
                {
                    Id = originalPool.Id,
                    Name = LimitText(NameInput.Text.Trim(), 24),
                    Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar,
                    Proxy = proxy,
                    ForceProxy = forceProxy,
                    Tags = tags,
                    ShortcutToken = originalPool.ShortcutToken,
                };
                if (string.IsNullOrWhiteSpace(draftPool.Name)) draftPool.Name = originalPool.Name;
                var prevProxy = !string.IsNullOrWhiteSpace(originalPool.Proxy) ? originalPool.Proxy : (poolFallbackMember?.Proxy ?? "");
                var prevForce = !string.IsNullOrWhiteSpace(originalPool.Proxy) ? originalPool.ForceProxy : (poolFallbackMember?.ForceProxy == true);
                ProxyChanged = draftPool.Proxy != prevProxy || draftPool.ForceProxy != prevForce;
                if (!ProxyChanged && string.IsNullOrWhiteSpace(originalPool.Proxy))
                {
                    draftPool.Proxy = "";
                    draftPool.ForceProxy = false;
                }
                draftPool.AvatarImage = StoreAvatarImage(originalPool.AvatarImage, "pool_" + safeId, out createdAvatar);
                savePool(draftPool, ProxyChanged);
                Saved = true;
                createdAvatar = null;
                DialogResult = true;
                return;
            }

            var draft = original!.Clone();
            draft.Avatar = string.IsNullOrEmpty(avatar) ? "m" : avatar;
            var name = LimitText(NameInput.Text.Trim(), 16);
            if (!string.IsNullOrEmpty(name)) draft.Name = name;
            draft.Proxy = proxy;
            draft.ProxySubId = selectedProxySubId;
            draft.ProxyNodeName = selectedProxyNodeName;
            draft.ForceProxy = forceProxy;
            draft.Tags = tags;

            // 账密与用户名中的 country/session 同样属于生效配置，不能只比较网关地址。
            ProxyChanged = draft.Proxy != original.Proxy || draft.ForceProxy != original.ForceProxy;
            draft.AvatarImage = StoreAvatarImage(original.AvatarImage, accountId.ToString(), out createdAvatar);
            save!(draft);

            Saved = true;
            // 旧头像仍可能被账号备份引用，保留以支持恢复。
            createdAvatar = null;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            TestStatus.Text = Strings.ConfigNotSavedPrefix + ex.Message;
        }
        finally
        {
            if (createdAvatar != null)
            {
                try { File.Delete(createdAvatar); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    TestStatus.Text += Strings.ConfigAvatarCleanupWarn;
                }
            }
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (testing) return;
        testing = true;
        TestBtn.IsEnabled = false;
        TestStatus.Text = Strings.ConfigProxyTesting;
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TestTimeout);
        try
        {
            var rawProxy = ProxyInput.Text.Trim();
            if (string.IsNullOrEmpty(rawProxy))
                throw new FormatException(Strings.ConfigProxyEmpty);

            if (ProxyUriParser.IsBridgeProtocol(rawProxy))
            {
                _ = ProxyUriParser.ToSingBoxOutbound(rawProxy);
                await using var sbBridge = await SingBoxProcessBridge.StartAsync(rawProxy, timeout.Token);
                using var sbHandler = new HttpClientHandler
                {
                    UseProxy = true,
                    Proxy = new WebProxy(sbBridge.Address),
                    AllowAutoRedirect = false,
                };
                using var sbClient = new HttpClient(sbHandler) { Timeout = TestTimeout };
                using var sbResp = await sbClient.GetAsync(TestUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var proto = ProxyUriParser.ProtocolLabel(rawProxy);
                TestStatus.Text = sbResp.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent
                    ? $"{Strings.F(nameof(Strings.ConfigProxyOkMsFmt), started.ElapsedMilliseconds)} · {proto}"
                    : Strings.F(nameof(Strings.ConfigProxyHttpStatusFmt), (int)sbResp.StatusCode);
                return;
            }

            var proxy = ProxyConfiguration.Parse(rawProxy)
                ?? throw new FormatException(Strings.ConfigProxyEmpty);
            // 与浏览器走完全相同的桥接/认证路径，SOCKS 测活不再只检查 TCP 端口。
            await using var bridge = await LoopbackProxyBridge.StartAsync(proxy, timeout.Token);
            using var handler = new HttpClientHandler
            {
                UseProxy = true,
                Proxy = new WebProxy(bridge.Address)
                {
                    Credentials = new NetworkCredential(bridge.Username, bridge.Password),
                },
                AllowAutoRedirect = false,
            };
            using var client = new HttpClient(handler) { Timeout = TestTimeout };
            using var response = await client.GetAsync(TestUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            TestStatus.Text = response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent
                ? Strings.F(nameof(Strings.ConfigProxyOkMsFmt), started.ElapsedMilliseconds)
                : Strings.F(nameof(Strings.ConfigProxyHttpStatusFmt), (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested) TestStatus.Text = Strings.ConfigProxyTimeout;
        }
        catch (Exception ex)
        {
            // 不拼入原始地址，避免将用户输入的账密记入错误或日志。
            TestStatus.Text = ex is FormatException or InvalidOperationException ? ex.Message
                : Strings.ConfigProxyReqFailed;
            Log.I("MuseProxy", "probe failed: " + ex.GetType().Name);
        }
        finally
        {
            testing = false;
            if (!lifetime.IsCancellationRequested) TestBtn.IsEnabled = true;
        }
    }

    private void OnProxyChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (updatingProxyProgrammatically) return;
        var raw = ProxyInput.Text.Trim();
        var matched = subStore.FindNodeByRawUri(raw);
        if (matched != null)
        {
            selectedProxySubId = matched.SubscriptionId;
            selectedProxyNodeName = matched.DisplayName;
        }
        else
        {
            selectedProxySubId = "";
            selectedProxyNodeName = ProxyUriParser.ExtractDisplayName(raw) ?? "";
        }
        UpdateProxyNodeBadge();
    }

    private void OnPickNodeClick(object sender, RoutedEventArgs e)
    {
        var storeForSync = accountsStore ?? new AccountsStore(new FileKeyValueStore(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher", "accounts.json")));
        var picked = ProxySubscriptionDialogs.ShowNodePickerDialog(
            this, subStore, storeForSync, ProxyInput.Text.Trim(), palette);
        if (picked == null) return;
        updatingProxyProgrammatically = true;
        ProxyInput.Text = picked.RawUri;
        updatingProxyProgrammatically = false;
        selectedProxySubId = picked.SubscriptionId;
        selectedProxyNodeName = picked.DisplayName;
        UpdateProxyNodeBadge();
        OnTestClick(sender, e);
    }

    private void UpdateProxyNodeBadge()
    {
        if (ProxyNodeBadge == null) return;
        var raw = ProxyInput?.Text.Trim() ?? "";
        if (string.IsNullOrEmpty(raw) || !ProxyUriParser.IsBridgeProtocol(raw))
        {
            ProxyNodeBadge.Visibility = Visibility.Collapsed;
            return;
        }
        var label = !string.IsNullOrEmpty(selectedProxyNodeName)
            ? selectedProxyNodeName
            : (subStore.FindNodeByRawUri(raw)?.DisplayName ?? ProxyUriParser.ExtractDisplayName(raw));
        if (!string.IsNullOrEmpty(label))
        {
            ProxyNodeBadge.Text = Strings.IsChinese
                ? $"当前节点：{label}（{ProxyUriParser.ProtocolLabel(raw)}）"
                : $"Bound node: {label} ({ProxyUriParser.ProtocolLabel(raw)})";
            ProxyNodeBadge.Visibility = Visibility.Visible;
        }
        else
        {
            ProxyNodeBadge.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnDetectClick(object sender, RoutedEventArgs e)
    {
        if (detecting) return;
        detecting = true;
        DetectBtn.IsEnabled = false;
        TestStatus.Text = Strings.ConfigProxyDetecting;
        try
        {
            var port = await Task.Run(ProxyUtil.ProbeLocalProxy, lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            if (port > 0)
            {
                ProxyInput.Text = ProxyUtil.ProxyUrlForPort(port);
                TestStatus.Text = string.Format(Strings.ConfigProxyDetectFound, port);
            }
            else TestStatus.Text = Strings.ConfigProxyDetectNone;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested) TestStatus.Text = Strings.ConfigProxyDetectFailed;
            Log.I("MuseProxy", "port probe failed: " + ex.GetType().Name);
        }
        finally
        {
            detecting = false;
            if (!lifetime.IsCancellationRequested) DetectBtn.IsEnabled = true;
        }
    }
}
