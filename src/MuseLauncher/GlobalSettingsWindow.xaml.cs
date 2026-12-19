using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>全局设置弹窗：统一收敛外观主题、界面语言、自动审批分级、主任务面板开关、下载目录、凭证迁移与在线更新。</summary>
public partial class GlobalSettingsWindow : Window
{
    private readonly Func<bool> toggleTheme;
    private readonly Func<string, string> setLanguage;
    private readonly Func<int, int> setAutoApproveLevel;
    private readonly Func<bool> toggleTaskBoard;
    private readonly Func<bool> toggleSharedSpace;
    private readonly Func<bool> toggleSharedAutoArchive;
    private readonly Func<bool>? toggleFingerprintIsolation;
    private readonly Func<string> pickDownloadDir;
    private readonly Func<string> resetDownloadDir;
    private readonly Action openCredentials;
    private readonly Action? openSubscriptions;
    private readonly Action checkUpdate;
    private readonly bool hasUpdate;
    private readonly string currentVersion;
    private bool isDarkTheme;
    private string currentLanguagePref;
    private bool taskBoardEnabled;
    private bool sharedSpaceEnabled;
    private bool sharedAutoArchiveEnabled;
    private bool fingerprintIsolationEnabled;
    private string currentDownloadDir;
    private bool suppressLevelEvents = true;
    private ThemePalette palette;

    public GlobalSettingsWindow(
        bool isDarkTheme,
        string languagePref,
        int autoApproveLevel,
        bool taskBoardEnabled,
        bool sharedSpaceEnabled,
        bool sharedAutoArchiveEnabled,
        string downloadDir,
        string currentVersion,
        bool hasUpdate,
        Func<bool> toggleTheme,
        Func<string, string> setLanguage,
        Func<int, int> setAutoApproveLevel,
        Func<bool> toggleTaskBoard,
        Func<bool> toggleSharedSpace,
        Func<bool> toggleSharedAutoArchive,
        Func<string> pickDownloadDir,
        Func<string> resetDownloadDir,
        Action openCredentials,
        Action checkUpdate,
        Action? openSubscriptions = null,
        bool fingerprintIsolationEnabled = false,
        Func<bool>? toggleFingerprintIsolation = null)
    {
        this.isDarkTheme = isDarkTheme;
        currentLanguagePref = LanguageHelper.Normalize(languagePref);
        this.taskBoardEnabled = taskBoardEnabled;
        this.sharedSpaceEnabled = sharedSpaceEnabled;
        this.sharedAutoArchiveEnabled = sharedAutoArchiveEnabled;
        this.fingerprintIsolationEnabled = fingerprintIsolationEnabled;
        currentDownloadDir = downloadDir ?? "";
        this.toggleTheme = toggleTheme;
        this.setLanguage = setLanguage;
        this.setAutoApproveLevel = setAutoApproveLevel;
        this.toggleTaskBoard = toggleTaskBoard;
        this.toggleSharedSpace = toggleSharedSpace;
        this.toggleSharedAutoArchive = toggleSharedAutoArchive;
        this.toggleFingerprintIsolation = toggleFingerprintIsolation;
        this.pickDownloadDir = pickDownloadDir;
        this.resetDownloadDir = resetDownloadDir;
        this.openCredentials = openCredentials;
        this.openSubscriptions = openSubscriptions;
        this.checkUpdate = checkUpdate;
        this.hasUpdate = hasUpdate;
        this.currentVersion = currentVersion;
        palette = ThemePalette.For(isDarkTheme);

        InitializeComponent();
        SelectLevelRadio(autoApproveLevel);
        suppressLevelEvents = false;
        ApplyLanguage();
        RefreshDynamicText(autoApproveLevel);
        ApplyTheme();
    }

    private void SelectLevelRadio(int level)
    {
        var clamped = AutoApproveHelper.ClampLevel(level);
        RbLevel0.IsChecked = clamped == AutoApproveHelper.LevelOff;
        RbLevel1.IsChecked = clamped == AutoApproveHelper.LevelForeground;
        RbLevel2.IsChecked = clamped == AutoApproveHelper.LevelMultiAccount;
        RbLevel3.IsChecked = clamped == AutoApproveHelper.LevelFullBackground;
    }

