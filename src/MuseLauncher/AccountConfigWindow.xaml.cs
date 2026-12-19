using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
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
    private sealed record ComboChoice(string Value, string Label);

    private bool testing;
    private bool detecting;
    private bool geoMatching;
    private string avatarImagePath = "";
    private string selectedProxySubId = "";
    private string selectedProxyNodeName = "";
    private string draftFpSeed = "";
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
        draftFpSeed = string.IsNullOrWhiteSpace(account.FpSeed) ? FingerprintProfile.GenerateSeed() : account.FpSeed.Trim();
        PopulateFingerprintChoices(account.FpTimezone, account.FpLanguage);
        RefreshFingerprintSummary();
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
        FingerprintSection.Visibility = Visibility.Collapsed;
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
        LblFingerprint.Text = Strings.IsChinese ? "时区、语言与指纹隔离" : "Timezone, Language & Fingerprint";
        LblTimezone.Text = Strings.IsChinese ? "时区" : "Timezone";
        LblAccountLang.Text = Strings.IsChinese ? "浏览器语言" : "Browser Language";
        GeoMatchBtn.Content = Strings.IsChinese ? "按代理匹配" : "Match IP";
        GeoMatchBtn.ToolTip = Strings.IsChinese
            ? "严格通过当前填写的代理检测出口国家与时区，自动填入时区与语言"
            : "Detect exit timezone and language strictly via the entered proxy";
        RerollSeedBtn.Content = Strings.IsChinese ? "换种子" : "New Seed";
        TvFpHint.Text = Strings.IsChinese
            ? "修改时区 / 语言 / 种子后保存将自动重建本号浏览器环境"
            : "Saving timezone, language, or seed changes rebuilds this account's browser";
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
        Resources["ComboPopupBg"] = palette.CardBg;
        Resources["ComboItemHoverBg"] = palette.RowActiveBg;
        Resources["ComboItemText"] = palette.Foreground;
        foreach (var label in new[] { LblAvatar, LblName, LblProxy, LblFingerprint, LblTags })
            label.Foreground = palette.Foreground;
        foreach (var hint in new[] { HintAvatar, HintProxy1, HintProxy2, HintTags, TestStatus, LblTimezone, LblAccountLang, TvFpHint })
            hint.Foreground = palette.MutedText;
        ForceProxyCheck.Foreground = palette.SecondaryText;
        FpInfoCard.Background = palette.CardBg;
        FpInfoCard.BorderBrush = palette.BorderBrush;
        TvFpSummary.Foreground = palette.Foreground;

        foreach (var input in new[] { AvatarInput, NameInput, ProxyInput, TagsInput })
        {
            input.Foreground = palette.Foreground;
            input.CaretBrush = palette.Foreground;
            input.Background = palette.InputBg;
            input.BorderBrush = palette.BorderBrush;
        }
        foreach (var combo in new[] { TimezoneCombo, AccountLangCombo })
        {
            combo.Foreground = palette.Foreground;
            combo.Background = palette.InputBg;
            combo.BorderBrush = palette.BorderBrush;
        }
        foreach (var btn in new[] { UploadAvatarBtn, ClearAvatarBtn, PickNodeBtn, DetectBtn, TestBtn, GeoMatchBtn, RerollSeedBtn, ShortcutBtn, CancelBtn })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        SaveBtn.Background = palette.Accent;
        RefreshFingerprintSummary();
    }

    private void PopulateFingerprintChoices(string? currentTz, string? currentLang)
    {
        var normTz = FingerprintProfile.NormalizeTimezone(currentTz);
        var tzItems = FingerprintProfile.TimezoneOptions
            .Select(o => new ComboChoice(o.Value, o.Label(Strings.IsChinese)))
            .ToList();
        if (!string.IsNullOrEmpty(normTz) && !tzItems.Any(i => string.Equals(i.Value, normTz, StringComparison.Ordinal)))
            tzItems.Add(new ComboChoice(normTz, normTz));
        TimezoneCombo.ItemsSource = tzItems;
        TimezoneCombo.SelectedItem = tzItems.FirstOrDefault(i => string.Equals(i.Value, normTz, StringComparison.Ordinal)) ?? tzItems[0];

        var normLang = FingerprintProfile.NormalizeLanguage(currentLang);
        var langItems = FingerprintProfile.LanguageOptions
            .Select(o => new ComboChoice(o.Value, o.Label(Strings.IsChinese)))
            .ToList();
        if (!string.IsNullOrEmpty(normLang) && !langItems.Any(i => string.Equals(i.Value, normLang, StringComparison.OrdinalIgnoreCase)))
            langItems.Add(new ComboChoice(normLang, normLang));
        AccountLangCombo.ItemsSource = langItems;
        AccountLangCombo.SelectedItem = langItems.FirstOrDefault(i => string.Equals(i.Value, normLang, StringComparison.OrdinalIgnoreCase)) ?? langItems[0];
    }

    private void RefreshFingerprintSummary()
    {
        if (TvFpSummary == null || originalPool != null) return;
        var globalOn = accountsStore?.IsFingerprintIsolationEnabled() == true;
        var fp = FingerprintProfile.Resolve(accountId, draftFpSeed, null, SelectedTimezone(), SelectedLanguage(), globalOn);
        TvFpSummary.Text = fp.SummaryText(Strings.IsChinese);
        FpGlobalStateBadge.Text = globalOn
            ? (Strings.IsChinese ? "全局设备指纹：已开启" : "Global FP: ON")
            : (Strings.IsChinese ? "全局设备指纹：关闭（仅时区/语言生效）" : "Global FP: OFF (TZ/Lang only)");
        FpGlobalStateBadge.Foreground = globalOn ? palette.Accent : palette.MutedText;
    }

    private string SelectedTimezone()
        => (TimezoneCombo.SelectedItem as ComboChoice)?.Value ?? "";

    private string SelectedLanguage()
        => (AccountLangCombo.SelectedItem as ComboChoice)?.Value ?? "";

    private void OnRerollSeedClick(object sender, RoutedEventArgs e)
    {
        draftFpSeed = FingerprintProfile.GenerateSeed();
        RefreshFingerprintSummary();
        TestStatus.Text = Strings.IsChinese
            ? $"已生成新指纹种子 #{draftFpSeed[..8]}"
            : $"New fingerprint seed #{draftFpSeed[..8]}";
    }

    private async void OnGeoMatchClick(object sender, RoutedEventArgs e)
    {
        if (geoMatching) return;
        var rawProxy = ProxyInput.Text.Trim();
        if (string.IsNullOrEmpty(rawProxy))
        {
            TestStatus.Text = Strings.IsChinese
                ? "请先填写代理地址，再按代理出口 IP 匹配时区与语言"
                : "Enter a proxy address first to match its exit timezone & language";
            return;
        }
        geoMatching = true;
        GeoMatchBtn.IsEnabled = false;
        TestStatus.Text = Strings.IsChinese ? "正在通过代理查询出口时区..." : "Detecting proxy exit timezone...";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await using var lease = await ProxyTransportLease.AcquireAsync(rawProxy, timeout.Token);
            using var http = lease.CreateHttpClient(TimeSpan.FromSeconds(10));
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", JarvisFsClient.DefaultUserAgent);

            string? tz = null;
            string? cc = null;
            try
            {
                using var resp = await http.GetAsync("https://ipwho.is/", timeout.Token);
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(timeout.Token);
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("success", out var okEl) || okEl.ValueKind != JsonValueKind.False)
                    {
                        if (root.TryGetProperty("country_code", out var ccEl) && ccEl.ValueKind == JsonValueKind.String)
                            cc = ccEl.GetString();
                        if (root.TryGetProperty("timezone", out var tzObj) && tzObj.ValueKind == JsonValueKind.Object
                            && tzObj.TryGetProperty("id", out var tzIdEl) && tzIdEl.ValueKind == JsonValueKind.String)
                            tz = tzIdEl.GetString();
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }

            if (string.IsNullOrEmpty(tz))
            {
                using var resp2 = await http.GetAsync("https://ipapi.co/json/", timeout.Token);
                if (resp2.IsSuccessStatusCode)
                {
                    var body2 = await resp2.Content.ReadAsStringAsync(timeout.Token);
                    using var doc2 = JsonDocument.Parse(body2);
                    var root2 = doc2.RootElement;
                    if (root2.TryGetProperty("timezone", out var tzEl2) && tzEl2.ValueKind == JsonValueKind.String)
                        tz = tzEl2.GetString();
                    if (string.IsNullOrEmpty(cc) && root2.TryGetProperty("country_code", out var ccEl2) && ccEl2.ValueKind == JsonValueKind.String)
                        cc = ccEl2.GetString();
                }
            }

            if (lifetime.IsCancellationRequested) return;
            var (fallbackTz, guessedLang) = FingerprintProfile.GuessRegionFromCountryCode(cc);
            var finalTz = FingerprintProfile.IsValidTimezone(tz) ? tz!.Trim() : fallbackTz;
            var finalLang = !string.IsNullOrEmpty(guessedLang) ? guessedLang : SelectedLanguage();

            if (string.IsNullOrEmpty(finalTz) && string.IsNullOrEmpty(finalLang))
            {
                TestStatus.Text = Strings.IsChinese ? "未识别到代理出口地区" : "Could not detect proxy exit region";
                return;
            }

            PopulateFingerprintChoices(
                !string.IsNullOrEmpty(finalTz) ? finalTz : SelectedTimezone(),
                !string.IsNullOrEmpty(finalLang) ? finalLang : SelectedLanguage());
            RefreshFingerprintSummary();
            TestStatus.Text = Strings.IsChinese
                ? $"已匹配出口({cc ?? "?"})：{(string.IsNullOrEmpty(finalTz) ? "保持" : finalTz)} · {(string.IsNullOrEmpty(finalLang) ? "保持" : finalLang)}"
                : $"Matched ({cc ?? "?"}): {finalTz} · {finalLang}";
        }
        catch (OperationCanceledException)
        {
            if (!lifetime.IsCancellationRequested) TestStatus.Text = Strings.ConfigProxyTimeout;
        }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested)
                TestStatus.Text = Strings.IsChinese ? "出口地区匹配失败（已阻断直连）" : "Region match failed (direct blocked)";
            Log.I("MuseFp", "geo match failed: " + ex.GetType().Name);
        }
        finally
        {
            geoMatching = false;
            if (!lifetime.IsCancellationRequested) GeoMatchBtn.IsEnabled = true;
        }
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
            draft.FpSeed = draftFpSeed;
            draft.FpTimezone = FingerprintProfile.NormalizeTimezone(SelectedTimezone());
            draft.FpLanguage = FingerprintProfile.NormalizeLanguage(SelectedLanguage());
            draft.Tags = tags;

            // 账密与用户名中的 country/session 以及时区/语言/指纹种子均属于浏览器环境快照，生效配置变化时重建环境。
            var fpGlobalOn = accountsStore?.IsFingerprintIsolationEnabled() == true;
            ProxyChanged = draft.Proxy != original.Proxy
                || draft.ForceProxy != original.ForceProxy
                || (fpGlobalOn && draft.FpSeed != original.FpSeed)
                || draft.FpTimezone != original.FpTimezone
                || draft.FpLanguage != original.FpLanguage;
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