    private void ApplyLanguage()
    {
        Title = Strings.GsTitle;
        LblTheme.Text = Strings.GsThemeTitle;
        LblLanguage.Text = Strings.GsLangTitle;
        BtnLangSystem.Content = Strings.GsLangSystem;
        BtnLangZh.Content = Strings.GsLangZh;
        BtnLangEn.Content = Strings.GsLangEn;

        LblAutoApprove.Text = Strings.GsAutoApproveTitle;
        SubAutoApprove.Text = Strings.GsAutoApproveHint;
        TxtL0Title.Text = Strings.GsAutoApproveL0Title;
        TxtL0Desc.Text = Strings.GsAutoApproveL0Desc;
        TxtL1Title.Text = Strings.GsAutoApproveL1Title;
        TxtL1Desc.Text = Strings.GsAutoApproveL1Desc;
        TxtL2Title.Text = Strings.GsAutoApproveL2Title;
        TxtL2Desc.Text = Strings.GsAutoApproveL2Desc;
        TxtL3Title.Text = Strings.GsAutoApproveL3Title;
        TxtL3Desc.Text = Strings.GsAutoApproveL3Desc;

        LblTaskBoard.Text = Strings.GsTaskBoardTitle;
        SubTaskBoard.Text = Strings.GsTaskBoardSub;

        LblSharedSpace.Text = Strings.GsSharedSpaceTitle;
        SubSharedSpace.Text = Strings.GsSharedSpaceSub;
        LblSharedAutoArchive.Text = Strings.GsSharedAutoArchiveLabel;

        LblFingerprint.Text = Strings.IsChinese ? "设备指纹与环境隔离" : "Device Fingerprint Isolation";
        SubFingerprint.Text = Strings.IsChinese
            ? "每号独立固定 Windows Chrome UA / Sec-CH-UA、核数与内存、Canvas / WebAudio 噪声及 WebRTC 防 IP 泄露；各号时区与语言可在账号配置中单独指定。"
            : "Per-account deterministic Windows Chrome UA / Sec-CH-UA, CPU/RAM, Canvas/WebAudio noise, and WebRTC IP leak protection. Timezone & language can be set per account anytime.";

        LblDownload.Text = Strings.GsDownloadTitle;
        BtnResetDir.Content = Strings.GsDownloadReset;
        BtnPickDir.Content = Strings.GsDownloadPick;

        LblSubscriptions.Text = Strings.IsChinese ? "代理订阅（内置进程引擎）" : "Proxy Subscriptions (Embedded Engine)";
        SubSubscriptions.Text = Strings.IsChinese
            ? "支持 VLESS / Trojan / SS / Hy2 / Clash / sing-box 订阅，进程内直连无子进程（无 VPN 分流）"
            : "Import VLESS / Trojan / SS / Hy2 / Clash / sing-box subscriptions (in-process engine, no VPN)";
        BtnSubscriptions.Content = Strings.IsChinese ? "管理" : "Manage";

        LblCredentials.Text = Strings.GsCredentialsTitle;
        SubCredentials.Text = Strings.GsCredentialsSub;
        BtnCredentials.Content = Strings.GsCredentialsBtn;

        LblUpdate.Text = Strings.GsUpdateTitle;
        BtnClose.Content = Strings.GsDone;
    }

    private void RefreshDynamicText(int level)
    {
        SubTheme.Text = isDarkTheme ? Strings.GsThemeSubDark : Strings.GsThemeSubLight;
        BtnThemeToggle.Content = isDarkTheme ? Strings.GsThemeBtnToLight : Strings.GsThemeBtnToDark;

        SubLanguage.Text = currentLanguagePref switch
        {
            LanguageHelper.Zh => Strings.GsLangSubZh,
            LanguageHelper.En => Strings.GsLangSubEn,
            _ => Strings.GsLangSubSystem,
        };
        RefreshLanguageButtonsVisual();

        AutoApproveBadge.Text = level == AutoApproveHelper.LevelOff
            ? Strings.GsAutoApproveOff
            : $"L{level} · {Strings.AutoApproveLevelShortName(level)}";
        AutoApproveBadge.Foreground = level > AutoApproveHelper.LevelOff ? palette.Accent : palette.MutedText;

        RefreshTaskBoardToggleVisual();
        RefreshSharedSpaceToggleVisual();
        RefreshFingerprintToggleVisual();

        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;

        SubUpdate.Text = hasUpdate
            ? Strings.F(nameof(Strings.GsUpdateSubHasUpdateFmt), currentVersion)
            : Strings.F(nameof(Strings.GsUpdateSubCurrentFmt), currentVersion);
        BtnCheckUpdate.Content = hasUpdate ? Strings.GsUpdateBtnView : Strings.GsUpdateBtnCheck;
    }

    private void RefreshLanguageButtonsVisual()
    {
        StyleLangButton(BtnLangSystem, currentLanguagePref == LanguageHelper.System);
        StyleLangButton(BtnLangZh, currentLanguagePref == LanguageHelper.Zh);
        StyleLangButton(BtnLangEn, currentLanguagePref == LanguageHelper.En);
    }

    private void StyleLangButton(Button btn, bool selected)
    {
        btn.Background = selected ? palette.Accent : palette.ButtonBg;
        btn.Foreground = selected ? Brushes.White : palette.Foreground;
    }

    private void RefreshTaskBoardToggleVisual()
    {
        BtnTaskBoardToggle.Content = taskBoardEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnTaskBoardToggle.Background = taskBoardEnabled ? palette.Accent : palette.ButtonBg;
        BtnTaskBoardToggle.Foreground = taskBoardEnabled ? Brushes.White : palette.Foreground;
    }

    private void RefreshSharedSpaceToggleVisual()
    {
        BtnSharedSpaceToggle.Content = sharedSpaceEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnSharedSpaceToggle.Background = sharedSpaceEnabled ? palette.Accent : palette.ButtonBg;
        BtnSharedSpaceToggle.Foreground = sharedSpaceEnabled ? Brushes.White : palette.Foreground;

        BtnSharedAutoArchiveToggle.Content = sharedAutoArchiveEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnSharedAutoArchiveToggle.Background = sharedAutoArchiveEnabled ? palette.Accent : palette.ButtonBg;
        BtnSharedAutoArchiveToggle.Foreground = sharedAutoArchiveEnabled ? Brushes.White : palette.Foreground;
    }

    private void RefreshFingerprintToggleVisual()
    {
        BtnFingerprintToggle.Content = fingerprintIsolationEnabled ? Strings.GsStateOn : Strings.GsStateOff;
        BtnFingerprintToggle.Background = fingerprintIsolationEnabled ? palette.Accent : palette.ButtonBg;
        BtnFingerprintToggle.Foreground = fingerprintIsolationEnabled ? Brushes.White : palette.Foreground;
    }

    private void ApplyTheme()
    {
        Background = palette.DrawerBg;
        foreach (var card in new[] { CardTheme, CardLanguage, CardAutoApprove, CardTaskBoard, CardSharedSpace, CardFingerprint, CardDownload, CardSubscriptions, CardCredentials, CardUpdate })
            card.Background = palette.CardBg;
        foreach (var title in new[] { LblTheme, LblLanguage, LblAutoApprove, LblTaskBoard, LblSharedSpace, LblFingerprint, LblDownload, LblSubscriptions, LblCredentials, LblUpdate, TxtL0Title, TxtL1Title, TxtL2Title, TxtL3Title })
            title.Foreground = palette.Foreground;
        foreach (var sub in new[] { SubTheme, SubLanguage, SubAutoApprove, SubTaskBoard, SubSharedSpace, LblSharedAutoArchive, SubFingerprint, SubDownload, SubSubscriptions, SubCredentials, SubUpdate, TxtL0Desc, TxtL1Desc, TxtL2Desc, TxtL3Desc })
            sub.Foreground = palette.MutedText;
        foreach (var btn in new[] { BtnThemeToggle, BtnResetDir, BtnPickDir, BtnSubscriptions, BtnCredentials, BtnCheckUpdate })
        {
            btn.Background = palette.ButtonBg;
            btn.Foreground = palette.Foreground;
        }
        RefreshLanguageButtonsVisual();
        RefreshTaskBoardToggleVisual();
        RefreshSharedSpaceToggleVisual();
        RefreshFingerprintToggleVisual();
        if (hasUpdate)
        {
            BtnCheckUpdate.Background = palette.Accent;
            BtnCheckUpdate.Foreground = Brushes.White;
        }
        BtnClose.Background = palette.Accent;
    }

    private void OnThemeToggleClick(object sender, RoutedEventArgs e)
    {
        isDarkTheme = toggleTheme();
        palette = ThemePalette.For(isDarkTheme);
        ApplyTheme();
        RefreshDynamicText(CurrentSelectedLevel());
    }

    private void OnLangSystemClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.System);
    private void OnLangZhClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.Zh);
    private void OnLangEnClick(object sender, RoutedEventArgs e) => SwitchLanguage(LanguageHelper.En);

    private void SwitchLanguage(string chosen)
    {
        if (chosen == currentLanguagePref) return;
        currentLanguagePref = LanguageHelper.Normalize(setLanguage(chosen));
        ApplyLanguage();
        RefreshDynamicText(CurrentSelectedLevel());
    }

    private void OnTaskBoardToggleClick(object sender, RoutedEventArgs e)
    {
        taskBoardEnabled = toggleTaskBoard();
        RefreshTaskBoardToggleVisual();
    }

    private void OnSharedSpaceToggleClick(object sender, RoutedEventArgs e)
    {
        sharedSpaceEnabled = toggleSharedSpace();
        RefreshSharedSpaceToggleVisual();
    }

    private void OnSharedAutoArchiveToggleClick(object sender, RoutedEventArgs e)
    {
        sharedAutoArchiveEnabled = toggleSharedAutoArchive();
        RefreshSharedSpaceToggleVisual();
    }

    private void OnFingerprintToggleClick(object sender, RoutedEventArgs e)
    {
        if (toggleFingerprintIsolation == null) return;
        fingerprintIsolationEnabled = toggleFingerprintIsolation();
        RefreshFingerprintToggleVisual();
    }

    private int CurrentSelectedLevel()
    {
        if (RbLevel3.IsChecked == true) return AutoApproveHelper.LevelFullBackground;
        if (RbLevel2.IsChecked == true) return AutoApproveHelper.LevelMultiAccount;
        if (RbLevel1.IsChecked == true) return AutoApproveHelper.LevelForeground;
        return AutoApproveHelper.LevelOff;
    }

    private void OnLevelChecked(object sender, RoutedEventArgs e)
    {
        if (suppressLevelEvents) return;
        var chosen = CurrentSelectedLevel();
        var applied = setAutoApproveLevel(chosen);
        if (applied != chosen)
        {
            suppressLevelEvents = true;
            SelectLevelRadio(applied);
            suppressLevelEvents = false;
        }
        AutoApproveBadge.Text = applied == AutoApproveHelper.LevelOff
            ? Strings.GsAutoApproveOff
            : $"L{applied} · {Strings.AutoApproveLevelShortName(applied)}";
        AutoApproveBadge.Foreground = applied > AutoApproveHelper.LevelOff ? palette.Accent : palette.MutedText;
    }

    private void OnPickDirClick(object sender, RoutedEventArgs e)
    {
        currentDownloadDir = pickDownloadDir() ?? "";
        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnResetDirClick(object sender, RoutedEventArgs e)
    {
        currentDownloadDir = resetDownloadDir() ?? "";
        SubDownload.Text = string.IsNullOrWhiteSpace(currentDownloadDir) ? Strings.GsDownloadDefault : currentDownloadDir;
        BtnResetDir.Visibility = string.IsNullOrWhiteSpace(currentDownloadDir) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnSubscriptionsClick(object sender, RoutedEventArgs e)
    {
        openSubscriptions?.Invoke();
    }

    private void OnCredentialsClick(object sender, RoutedEventArgs e)
    {
        Close();
        openCredentials();
    }

    private void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        Close();
        checkUpdate();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
