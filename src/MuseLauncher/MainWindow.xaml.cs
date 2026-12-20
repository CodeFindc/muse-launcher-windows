using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>窗口管理展示状态；协调器统一拥有创建中和常驻会话，实际释放淘汰资源。</summary>
public partial class MainWindow : Window
{
    private static readonly SolidColorBrush ReviewAmberBrush = CreateFrozenBrush(0xF5, 0x9E, 0x0B);
    private static readonly SolidColorBrush ReviewPillBrush = CreateFrozenBrush(0xD9, 0x77, 0x06);
    private static readonly SolidColorBrush RunningPillBrush = CreateFrozenBrush(0x2F, 0x7C, 0xF6);
    private static readonly SolidColorBrush EvictedPillBrush = CreateFrozenBrush(0x64, 0x74, 0x8B);
    private static readonly SolidColorBrush DonePillBrush = CreateFrozenBrush(0x22, 0xA8, 0x49);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private const int MaxAliveWebviews = 4;
    private const int MinSplashMs = 500;
    private const int SplashTimeoutMs = 8000;
    private readonly AccountsStore store;
    private readonly SessionCoordinator<AccountWebHost, BrowserSessionConfiguration> sessions;
    private readonly BrowserViewState viewState = new();
    private readonly TaskBoardStore taskBoard = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<long> changingAccounts = new();
    private readonly Dictionary<long, int> recoveryAttempts = new();
    private readonly string profilesRoot;
    private readonly string avatarDirectory;
    private readonly string startUrl;
    private readonly DispatcherTimer toastTimer;
    private readonly DispatcherTimer idleSuspendTimer;
    private CancellationTokenSource? transition;
    private AppUpdateHelper.ReleaseInfo? latestRelease;
    private bool checkingUpdate;
    private bool isDarkTheme = true;
    private int autoApproveLevel;
    private bool taskBoardEnabled;
    private bool fingerprintIsolationEnabled;
    private bool showingTaskTab;
    private bool taskListDirty = true;
    private ThemePalette palette = ThemePalette.Dark;
    private long splashShownAt;
    private long editId = -1;
    private long confirmDelId = -1;
    private bool fullscreen;
    private WindowState preFullscreenState = WindowState.Normal;
    private bool probingDisk;
    private bool probeDiskDirty;
    private bool closing;
    private bool closed;
    private bool drawerManuallyExpanded;
    private bool sidebarHidden;
    private bool drawerAutoCollapsed;
    private TextBox? renameInput;

    public MainWindow() : this(null, null, AccountWebHost.StartUrl) { }

    internal MainWindow(string? dataDirectory, string? profilesDirectory, string initialUrl)
    {
        profilesRoot = Path.GetFullPath(profilesDirectory ?? AccountWebHost.ProfilesRoot);
        startUrl = initialUrl;
        InitializeComponent();
        var appDir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher");
        avatarDirectory = Path.Combine(appDir, "Avatars");
        store = new AccountsStore(new FileKeyValueStore(Path.Combine(appDir, "accounts.json")),
            id => Directory.Exists(ProfilePath(id)));
        Strings.SetLanguage(store.GetLanguage());
        isDarkTheme = store.IsDarkTheme();
        autoApproveLevel = store.GetAutoApproveLevel();
        taskBoardEnabled = store.IsTaskBoardEnabled();
        fingerprintIsolationEnabled = store.IsFingerprintIsolationEnabled();
        InitSharedSpace(dataDirectory != null ? Path.Combine(dataDirectory, "SharedSpace") : null);
        InitMergedPools(dataDirectory ?? appDir);
        InitJarvisAndToolbox(dataDirectory ?? appDir);
        palette = ThemePalette.For(isDarkTheme);
        ApplyLanguage();
        ApplyThemeVisuals();
        UpdateGlobalSettingsBadge();
        RenderDrawerTabsAndPanels();
        VersionBadgeText.Text = "v" + UpdateService.CurrentVersion;

        sessions = new SessionCoordinator<AccountWebHost, BrowserSessionConfiguration>(MaxAliveWebviews,
            CreateWebViewAsync, host =>
            {
                if (!closing && !changingAccounts.Contains(host.AccountId) && taskBoardEnabled)
                {
                    taskBoard.MarkEvicted(host.AccountId);
                    RenderTaskBoard();
                }
                return host.DisposeAsync().AsTask();
            });
        toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.2) };
        toastTimer.Tick += (_, _) => { toastTimer.Stop(); ToastPopup.IsOpen = false; };
        idleSuspendTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        idleSuspendTimer.Tick += async (_, _) => await SuspendIdleBackgroundSessionsAsync();
        idleSuspendTimer.Start();

        Closing += OnClosing;
        Activated += (_, _) => ProbeNonAliveSoon();
        Deactivated += (_, _) => { toastTimer.Stop(); ToastPopup.IsOpen = false; };
        Loaded += async (_, _) =>
        {
            _ = Task.Run(() => AttachmentStagingHelper.WipeStaleStagingFiles(
                AttachmentStagingHelper.DefaultStagingDirectory,
                AttachmentStagingHelper.DefaultStaleTtl));
            CheckStoreNotice();
            RenderAccounts();
            if (store.IsFullscreen()) ApplyFullscreen(true);
            var current = store.GetCurrentId();
            if (current > 0 && viewState.AccountId == null) await SwitchTo(current, animate: true);
            ProbeNonAliveSoon();
            _ = AutoCheckUpdateSoonAsync();
        };
    }

    internal AccountsStore Accounts => store;
    internal IReadOnlyDictionary<long, AccountWebHost> HostedSessions => sessions.Snapshot();
    internal int HostedControlCount => WebContainer.Children.Count;
    internal BrowserViewState DisplayState => viewState;
    internal Task ActivateAccountAsync(long id) => SwitchTo(id, animate: true);

    private string ProfilePath(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        return Path.Combine(profilesRoot, "acct_" + id);
    }

    private void CheckStoreNotice()
    {
        var notice = store.TakeLoadNotice();
        if (notice == "recovered") Toast(Strings.ToastStoreRecoveredFull);
        else if (notice == "corrupt") Toast(Strings.ToastStoreCorruptFull);
    }

    public async void HandleLaunchCommands(string[] args)
    {
        if (closing || credentialTransferBusy || args == null || args.Length == 0) return;
        try
        {
#if DEBUG
            var command = LaunchCommands.Parse(args);
            if (!string.IsNullOrEmpty(command.StartPool)) await ActivateMergedPoolAsync(command.StartPool);
            else if (command.StartAccount > 0) await SwitchTo(command.StartAccount, animate: true);
            if (command.HasFullscreen) SetFullscreen(command.Fullscreen);
            if (command.ShowDrawer) OpenDrawer();
            if (command.SearchQuery != null) { OpenDrawer(); SearchInput.Text = command.SearchQuery; }
            if (command.HasOpenConfig)
            {
                var id = command.OpenConfigId > 0 ? command.OpenConfigId : store.GetCurrentId();
                await OpenConfigAsync(id);
            }
            if (command.AddAccount) await AddAccountAsync();
            if (command.HasDelAccount && command.DelAccountId > 0) await DeleteAccountAsync(command.DelAccountId);
            if (command.DumpAuth) await DumpAuthStateAsync();
#else
            var command = LaunchCommands.ParseSafeNavigation(args);
            if (!string.IsNullOrEmpty(command.StartPool)) await ActivateMergedPoolAsync(command.StartPool);
            else if (command.StartAccount > 0) await SwitchTo(command.StartAccount, animate: true);
            if (command.HasFullscreen) SetFullscreen(command.Fullscreen);
#endif
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastLaunchArgFailed, ex); }
    }

#if DEBUG
    private async Task DumpAuthStateAsync()
    {
        foreach (var account in store.All())
        {
            if (!sessions.Snapshot().TryGetValue(account.Id, out var host)) continue;
            try
            {
                var names = await host.GetMuseCookieNamesAsync();
                var keys = await host.EvalAuthStateAsync();
                Log.I("MuseAuth", $"acct={account.Id} cookieNames=[{string.Join(' ', names)}] keys={keys}");
            }
            catch (Exception ex) { Log.I("MuseAuth", $"acct={account.Id} unavailable={ex.GetType().Name}"); }
        }
        Toast(Strings.F(nameof(Strings.ToastCookieDumpFmt), Log.FilePath));
    }
#endif

    // ---------- 语言切换 ----------

    private string SetLanguage(string languagePref)
    {
        var normalized = LanguageHelper.Normalize(languagePref);
        if (closing) return store.GetLanguage();
        try { store.SetLanguage(normalized); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastLanguageSaveFailed, ex); return store.GetLanguage(); }

        Strings.SetLanguage(normalized);
        ApplyLanguage();
        UpdateGlobalSettingsBadge();
        RenderAccounts();
        RenderTaskBoard();
        Toast(Strings.ToastLanguageChanged);
        return normalized;
    }

    private void ApplyLanguage()
    {
        Title = Strings.AppName;
        SidebarEdgeTrigger.ToolTip = Strings.CdShowSidebar;
        BtnRailExpand.ToolTip = Strings.CdExpand;
        BtnRailTasks.ToolTip = Strings.CdOpenTaskBoard;
        BtnRailTheme.ToolTip = Strings.CdToggleTheme;
        BtnFullscreen.ToolTip = Strings.CdFullscreen;
        BtnRailAdd.ToolTip = Strings.CdAdd;

        DrawerTitleText.Text = Strings.DrawerTitle;
        BtnHideSidebar.ToolTip = Strings.CdHideSidebar;
        BtnCollapse.ToolTip = Strings.CdCollapse;
        BtnDrawerTheme.ToolTip = Strings.CdToggleTheme;
        BtnTabAccounts.Content = Strings.TabAccounts;

        BtnAddAccount.ToolTip = Strings.AddAccountSub;
        AddCardTitle.Text = Strings.AddAccount;
        BtnGlobalSettings.ToolTip = Strings.CdGlobalSettingsTooltip;
        GlobalSettingsLabel.Text = Strings.GsTitle;
        DrawerFootnoteText.Text = Strings.DrawerFootnoteShort;
        DrawerEmpty.Text = Strings.SearchEmpty;

        BtnClearAllTasks.Content = Strings.TaskBoardClearAll;
        TaskBoardEmpty.Text = Strings.TaskBoardEmpty;
        ApplySharedSpaceLanguage();
        ApplyMergedPoolLanguage();

        BtnReturnMuse.Content = Strings.NavReturnMuse;
        BtnNavBack.Content = Strings.NavBack;
        BtnOpenExternal.Content = Strings.NavOpenExternal;

        EmptyTitleText.Text = Strings.EmptyTitle;
        EmptySubText.Text = Strings.EmptySub;
        BtnEmptyAdd.Content = Strings.EmptyAdd;
        BtnEmptyImport.Content = Strings.EmptyImport;
        SplashSubText.Text = Strings.SplashSub;
        ErrorTitleText.Text = Strings.ErrorTitle;
        ErrorHintText.Text = Strings.ErrorHint;
        BtnRetry.Content = Strings.ErrorRetry;
    }

    // ---------- 主题切换 ----------

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        var next = !isDarkTheme;
        try { store.SetDarkTheme(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastThemeSaveFailed, ex); return; }

        isDarkTheme = next;
        palette = ThemePalette.For(isDarkTheme);
        ApplyThemeVisuals();
        RenderAccounts();
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyThemeAsync(isDarkTheme, syncDom: true);
        Toast(isDarkTheme ? Strings.ToastThemeDark : Strings.ToastThemeLight);
    }

    private void ApplyThemeVisuals()
    {
        Background = palette.WindowBg;
        SidebarBorder.Background = palette.RailBg;
        SidebarBorder.BorderBrush = palette.BorderBrush;
        DrawerContent.Background = palette.DrawerBg;
        MainAreaGrid.Background = palette.SurfaceBg;
        WebContainer.Background = palette.SurfaceBg;
        EmptyState.Background = palette.SurfaceBg;
        Splash.Background = palette.SplashOverlayBg;
        ErrorOverlay.Background = palette.SurfaceBg;

        // 夜间显示太阳(切日间)，日间显示月亮(切夜间)
        IconRailTheme.Text = isDarkTheme ? "\uE706" : "\uE708";
        IconDrawerTheme.Text = isDarkTheme ? "\uE706" : "\uE708";
        IconRailExpand.Foreground = palette.SecondaryText;
        IconRailTasks.Foreground = palette.SecondaryText;
        IconRailQuickUpload.Foreground = palette.SecondaryText;
        IconRailLocalFiles.Foreground = palette.SecondaryText;
        IconRailLocalBrowser.Foreground = palette.SecondaryText;
        IconRailToolbox.Foreground = palette.SecondaryText;
        IconRailTheme.Foreground = palette.SecondaryText;
        IconFullscreen.Foreground = palette.SecondaryText;
        IconRailAdd.Foreground = palette.Accent;

        DrawerTitleText.Foreground = palette.Foreground;
        AccCount.Foreground = palette.MutedText;
        BtnHideSidebar.Background = palette.ButtonBg;
        IconHideSidebar.Foreground = palette.SecondaryText;
        BtnCollapse.Background = palette.ButtonBg;
        IconCollapse.Foreground = palette.SecondaryText;
        BtnDrawerTheme.Background = palette.ButtonBg;
        IconDrawerTheme.Foreground = palette.SecondaryText;

        SearchBorder.Background = palette.InputBg;
        SearchBorder.BorderBrush = palette.BorderBrush;
        IconSearch.Foreground = palette.MutedText;
        SearchInput.Foreground = palette.Foreground;
        SearchInput.CaretBrush = palette.Foreground;

        DrawerBottomDock.BorderBrush = palette.BorderBrush;
        BtnAddAccount.Background = palette.CardBg;
        AddCardIconBg.Background = palette.InputBg;
        AddCardPlus.Foreground = palette.Accent;
        AddCardTitle.Foreground = palette.Foreground;
        AddCardSub.Foreground = palette.MutedText;

        BtnEmptyImport.Background = palette.ButtonBg;
        BtnEmptyImport.Foreground = palette.Foreground;
        BtnGlobalSettings.Background = palette.CardBg;
        BtnGlobalSettings.Foreground = palette.Foreground;
        GlobalSettingsBadge.Foreground = palette.Accent;
        UpdateGlobalSettingsBadge();
        TaskBoardSummary.Foreground = palette.MutedText;
        TaskBoardEmpty.Foreground = palette.MutedText;
        BtnClearAllTasks.Background = palette.ButtonBg;
        BtnClearAllTasks.Foreground = palette.SecondaryText;
        ApplySharedSpaceTheme();
        ApplyMergedPoolTheme();
        ApplyBrowserCompanionTheme();
        RenderDrawerTabsAndPanels();

        IconLock.Foreground = palette.MutedText;
        DrawerFootnoteText.Foreground = palette.MutedText;
        VersionBadgeText.Foreground = palette.MutedText;
        DrawerEmpty.Foreground = palette.MutedText;

        ExternalNavBar.Background = palette.ExternalBarBg;
        ExternalNavBar.BorderBrush = palette.BorderBrush;
        BtnReturnMuse.Background = palette.Accent;
        BtnNavBack.Background = palette.ButtonBg;
        BtnNavBack.Foreground = palette.Foreground;
        BtnOpenExternal.Background = palette.ButtonBg;
        BtnOpenExternal.Foreground = palette.Foreground;
        ExternalHostText.Foreground = palette.MutedText;
        PageProgressBar.Foreground = palette.Accent;

        EmptyLogoBorder.Background = palette.TileBg;
        EmptyLogoText.Foreground = palette.Accent;
        EmptyTitleText.Foreground = palette.Foreground;
        EmptySubText.Foreground = palette.MutedText;

        SplashName.Foreground = palette.Foreground;
        SplashSubText.Foreground = palette.MutedText;
        SplashProgress.Foreground = palette.Accent;
        SplashProgress.Background = palette.BorderBrush;

        ErrorBadge.Background = palette.ErrorBadgeBg;
        ErrorBadgeText.Foreground = palette.ErrorBadgeFg;
        ErrorTitleText.Foreground = palette.Foreground;
        ErrorMsg.Foreground = palette.MutedText;
        ErrorHintText.Foreground = palette.MutedText;

        ToastBorder.Background = palette.ToastBg;
        ToastBorder.BorderBrush = palette.ToastBorder;
    }

    private void UpdateGlobalSettingsBadge()
    {
        if (GlobalSettingsBadge == null) return;
        var parts = new List<string>();
        if (autoApproveLevel > AutoApproveHelper.LevelOff) parts.Add(Strings.F(nameof(Strings.GsBadgeApproveFmt), autoApproveLevel));
        if (taskBoardEnabled) parts.Add(Strings.GsBadgeTask);
        if (sharedSpaceEnabled) parts.Add(Strings.GsBadgeShared);
        if (fingerprintIsolationEnabled) parts.Add(Strings.IsChinese ? "指纹" : "FP");
        if (parts.Count > 0)
        {
            GlobalSettingsBadge.Text = string.Join(" · ", parts);
            GlobalSettingsBadge.Visibility = Visibility.Visible;
        }
        else
        {
            GlobalSettingsBadge.Visibility = Visibility.Collapsed;
        }
    }

    private bool ToggleTaskBoard()
    {
        if (closing) return taskBoardEnabled;
        var next = !taskBoardEnabled;
        try { store.SetTaskBoardEnabled(next); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastTaskBoardSaveFailed, ex); return taskBoardEnabled; }

        taskBoardEnabled = next;
        if (!next)
        {
            showingTaskTab = false;
            taskBoard.ClearAll();
        }
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyTaskBoardAsync(taskBoardEnabled);

        UpdateGlobalSettingsBadge();
        RenderTaskBoard();
        Toast(taskBoardEnabled ? Strings.ToastTaskBoardOn : Strings.ToastTaskBoardOff);
        return taskBoardEnabled;
    }

    private void OnRailTasksClick(object sender, RoutedEventArgs e)
    {
        if (!taskBoardEnabled) return;
        showingSharedTab = false;
        showingTaskTab = true;
        OpenDrawer();
        RenderDrawerTabsAndPanels();
    }

    private void OnTabAccountsClick(object sender, RoutedEventArgs e)
    {
        showingTaskTab = false;
        showingSharedTab = false;
        RenderDrawerTabsAndPanels();
    }

    private void OnTabTasksClick(object sender, RoutedEventArgs e)
    {
        if (!taskBoardEnabled) return;
        showingSharedTab = false;
        showingTaskTab = true;
        RenderDrawerTabsAndPanels();
    }

    private void OnClearAllTasksClick(object sender, RoutedEventArgs e)
    {
        taskBoard.ClearAll();
        RenderTaskBoard();
    }

    private void OnTaskEventReceived(AccountWebHost host, string rawJson)
    {
        if (closing || !taskBoardEnabled) return;
        var parsed = TaskBoardStore.ParseEventJson(rawJson);
        if (parsed == null) return;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (taskBoard.ReportEvent(host.AccountId, parsed.Type, parsed.Url, parsed.Title, parsed.Summary, nowMs))
            RenderTaskBoard();
    }

    private void RenderTaskBoard() => RenderDrawerTabsAndPanels();

    private void RenderTaskBoardBody()
    {
        if (RailTaskGrid == null || DrawerTabBar == null) return;
        if (!taskBoardEnabled)
        {
            RailTaskGrid.Visibility = Visibility.Collapsed;
            if (TaskList.Children.Count > 0) TaskList.Children.Clear();
            taskListDirty = false;
            return;
        }

        var snap = taskBoard.Snapshot();
        RailTaskGrid.Visibility = Visibility.Visible;

        if (snap.TotalCount > 0)
        {
            RailTaskCount.Text = snap.TotalCount > 99 ? "99+" : snap.TotalCount.ToString(CultureInfo.InvariantCulture);
            RailTaskBadge.Background = snap.NeedsReviewCount > 0
                ? ReviewAmberBrush
                : snap.ActiveCount > 0
                    ? palette.Accent
                    : palette.StatusLogged;
            RailTaskBadge.Visibility = Visibility.Visible;
        }
        else
        {
            RailTaskBadge.Visibility = Visibility.Collapsed;
        }

        BtnTabTasks.Content = snap.TotalCount > 0 ? Strings.F(nameof(Strings.TabTasksCountFmt), snap.TotalCount) : Strings.TabTasks;

        TaskBoardSummary.Text = Strings.F(nameof(Strings.TaskBoardSummaryFmt), snap.ActiveCount, snap.CompletedCount);
        BtnClearAllTasks.IsEnabled = snap.TotalCount > 0;
        TaskBoardEmpty.Visibility = snap.TotalCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        var listVisible = DrawerContent.Visibility == Visibility.Visible && showingTaskTab;
        if (!listVisible)
        {
            taskListDirty = true;
            return;
        }
        taskListDirty = false;

        TaskList.Children.Clear();
        if (snap.TotalCount == 0) return;

        var activeGroup = snap.Tasks.Where(t => t.State != TaskBriefState.Completed).ToList();
        var doneGroup = snap.Tasks.Where(t => t.State == TaskBriefState.Completed).ToList();

        if (activeGroup.Count > 0)
        {
            TaskList.Children.Add(MakeTaskSectionHeader(Strings.F(nameof(Strings.TaskSectionInProgressFmt), activeGroup.Count)));
            foreach (var item in activeGroup) TaskList.Children.Add(MakeTaskCard(item));
        }
        if (doneGroup.Count > 0)
        {
            TaskList.Children.Add(MakeTaskSectionHeader(Strings.F(nameof(Strings.TaskSectionCompletedFmt), doneGroup.Count)));
            foreach (var item in doneGroup) TaskList.Children.Add(MakeTaskCard(item));
        }
    }

    private TextBlock MakeTaskSectionHeader(string title) => new()
    {
        Text = title,
        Foreground = palette.MutedText,
        FontSize = 11,
        FontWeight = FontWeights.Bold,
        Margin = new Thickness(4, 6, 4, 4),
    };

    private FrameworkElement MakeTaskCard(TaskBrief brief)
    {
        var account = store.FindById(brief.AccountId);
        var accountName = account?.Name ?? Strings.F(nameof(Strings.TaskAccountFallbackFmt), brief.AccountId);

        var card = new Border
        {
            Background = palette.RowBg,
            BorderBrush = brief.State == TaskBriefState.NeedsReview
                ? ReviewAmberBrush
                : brief.State == TaskBriefState.Running ? palette.Accent : palette.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 8, 9, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
            ToolTip = Strings.TaskCardTooltip,
        };

        var root = new StackPanel();
        var header = new DockPanel { LastChildFill = true };

        var removeBtn = new Button
        {
            Content = "×",
            Width = 22,
            Height = 22,
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = palette.MutedText,
            Background = palette.ButtonBg,
            Template = (ControlTemplate)Resources["PillTemplate"],
            ToolTip = Strings.TaskRemoveTooltip,
            Margin = new Thickness(4, 0, 0, 0),
        };
        DockPanel.SetDock(removeBtn, Dock.Right);
        removeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            taskBoard.Remove(brief.Key);
            RenderTaskBoard();
        };
        header.Children.Add(removeBtn);

        var (pillText, pillBrush) = brief.State switch
        {
            TaskBriefState.NeedsReview => (Strings.TaskStatusReview, ReviewPillBrush),
            TaskBriefState.Running => (brief.Evicted ? Strings.TaskStatusEvicted : Strings.TaskStatusRunning, brief.Evicted ? EvictedPillBrush : RunningPillBrush),
            _ => (Strings.TaskStatusCompleted, DonePillBrush),
        };
        var pill = new Border
        {
            Background = pillBrush,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Child = new TextBlock { Text = pillText, Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.Bold },
        };
        DockPanel.SetDock(pill, Dock.Right);
        header.Children.Add(pill);

        var tile = AvatarStore.MakeAvatarTile(22, account?.Avatar, AvatarStore.ResolveEffectiveAvatarImage(account), palette);
        DockPanel.SetDock(tile, Dock.Left);
        header.Children.Add(tile);

        header.Children.Add(new TextBlock
        {
            Text = accountName,
            Foreground = palette.SecondaryText,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        root.Children.Add(header);
        root.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(brief.Title) ? Strings.TaskDefaultTitleNew : Strings.LocalizeTaskText(brief.Title),
            Foreground = palette.Foreground,
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrEmpty(brief.Summary))
        {
            root.Children.Add(new TextBlock
            {
                Text = Strings.LocalizeTaskText(brief.Summary),
                Foreground = palette.MutedText,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        card.Child = root;
        card.MouseLeftButtonUp += async (_, e) =>
        {
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            await OpenTaskBriefAsync(brief);
        };
        return card;
    }

    private async Task OpenTaskBriefAsync(TaskBrief brief)
    {
        taskBoard.Remove(brief.Key);
        RenderTaskBoard();
        if (store.FindById(brief.AccountId) == null) return;

        await SwitchTo(brief.AccountId, animate: true);
        if (closing || string.IsNullOrEmpty(brief.ChatUrl) || !MuseUrlHelper.IsMusePage(brief.ChatUrl)) return;
        if (sessions.Current is { IsDisposed: false } host && host.AccountId == brief.AccountId)
        {
            var currentNorm = TaskBoardStore.NormalizeChatUrl(host.CurrentUrl);
            var targetNorm = TaskBoardStore.NormalizeChatUrl(brief.ChatUrl);
            if (!string.IsNullOrEmpty(targetNorm) && !string.Equals(currentNorm, targetNorm, StringComparison.Ordinal))
                host.Navigate(brief.ChatUrl);
        }
    }

    private int SetAutoApproveLevel(int nextLevel)
    {
        nextLevel = AutoApproveHelper.ClampLevel(nextLevel);
        if (nextLevel == autoApproveLevel || closing) return autoApproveLevel;
        if (autoApproveLevel == AutoApproveHelper.LevelOff && nextLevel > AutoApproveHelper.LevelOff)
        {
            var confirm = MessageBox.Show(
                Strings.F(nameof(Strings.GsAutoApproveConfirmMsgFmt), nextLevel, Strings.AutoApproveLevelShortName(nextLevel)),
                Strings.GsAutoApproveConfirmTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return autoApproveLevel;
        }
        try { store.SetAutoApproveLevel(nextLevel); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastAutoApproveSaveFailed, ex); return autoApproveLevel; }

        autoApproveLevel = nextLevel;
        UpdateGlobalSettingsBadge();
        foreach (var host in sessions.Snapshot().Values)
            _ = host.ApplyAutoApproveLevelAsync(autoApproveLevel);
        Toast(autoApproveLevel == AutoApproveHelper.LevelOff
            ? Strings.ToastAutoApproveOff
            : Strings.F(nameof(Strings.ToastAutoApproveSetFmt), autoApproveLevel, Strings.AutoApproveLevelShortName(autoApproveLevel)));
        return autoApproveLevel;
    }

    private void OnOpenGlobalSettingsClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        var hasUpdate = latestRelease != null
            && AppUpdateHelper.IsNewerVersion(latestRelease.VersionName, UpdateService.CurrentVersion);
        var prevFingerprintIsolation = fingerprintIsolationEnabled;
        var dialog = new GlobalSettingsWindow(
            isDarkTheme,
            store.GetLanguage(),
            autoApproveLevel,
            taskBoardEnabled,
            sharedSpaceEnabled,
            sharedAutoArchiveEnabled,
            store.GetDownloadDirectory(),
            UpdateService.CurrentVersion,
            hasUpdate,
            toggleTheme: () => { OnToggleThemeClick(this, new RoutedEventArgs()); return isDarkTheme; },
            setLanguage: SetLanguage,
            setAutoApproveLevel: SetAutoApproveLevel,
            toggleTaskBoard: ToggleTaskBoard,
            toggleSharedSpace: ToggleSharedSpace,
            toggleSharedAutoArchive: ToggleSharedAutoArchive,
            pickDownloadDir: PickDownloadDirectory,
            resetDownloadDir: ResetDownloadDirectory,
            openCredentials: () => OnCredentialsClick(this, new RoutedEventArgs()),
            checkUpdate: () => OnCheckUpdateClick(this, new RoutedEventArgs()),
            openSubscriptions: () => OpenSubscriptionsDialog(),
            fingerprintIsolationEnabled: fingerprintIsolationEnabled,
            toggleFingerprintIsolation: ToggleFingerprintIsolation)
        { Owner = this };
        dialog.ShowDialog();
        if (!closing && fingerprintIsolationEnabled != prevFingerprintIsolation)
        {
            Toast(fingerprintIsolationEnabled
                ? (Strings.IsChinese ? "已开启设备指纹隔离，正在重建已加载账号环境" : "Fingerprint isolation enabled, rebuilding active sessions")
                : (Strings.IsChinese ? "已关闭设备指纹隔离，正在重建已加载账号环境" : "Fingerprint isolation disabled, rebuilding active sessions"));
            _ = RebuildActiveSessionsForFingerprintAsync();
        }
    }

    private bool ToggleFingerprintIsolation()
    {
        if (closing) return fingerprintIsolationEnabled;
        var next = !fingerprintIsolationEnabled;
        try { store.SetFingerprintIsolationEnabled(next); }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.IsChinese ? "保存设备指纹隔离设置失败" : "Failed to save fingerprint isolation setting", ex);
            return fingerprintIsolationEnabled;
        }
        fingerprintIsolationEnabled = next;
        UpdateGlobalSettingsBadge();
        return fingerprintIsolationEnabled;
    }

    private async Task RebuildActiveSessionsForFingerprintAsync()
    {
        if (closing || credentialTransferBusy) return;
        var current = store.GetCurrentId();
        var aliveIds = sessions.Snapshot().Keys.ToArray();
        if (aliveIds.Length == 0) return;
        var rebuiltCurrent = false;
        foreach (var id in aliveIds)
        {
            if (closing || credentialTransferBusy) break;
            if (!changingAccounts.Add(id)) continue;
            var isCur = store.GetCurrentId() == id;
            if (isCur)
            {
                rebuiltCurrent = true;
                transition?.Cancel();
                viewState.Clear();
                RefreshVisibleState();
            }
            try { await sessions.InvalidateAsync(id); }
            catch { }
            finally { changingAccounts.Remove(id); }
        }
        if (rebuiltCurrent && !closing && current > 0 && store.GetCurrentId() == current)
            await SwitchTo(current, animate: true);
        if (!closing)
            _ = RestartActiveFilesNodesForFingerprintAsync();
    }

    private void OpenSubscriptionsDialog()
    {
        var cur = store.FindById(store.GetCurrentId());
        var subStore = ProxySubscriptionDialogs.CreateDefaultStore();
        ProxySubscriptionDialogs.ShowManageDialog(
            this, subStore, store, cur?.Proxy, palette,
            onChanged: () =>
            {
                RenderAccounts();
                var staleIds = LocalBrowserCatalog.CloseLaunchedBrowsersWithStaleProxy(id =>
                {
                    var a = store.FindById(id);
                    return a == null ? null : ((a.Proxy ?? "").Trim(), a.ForceProxy);
                });
                foreach (var sid in staleIds)
                    OnBrowserCompanionAccountInvalidated(sid);
                _ = RestartOrStopFilesNodeForProxyOrAccountChangeAsync(affectedAccountId: null);
            });
    }

    private void OnMuseAvatarReceived(AccountWebHost host, string rawJson)
    {
        var payload = MuseAvatarHelper.ParsePayload(rawJson);
        if (payload == null) return;
        var acct = store.FindById(host.AccountId);
        // 用户已手动上传自定义图片头像时绝不覆盖
        if (acct == null || !string.IsNullOrWhiteSpace(acct.AvatarImage)) return;

        var accountId = acct.Id;
        var rawProxy = acct.Proxy;
        _ = Task.Run(async () =>
        {
            // 1. 静态兜底图（WebP / PNG）
            bool staticChanged = false;
            byte[]? staticBytes = MuseAvatarHelper.DecodeDataUrlPng(payload.DataUrl);
            if (staticBytes == null && !string.IsNullOrWhiteSpace(payload.Url))
            {
                staticBytes = await FetchMuseBytesAsync(payload.Url, rawProxy, MuseAvatarHelper.MaxAvatarBytes);
            }
            if (staticBytes != null && staticBytes.Length > 0)
            {
                staticChanged = AvatarStore.SaveMuseAvatarBytes(accountId, staticBytes);
            }

            // 2. 480x480 24fps MP4/WebM 状态视频（支持 blob: 内联数据与 https:// URL）
            string? activeVideoPath = null;
            if (!string.IsNullOrWhiteSpace(payload.VideoDataUrl))
            {
                var vidBytes = MuseAvatarHelper.DecodeDataUrlVideo(payload.VideoDataUrl);
                if (vidBytes != null && vidBytes.Length > 0)
                {
                    activeVideoPath = AvatarStore.SaveMuseVideoByBytes(accountId, payload.VideoMime, vidBytes);
                }
            }
            else if (!string.IsNullOrWhiteSpace(payload.VideoUrl))
            {
                activeVideoPath = AvatarStore.ActivateCachedMuseVideoIfExists(accountId, payload.VideoUrl);
                if (activeVideoPath == null)
                {
                    var vidBytes = await FetchMuseBytesAsync(payload.VideoUrl, rawProxy, MuseAvatarHelper.MaxVideoBytes);
                    if (vidBytes != null && vidBytes.Length > 0)
                    {
                        activeVideoPath = AvatarStore.SaveMuseVideoByUrl(accountId, payload.VideoUrl, vidBytes);
                    }
                }
            }

            if (activeVideoPath == null && !staticChanged) return;
            await Dispatcher.InvokeAsync(() =>
            {
                if (closing) return;
                var latest = store.FindById(accountId);
                if (latest == null || !string.IsNullOrWhiteSpace(latest.AvatarImage)) return;
                if (activeVideoPath != null
                    && AvatarStore.UpdateLiveVideoTile(accountId, activeVideoPath, payload.CurrentTimeMs, payload.TransitionMs))
                {
                    return; // 已原地双槽交叉淡入切换状态视频，无需重建左侧栏
                }
                RenderAccounts();
            });
        });
    }

    private static async Task<byte[]?> FetchMuseBytesAsync(string url, string? rawProxy, int maxBytes)
    {
        try
        {
            if (ProxyUriParser.IsBridgeProtocol(rawProxy))
            {
                await using var sb = await SingBoxProcessBridge.StartAsync(rawProxy!);
                using var h = new System.Net.Http.HttpClientHandler { UseProxy = true, Proxy = new System.Net.WebProxy(sb.Address) };
                using var c = new System.Net.Http.HttpClient(h) { Timeout = TimeSpan.FromSeconds(15) };
                var data = await c.GetByteArrayAsync(url);
                return data.Length <= maxBytes ? data : null;
            }
            if (ProxyConfiguration.TryParse(rawProxy, out var cfg, out _) && cfg != null)
            {
                await using var br = await LoopbackProxyBridge.StartAsync(cfg);
                using var h = new System.Net.Http.HttpClientHandler
                {
                    UseProxy = true,
                    Proxy = new System.Net.WebProxy(br.Address)
                    {
                        Credentials = new System.Net.NetworkCredential(br.Username, br.Password),
                    },
                };
                using var c = new System.Net.Http.HttpClient(h) { Timeout = TimeSpan.FromSeconds(15) };
                var data = await c.GetByteArrayAsync(url);
                return data.Length <= maxBytes ? data : null;
            }
            using var direct = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var directData = await direct.GetByteArrayAsync(url);
            return directData.Length <= maxBytes ? directData : null;
        }
        catch { return null; }
    }

    // ---------- 下载目录 & 在线更新 ----------

    private string PickDownloadDirectory()
    {
        var dialog = new OpenFolderDialog
        {
            Title = Strings.DialogPickDownloadTitle,
        };
        var current = store.GetDownloadDirectory();
        if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
            dialog.InitialDirectory = current;
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            return current;
        try
        {
            store.SetDownloadDirectory(dialog.FolderName);
            foreach (var host in sessions.Snapshot().Values)
                host.ApplyDownloadDirectory(dialog.FolderName);
            Toast(Strings.F(nameof(Strings.ToastDownloadDirSetFmt), dialog.FolderName));
            return dialog.FolderName;
        }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.ToastDownloadDirSaveFailed, ex);
            return current;
        }
    }

    private string ResetDownloadDirectory()
    {
        if (string.IsNullOrEmpty(store.GetDownloadDirectory())) return "";
        try
        {
            store.SetDownloadDirectory("");
            Toast(Strings.ToastDownloadDirReset);
            return "";
        }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.ToastDownloadDirResetFailed, ex);
            return store.GetDownloadDirectory();
        }
    }

    private string? GetActiveAccountProxy()
    {
        var current = store.FindById(store.GetCurrentId());
        if (!string.IsNullOrWhiteSpace(current?.Proxy)) return current.Proxy;
        return store.All().FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.Proxy))?.Proxy;
    }

    private async Task AutoCheckUpdateSoonAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), lifetime.Token);
            if (closing) return;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!AppUpdateHelper.ShouldAutoCheck(store.GetLastUpdateCheckAt(), nowMs)) return;

            var release = await UpdateService.FetchLatestReleaseAsync(GetActiveAccountProxy(), lifetime.Token);
            if (closing) return;
            try { store.SetLastUpdateCheckAt(nowMs); } catch { }
            if (release != null && AppUpdateHelper.IsNewerVersion(release.VersionName, UpdateService.CurrentVersion))
            {
                latestRelease = release;
                RailUpdateDot.Visibility = Visibility.Visible;
                DrawerUpdateDot.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.I("Update", "auto check skipped: " + ex.GetType().Name); }
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (closing || checkingUpdate) return;
        if (latestRelease != null && AppUpdateHelper.IsNewerVersion(latestRelease.VersionName, UpdateService.CurrentVersion))
        {
            ShowUpdateDialog(latestRelease);
            return;
        }
        checkingUpdate = true;
        Toast(Strings.ToastUpdateChecking);
        try
        {
            var release = await UpdateService.FetchLatestReleaseAsync(GetActiveAccountProxy(), lifetime.Token);
            if (closing) return;
            try { store.SetLastUpdateCheckAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); } catch { }
            if (release == null)
            {
                Toast(Strings.ToastUpdateFetchFailed);
                return;
            }
            if (AppUpdateHelper.IsNewerVersion(release.VersionName, UpdateService.CurrentVersion))
            {
                latestRelease = release;
                RailUpdateDot.Visibility = Visibility.Visible;
                DrawerUpdateDot.Visibility = Visibility.Visible;
                ShowUpdateDialog(release);
            }
            else
            {
                RailUpdateDot.Visibility = Visibility.Collapsed;
                DrawerUpdateDot.Visibility = Visibility.Collapsed;
                Toast(Strings.F(nameof(Strings.ToastUpdateLatestFmt), UpdateService.CurrentVersion));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.I("Update", "manual check failed: " + ex.GetType().Name);
            Toast(Strings.ToastUpdateCheckFailed);
        }
        finally { checkingUpdate = false; }
    }

    private void ShowUpdateDialog(AppUpdateHelper.ReleaseInfo release)
    {
        var dialog = new UpdateDialogWindow(
            release, UpdateService.CurrentVersion, GetActiveAccountProxy(), store.GetDownloadDirectory(), palette)
        { Owner = this };
        dialog.ShowDialog();
    }

    // ---------- 后台闲置挂起省内存 ----------

    private async Task SuspendIdleBackgroundSessionsAsync()
    {
        if (closing) return;
        // L3 全后台保活永不挂起；L2 在窗口非最小化时不挂起其他已加载账号
        if (autoApproveLevel >= AutoApproveHelper.LevelFullBackground) return;
        if (autoApproveLevel >= AutoApproveHelper.LevelMultiAccount && WindowState != WindowState.Minimized) return;
        var current = sessions.Current;
        var snapshot = sessions.Snapshot();
        var now = Environment.TickCount64;
        var activities = snapshot.Select(kv => new IdleSuspendPolicy.SessionActivity(
            kv.Key,
            ReferenceEquals(current, kv.Value),
            kv.Value.IsSuspended,
            kv.Value.IsBusyInBackground || (taskBoardEnabled && taskBoard.HasRunningTask(kv.Key)),
            kv.Value.LastActiveAt));

        foreach (var id in IdleSuspendPolicy.SelectAccountsToSuspend(activities, now))
        {
            if (closing) return;
            if (snapshot.TryGetValue(id, out var host) && !sessions.IsCurrent(id, host))
                await host.TrySuspendAsync();
        }
    }

    // ---------- 全屏 ----------

    private void SetFullscreen(bool value)
    {
        if (fullscreen == value || closing) return;
        try { store.SetFullscreen(value); ApplyFullscreen(value); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastFullscreenSaveFailed, ex); }
    }

    private void ApplyFullscreen(bool value)
    {
        fullscreen = value;
        if (value)
        {
            preFullscreenState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = preFullscreenState;
        }
        UpdateSidebarLayout();
    }

    private void UpdateSidebarLayout()
    {
        if (fullscreen)
        {
            SidebarCol.Width = new GridLength(0);
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        else if (sidebarHidden)
        {
            SidebarCol.Width = new GridLength(4);
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Visible;
        }
        else if (drawerManuallyExpanded && !drawerAutoCollapsed)
        {
            SidebarCol.Width = new GridLength(274);
            Rail.Visibility = Visibility.Collapsed;
            DrawerContent.Visibility = Visibility.Visible;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        else
        {
            SidebarCol.Width = new GridLength(56);
            Rail.Visibility = Visibility.Visible;
            DrawerContent.Visibility = Visibility.Collapsed;
            SidebarEdgeTrigger.Visibility = Visibility.Collapsed;
        }
        if (DrawerContent.Visibility == Visibility.Visible && taskBoardEnabled && showingTaskTab && taskListDirty)
        {
            RenderTaskBoard();
        }
        if (DrawerContent.Visibility == Visibility.Visible && sharedSpaceEnabled && showingSharedTab && sharedListDirty)
        {
            RenderSharedSpace();
        }
    }

    // ---------- WebView2 生命周期与外链栏 ----------

    private async Task<AccountWebHost> CreateWebViewAsync(
        long id, BrowserSessionConfiguration configuration, CancellationToken cancellationToken)
    {
        var host = await AccountWebHost.CreateAsync(id, configuration,
            control => WebContainer.Children.Add(control), cancellationToken,
            isDarkTheme: isDarkTheme, downloadDirectory: store.GetDownloadDirectory(),
            autoApproveLevel: autoApproveLevel, taskBoardEnabled: taskBoardEnabled);
        try
        {
            if (PendingCredentials.Exists(configuration.ProfileDirectory!))
            {
                try
                {
                    var imported = PendingCredentials.Read(configuration.ProfileDirectory!);
                    var restored = await host.RestoreMuseCookiesAsync(imported.Cookies);
                    if (!restored) Toast(Strings.ToastImportedCookieExpired);
                }
                catch (Exception)
                {
                    Toast(Strings.ToastImportedCookieFailed);
                }
            }
            // 被取消的 host 会销毁；保留 pending，供下次激活恢复 session Cookie。
            cancellationToken.ThrowIfCancellationRequested();
            host.NavigationStarting += OnNavigationStarting;
            host.NavigationCompleted += OnNavigationCompleted;
            host.RendererFailed += OnRendererFailed;
            host.CurrentUrlChanged += OnCurrentUrlChanged;
            host.TaskEventReceived += OnTaskEventReceived;
            host.PoolEventReceived += OnHostPoolEvent;
            host.MuseAvatarReceived += OnMuseAvatarReceived;
            host.JarvisEventReceived += OnHostJarvisEvent;
            host.LocalBrowserEventReceived += OnHostLocalBrowserEvent;
            host.JarvisNativeRequestObserved += OnHostJarvisNativeRequest;
            host.DownloadCompleted += OnAccountDownloadCompleted;
            host.SharedFeedCompleted += OnAccountSharedFeedCompleted;
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private void RefreshVisibleState()
    {
        var current = sessions.Current;
        foreach (var entry in sessions.Snapshot())
        {
            var show = !credentialTransferBusy && viewState.CanShowWebView && viewState.AccountId == entry.Key
                && ReferenceEquals(current, entry.Value) && sessions.IsCurrent(entry.Key, entry.Value);
            entry.Value.SetVisible(show);
        }
        Splash.Visibility = viewState.SplashVisible ? Visibility.Visible : Visibility.Collapsed;
        ErrorOverlay.Visibility = viewState.Error != null ? Visibility.Visible : Visibility.Collapsed;
        ErrorMsg.Text = viewState.Error ?? "";
        RefreshNavigationChrome();
    }

    private void RefreshNavigationChrome()
    {
        var current = sessions.Current;
        var canShow = viewState.CanShowWebView && current != null && !current.IsDisposed;
        PageProgressBar.Visibility = canShow && current!.IsNavigating && !viewState.SplashVisible
            ? Visibility.Visible : Visibility.Collapsed;

        if (canShow && MuseUrlHelper.IsExternalPage(current!.CurrentUrl))
        {
            ExternalNavBar.Visibility = Visibility.Visible;
            ExternalHostText.Text = MuseUrlHelper.DisplayHost(current.CurrentUrl);
            BtnNavBack.IsEnabled = current.CanGoBack;
        }
        else
        {
            ExternalNavBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCurrentUrlChanged(AccountWebHost host, string url)
    {
        if (closing) return;
        OnHostPoolUrlChanged(host, url);
        if (!sessions.IsCurrent(host.AccountId, host)) return;
        RefreshNavigationChrome();
    }

    private void OnReturnMuseClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is not { IsDisposed: false } host) return;
        try { host.Navigate(startUrl); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastReturnMuseFailed, ex); }
    }

    private void OnNavBackClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is not { CanGoBack: true } host) return;
        try { host.GoBack(); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastNavBackFailed, ex); }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
    {
        if (sessions.Current is { IsDisposed: false } host && !string.IsNullOrEmpty(host.CurrentUrl))
            App.TryOpenUrl(host.CurrentUrl);
    }

    private void OnNavigationStarting(AccountWebHost host)
    {
        if (!sessions.IsCurrent(host.AccountId, host) || closing) return;
        viewState.SetError(host.AccountId, viewState.Version, null);
        RefreshVisibleState();
    }

    private void OnNavigationCompleted(AccountWebHost host, bool success, string? error)
    {
        if (!sessions.IsRegistered(host.AccountId, host) || closing || credentialTransferBusy) return;
        if (success) recoveryAttempts.Remove(host.AccountId);
        if (sessions.IsCurrent(host.AccountId, host))
        {
            var version = viewState.Version;
            viewState.SetError(host.AccountId, version, success ? null : error ?? Strings.ErrorGeneric);
            if (success) _ = HideSplashAfterDelayAsync(host.AccountId, version,
                Math.Max(0, MinSplashMs - (Environment.TickCount64 - splashShownAt)));
            RefreshVisibleState();
        }
        _ = ProbeAliveAsync(host);
        OnHostPoolNavigationCompleted(host, success);
    }

    private async void OnRendererFailed(AccountWebHost host)
    {
        if (closing || !sessions.IsRegistered(host.AccountId, host)) return;
        if (credentialTransferBusy)
        {
            credentialTransferFailures.Add(host);
            return;
        }
        var wasCurrent = sessions.IsCurrent(host.AccountId, host);
        var version = viewState.Version;
        try
        {
            if (!await sessions.InvalidateAsync(host.AccountId, host)) return;
            if (!wasCurrent || !viewState.Matches(host.AccountId, version) || closing) return;
            var attempts = recoveryAttempts.GetValueOrDefault(host.AccountId) + 1;
            recoveryAttempts[host.AccountId] = attempts;
            if (attempts > 2)
            {
                viewState.SetError(host.AccountId, version, Strings.ToastBrowserExitLoop);
                RefreshVisibleState();
                return;
            }
            Toast(Strings.ToastBrowserRebuilding);
            await SwitchTo(host.AccountId, animate: true);
        }
        catch (Exception ex)
        {
            if (viewState.Matches(host.AccountId, version))
            {
                viewState.SetError(host.AccountId, version, Strings.ToastBrowserReleaseFailed);
                RefreshVisibleState();
            }
            ReportOperationFailure(Strings.ToastBrowserRecoverFailed, ex);
        }
    }

    private async Task SwitchTo(long id, bool animate, bool reload = false)
    {
        if (closing || credentialTransferBusy || changingAccounts.Contains(id)) return;
        var account = store.FindById(id);
        if (account == null) return;
        try { store.SetCurrent(id); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastCurrentSaveFailed, ex); return; }

        transition?.Cancel();
        transition?.Dispose();
        transition = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var hasWarmHost = sessions.Snapshot().TryGetValue(id, out var warmHost)
            && !warmHost.IsDisposed && warmHost.HasNavigated && !warmHost.Errored;
        var version = viewState.Begin(id, showSplash: !hasWarmHost || reload);
        splashShownAt = Environment.TickCount64;
        SplashName.Text = account.Name;
        SplashTileHost.Child = AvatarStore.MakeAvatarTile(54, account.Avatar, AvatarStore.ResolveEffectiveAvatarImage(account), palette);
        RenderAccounts();
        RenderSharedSpace();
        RefreshMergedPoolBar();
        RefreshVisibleState();
        OnBrowserCompanionAccountChanged();
        OnActiveAccountChangedForFilesNode(id);
        _ = HideSplashAfterDelayAsync(id, version, SplashTimeoutMs);
        try
        {
            if (fingerprintIsolationEnabled && string.IsNullOrWhiteSpace(account.FpSeed))
            {
                account.FpSeed = FingerprintProfile.GenerateSeed();
                try { store.Update(account); } catch { }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(transition.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var host = await sessions.ActivateAsync(id,
                new BrowserSessionConfiguration(
                    account.Proxy,
                    account.ForceProxy,
                    ProfilePath(id),
                    account.FpSeed,
                    account.FpTimezone,
                    account.FpLanguage,
                    fingerprintIsolationEnabled),
                timeout.Token);
            if (!viewState.Matches(id, version) || closing || credentialTransferBusy) return;
            if (host == null)
            {
                viewState.SetError(id, version, Strings.ToastHostCreateTimeout);
                RefreshVisibleState();
                return;
            }
            // 只有协调器确认激活成功后才消费 pending；删除失败时禁止导航，避免重放旧凭证。
            try { PendingCredentials.Delete(ProfilePath(id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                viewState.SetError(id, version, Strings.ToastPendingCredCleanupFailed);
                RefreshVisibleState();
                return;
            }
            host.ResumeIfSuspended();
            host.TouchActivity();
            _ = host.ApplyAutoApproveLevelAsync(autoApproveLevel);
            _ = host.ApplyTaskBoardAsync(taskBoardEnabled);
            SyncHostPoolBridge(host);
            RefreshMergedPoolBar();
            viewState.BindHost(id, version);
            viewState.SetError(id, version, null);
            RefreshVisibleState();
            OnBrowserCompanionAccountChanged();
            if (!host.HasNavigated) host.Navigate(startUrl);
            else if (host.Errored || reload) host.Reload();
            else _ = HideSplashAfterDelayAsync(id, version,
                animate ? Math.Max(0, MinSplashMs - (Environment.TickCount64 - splashShownAt)) : 0);
            _ = ProbeAliveAsync(host);
        }
        catch (Exception ex)
        {
            if (viewState.Matches(id, version))
            {
                viewState.SetError(id, version, ex is FormatException ? ex.Message
                    : Strings.ToastHostCreateFailed);
                RefreshVisibleState();
            }
            Log.I("MuseWebview", $"creation failed id={id} type={ex.GetType().Name}");
        }
    }

    private async Task HideSplashAfterDelayAsync(long id, long version, long milliseconds)
    {
        var token = transition?.Token ?? lifetime.Token;
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), token);
            if (!viewState.Matches(id, version)) return;
            if (!viewState.HasHost)
                viewState.SetError(id, version, Strings.ToastHostInitWaiting);
            else viewState.HideSplash(id, version);
            RefreshVisibleState();
        }
        catch (OperationCanceledException) { }
    }

    private async Task AddAccountAsync()
    {
        if (closing || credentialTransferBusy) return;
        try
        {
            var previous = store.FindById(store.GetCurrentId());
            var account = store.AddDefault(previous?.Proxy, previous?.ForceProxy == true);
            editId = confirmDelId = -1;
            await SwitchTo(account.Id, animate: true);
            Toast(string.Format(Strings.ToastCreatedFmt, account.Name));
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastAccountCreateFailed, ex); }
    }

    private void CommitRename(long id, TextBox input)
    {
        if (credentialTransferBusy) return;
        var name = input.Text.Trim();
        editId = -1;
        if (string.IsNullOrEmpty(name)) { RenderAccounts(); return; }
        try { store.Rename(id, LimitText(name, 16)); }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastRenameFailed, ex); }
        RenderAccounts();
        localFilesNodeWindow?.SyncActiveAccountHeader();
    }

    private static string LimitText(string value, int count)
    {
        var elements = StringInfo.GetTextElementEnumerator(value);
        var text = new System.Text.StringBuilder();
        for (var index = 0; index < count && elements.MoveNext(); index++) text.Append(elements.GetTextElement());
        return text.ToString();
    }

    private async Task DeleteAccountAsync(long id)
    {
        var existing = store.FindById(id);
        if (closing || credentialTransferBusy || existing == null || !changingAccounts.Add(id)) return;
        try
        {
            if (viewState.AccountId == id)
            {
                transition?.Cancel();
                viewState.Clear();
                RefreshVisibleState();
            }
            BeginAccountDeletingForFilesNode(id);
            try
            {
                await sessions.InvalidateAsync(id);
                LocalBrowserCatalog.CloseLaunchedBrowsersForAccount(id);
                OnBrowserCompanionAccountInvalidated(id);
                await RestartOrStopFilesNodeForProxyOrAccountChangeAsync(id, deleted: true);
                // 落盘成功后才删目录，保存失败不会留下“账号仍在、登录数据已删”的状态。
                store.Remove(id);
                AvatarStore.DeleteImage(existing.AvatarImage);
                AvatarStore.DeleteMuseAvatar(existing.Id);
                jarvisStore?.Clear(id);
                taskBoard.RemoveByAccount(id);
                mergedPools?.RemoveDeletedAccount(id, existing.Name);
                SyncCurrentHostPoolHistory();
                recoveryAttempts.Remove(id);
                editId = confirmDelId = -1;
                RenderAccounts();
                RenderTaskBoard();
                localFilesNodeWindow?.SyncActiveAccountHeader();
                var removed = await DeleteProfileDirectoryAsync(ProfilePath(id));
                Toast(removed ? Strings.ToastDeleted : Strings.ToastDeleteDirBusy);
            }
            finally
            {
                EndAccountDeletingForFilesNode(id);
            }
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastDeleteIncomplete, ex); }
        finally { changingAccounts.Remove(id); }
        if (!closing && store.GetCurrentId() > 0) await SwitchTo(store.GetCurrentId(), animate: true);
        else if (!closing) { viewState.Clear(); RefreshVisibleState(); }
    }

    private static async Task<bool> DeleteProfileDirectoryAsync(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); });
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 4) return false;
                await Task.Delay(300);
            }
        }
        return false;
    }

    private async Task ProbeAliveAsync(AccountWebHost host)
    {
        try
        {
            var names = await host.GetMuseCookieNamesAsync();
            if (!closing && sessions.IsRegistered(host.AccountId, host)) UpdateLogged(host.AccountId, CookieProbe.IsLogged(names));
        }
        catch (Exception ex) { Log.I("MuseAuth", $"probe unavailable id={host.AccountId} type={ex.GetType().Name}"); }
    }

    private void UpdateLogged(long id, bool? logged)
    {
        if (logged == null || closing) return;
        var account = store.FindById(id);
        if (account == null || account.Logged == logged) return;
        store.SetLogged(id, logged.Value);
        if (editId < 0 && confirmDelId < 0 && string.IsNullOrEmpty(editPoolId)) RenderAccounts();
        SyncCurrentHostPoolHistory();
    }

    private async void ProbeNonAliveSoon()
    {
        if (closing || credentialTransferBusy || sessions == null) return;
        if (probingDisk) { probeDiskDirty = true; return; }
        probingDisk = true;
        try
        {
            do
            {
                probeDiskDirty = false;
                var hosts = sessions.Snapshot();
                foreach (var account in store.All())
                {
                    if (closing || credentialTransferBusy) return;
                    if (hosts.TryGetValue(account.Id, out var host)) { await ProbeAliveAsync(host); continue; }
                    var names = await Task.Run(() => CookieProbe.ProbeCookieNamesOnDisk(ProfilePath(account.Id)));
                    if (!sessions.Snapshot().ContainsKey(account.Id))
                        UpdateLogged(account.Id, names == null ? null : CookieProbe.IsLogged(names));
                }
            } while (probeDiskDirty && !closing);
        }
        catch (Exception ex) { Log.I("MuseAuth", "disk probe failed: " + ex.GetType().Name); }
        finally { probingDisk = false; }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (credentialTransferBusy) return;
        if (closing) return;
        closing = true;
        idleSuspendTimer.Stop();
        lifetime.Cancel();
        StopBrowserCompanionOnClose();
        StopLocalFilesNodeOnClose();
        transition?.Cancel();
        viewState.Close();
        toastTimer.Stop();
        ToastPopup.IsOpen = false;
        RefreshVisibleState();
        try { await sessions.CloseAsync(); }
        catch (Exception ex)
        {
            Log.I("MuseWebview", "close failed: " + ex.GetType().Name);
            MessageBox.Show(Strings.ToastShutdownDirBusy, Strings.AppName);
        }
        finally
        {
            HatchNativeChannel.EvictIdleConnectionsAsync(forceAll: true);
            LocalBrowserCatalog.CloseAllLaunchedBrowsers();
            AttachmentStagingHelper.WipeAllStagingFiles(AttachmentStagingHelper.DefaultStagingDirectory);
            closed = true;
            // 空会话可能同步完成清理；等当前 Closing 事件返回后再关闭。
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void ReportOperationFailure(string operation, Exception exception)
    {
        Log.I("App", operation + ": " + exception.GetType().Name);
        if (!closing) Toast(operation + Strings.ToastDiskHintSuffix);
    }

    // ---------- 账号列表 ----------

    private void RenderAccounts()
    {
        if (store == null || closing || draggingAccountId != null) return;
        RailAvatars.Children.Clear();
        AccountList.Children.Clear();
        var query = SearchInput.Text.Trim();
        var accounts = store.All();
        var shown = 0;
        var pooledIds = RenderMergedPoolsInSidebar(query, accounts, ref shown);
        foreach (var account in accounts)
        {
            if (pooledIds.Contains(account.Id)) continue;
            if (!Matches(account, query)) continue;
            shown++;
            RailAvatars.Children.Add(MakeRailAvatar(account));
            AccountList.Children.Add(MakeDrawerRow(account));
        }
        AccCount.Text = string.Format(Strings.AccountsCountFmt, accounts.Count);
        EmptyState.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DrawerEmpty.Visibility = query.Length > 0 && shown == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool Matches(Account account, string query)
        => query.Length == 0 || account.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || account.Tags.Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase));

    private FrameworkElement MakeRailAvatar(Account account)
    {
        var active = account.Id == store.GetCurrentId();
        var container = new Grid { Width = 56, Height = 46, Margin = new Thickness(0, 2, 0, 2), Cursor = Cursors.Hand, ToolTip = account.Name };

        // 左侧当前会话高亮指示条（日夜模式均清晰可见）
        if (active)
        {
            container.Children.Add(new Border
            {
                Width = 3.5,
                Height = 24,
                CornerRadius = new CornerRadius(2),
                Background = palette.Accent,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1.5, 0, 0, 0),
            });
        }

        var avatarHost = new Grid { Width = 42, Height = 42, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        avatarHost.Children.Add(new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(13),
            BorderBrush = active ? palette.Accent : Brushes.Transparent,
            BorderThickness = new Thickness(active ? 2 : 0),
            Padding = new Thickness(active ? 1.5 : 2),
            Background = active ? palette.RowActiveBg : Brushes.Transparent,
            Child = AvatarStore.MakeAvatarTile(36, account.Avatar, AvatarStore.ResolveEffectiveAvatarImage(account), palette,
                accountId: account.Id, allowVideo: string.IsNullOrWhiteSpace(account.AvatarImage)),
        });
        avatarHost.Children.Add(new Border
        {
            Width = 11,
            Height = 11,
            CornerRadius = new CornerRadius(5.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = account.Logged ? palette.StatusLogged : palette.StatusOffline,
            BorderBrush = palette.RailBg,
            BorderThickness = new Thickness(1.8),
        });
        container.Children.Add(avatarHost);
        AttachRailAvatarLongPress(container, account);
        container.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            if (ConsumeRailLongPressIfTriggered()) return;
            await SwitchTo(account.Id, animate: true);
        };
        container.ContextMenu = MakeAccountContextMenu(account);
        return container;
    }

    private FrameworkElement MakeDrawerRow(Account account)
    {
        var active = account.Id == store.GetCurrentId();
        var row = new Border
        {
            Background = active ? palette.RowActiveBg : palette.RowBg,
            BorderBrush = active ? palette.Accent : Brushes.Transparent,
            BorderThickness = new Thickness(active ? 1.5 : 1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 9, 10, 9),
            Margin = new Thickness(0, 0, 0, 5),
            Cursor = Cursors.Hand,
        };
        row.ContextMenu = MakeAccountContextMenu(account);
        var dock = new DockPanel { LastChildFill = true };
        row.Child = dock;
        if (confirmDelId == account.Id)
        {
            dock.Children.Add(MakeTextBtn(Strings.BtnCancel, false, () => { confirmDelId = -1; RenderAccounts(); }));
            dock.Children.Add(MakeTextBtn(Strings.BtnDelete, true, () => _ = DeleteAccountAsync(account.Id)));
            dock.Children.Add(new TextBlock
            {
                Text = string.Format(Strings.ConfirmDeleteFmt, account.Name),
                Foreground = palette.Foreground,
                FontSize = 12.5,
                LineHeight = 20,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            return row;
        }
        if (editId == account.Id)
        {
            dock.Children.Add(MakeIconBtn("\uE711", Strings.BtnCancel, () => { editId = -1; RenderAccounts(); }));
            dock.Children.Add(MakeIconBtn("\uE73E", Strings.CdRename, () =>
            {
                if (renameInput != null) CommitRename(account.Id, renameInput);
            }));
            dock.Children.Add(AvatarStore.MakeAvatarTile(40, account.Avatar, AvatarStore.ResolveEffectiveAvatarImage(account), palette));
            var input = new TextBox
            {
                Text = account.Name,
                Foreground = palette.Foreground,
                CaretBrush = palette.Foreground,
                FontSize = 13.5,
                Background = palette.InputBg,
                BorderBrush = palette.Accent,
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            renameInput = input;
            dock.Children.Add(input);
            input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; CommitRename(account.Id, input); }
                else if (e.Key == Key.Escape) { e.Handled = true; editId = -1; RenderAccounts(); }
            };
            input.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
            return row;
        }
        Button? btnMore = null;
        btnMore = MakeIconBtn("\uE712", Strings.CdMoreActions, () => OpenContextMenuAt(btnMore!, MakeAccountContextMenu(account)));
        dock.Children.Add(btnMore);
        dock.Children.Add(AvatarStore.MakeAvatarTile(40, account.Avatar, AvatarStore.ResolveEffectiveAvatarImage(account), palette));
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        info.Children.Add(new TextBlock
        {
            Text = account.Name,
            Foreground = palette.Foreground,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var status = new TextBlock
        {
            Foreground = palette.MutedText,
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        status.Inlines.Add(new System.Windows.Documents.Run("● ") { Foreground = account.Logged ? palette.StatusLogged : palette.StatusOffline });
        status.Inlines.Add(account.Logged ? Strings.StatusLogged : Strings.StatusNotLogged);
        var envBits = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(account.FpTimezone))
        {
            var slash = account.FpTimezone.LastIndexOf('/');
            var city = slash >= 0 ? account.FpTimezone[(slash + 1)..] : account.FpTimezone;
            envBits.Add(city.Replace('_', ' '));
        }
        if (!string.IsNullOrWhiteSpace(account.FpLanguage))
            envBits.Add(account.FpLanguage);
        if (envBits.Count > 0)
            status.Inlines.Add(" · " + string.Join(" / ", envBits));
        info.Children.Add(status);
        dock.Children.Add(info);
        AttachAccountOrderHandlers(row, account);
        row.MouseLeftButtonUp += async (_, e) =>
        {
            accountDragStart = null;
            if (suppressAccountClick)
            {
                suppressAccountClick = false;
                e.Handled = true;
                return;
            }
            if (IsButtonSource(e.OriginalSource as DependencyObject)) return;
            e.Handled = true;
            await SwitchTo(account.Id, animate: true);
        };
        return row;
    }

    private static void OpenContextMenuAt(FrameworkElement anchor, ContextMenu menu)
    {
        menu.PlacementTarget = anchor;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu MakeAccountContextMenu(Account account)
    {
        var menu = new ContextMenu();
        var toolbox = new MenuItem { Header = "🧰 打开工具箱（浏览器/记事本/提示词/交接）" };
        toolbox.Click += (_, _) => OpenAccountToolbox(account);
        menu.Items.Add(toolbox);

        var localBrowser = new MenuItem { Header = "🌐 本地浏览器伴侣（旁聊 + 共享标签）" };
        localBrowser.Click += async (_, _) =>
        {
            if (store.GetCurrentId() != account.Id)
                await SwitchTo(account.Id, animate: true);
            ToggleBrowserCompanionBar(forceVisible: true);
            OpenLocalBrowserCompanionWindow();
        };
        menu.Items.Add(localBrowser);

        var localFiles = new MenuItem { Header = "📂 本地文件节点 (Muse 6.20 原生协议)" };
        localFiles.Click += (_, _) => OpenLocalFilesNodeWindow();
        menu.Items.Add(localFiles);

        var files = new MenuItem { Header = "📁 系统文件管理 (Jarvis)" };
        files.Click += (_, _) => OpenFileManagerForAccount(account);
        menu.Items.Add(files);

        menu.Items.Add(new Separator());

        var cfg = new MenuItem { Header = Strings.CdConfig };
        cfg.Click += (_, _) => _ = OpenConfigAsync(account.Id);
        menu.Items.Add(cfg);

        var rename = new MenuItem { Header = Strings.CdRename };
        rename.Click += (_, _) =>
        {
            OpenDrawer();
            editId = account.Id;
            confirmDelId = -1;
            RenderAccounts();
        };
        menu.Items.Add(rename);

        menu.Items.Add(new Separator());

        var delete = new MenuItem { Header = Strings.CdDelete };
        delete.Click += (_, _) =>
        {
            OpenDrawer();
            confirmDelId = account.Id;
            editId = -1;
            RenderAccounts();
        };
        menu.Items.Add(delete);
        return menu;
    }

    private static bool IsButtonSource(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is ButtonBase) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private Brush AccentBrush => palette.Accent;
    private Button MakeIconBtn(string glyph, string tooltip, Action onClick)
    {
        var button = new Button
        {
            Style = (Style)Resources["IconButtonSm"],
            Background = palette.ButtonBg,
            ToolTip = tooltip,
            Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12, Foreground = palette.SecondaryText },
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(button, Dock.Right);
        button.Click += (_, e) => { e.Handled = true; onClick(); };
        return button;
    }

    private Button MakeTextBtn(string text, bool danger, Action onClick)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 12,
            Foreground = danger ? Brushes.White : palette.Foreground,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = danger ? Brushes.IndianRed : palette.ButtonBg,
            Template = (ControlTemplate)Resources["PillTemplate"],
        };
        DockPanel.SetDock(button, Dock.Right);
        button.Click += (_, e) => { e.Handled = true; onClick(); };
        return button;
    }

    private async Task OpenConfigAsync(long id)
    {
        if (closing || credentialTransferBusy || changingAccounts.Contains(id)) return;
        var account = store.FindById(id);
        if (account == null) return;
        try
        {
            var window = new AccountConfigWindow(account, updated => store.Update(updated), avatarDirectory, palette, store) { Owner = this };
            window.ShowDialog();
            RenderAccounts();
            localFilesNodeWindow?.SyncActiveAccountHeader();
            if (!window.Saved || !window.ProxyChanged) return;
            await ApplySavedConfigurationAsync(id);
        }
        catch (Exception ex) { ReportOperationFailure(Strings.ToastConfigRebuildFailed, ex); }
    }

    internal async Task ApplySavedConfigurationAsync(long id)
    {
        if (credentialTransferBusy || !changingAccounts.Add(id)) return;
        var wasCurrent = store.GetCurrentId() == id;
        if (wasCurrent) { transition?.Cancel(); viewState.Clear(); RefreshVisibleState(); }
        try
        {
            await sessions.InvalidateAsync(id);
            LocalBrowserCatalog.CloseLaunchedBrowsersForAccount(id);
            OnBrowserCompanionAccountInvalidated(id);
            await RestartOrStopFilesNodeForProxyOrAccountChangeAsync(id, deleted: false);
        }
        finally { changingAccounts.Remove(id); }
        if (wasCurrent && !closing && store.GetCurrentId() == id) await SwitchTo(id, animate: true);
    }

    private void OpenDrawer(bool manual = true)
    {
        if (fullscreen || closing) return;
        sidebarHidden = false;
        drawerAutoCollapsed = false;
        if (manual) drawerManuallyExpanded = true;
        UpdateSidebarLayout();
    }

    private void CloseDrawer(bool manual = true)
    {
        if (fullscreen || sidebarHidden) return;
        if (manual) drawerManuallyExpanded = false;
        drawerAutoCollapsed = !manual;
        UpdateSidebarLayout();
    }

    private void HideSidebar()
    {
        if (fullscreen || closing) return;
        sidebarHidden = true;
        drawerManuallyExpanded = false;
        UpdateSidebarLayout();
    }

    private void OnSidebarEdgeMouseEnter(object sender, MouseEventArgs e) => OpenDrawer();

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || fullscreen || closing || sidebarHidden) return;
        if (ActualWidth < 980 && drawerManuallyExpanded)
            drawerAutoCollapsed = true;
        else if (ActualWidth >= 1120)
            drawerAutoCollapsed = false;
        UpdateSidebarLayout();
    }

    private void Toast(string message)
    {
        if (closing) return;
        ToastText.Text = message;
        ToastPopup.IsOpen = true;
        toastTimer.Stop();
        toastTimer.Start();
    }

    private void OnRailExpandClick(object sender, RoutedEventArgs e) => OpenDrawer();
    private void OnCollapseClick(object sender, RoutedEventArgs e) => CloseDrawer();
    private void OnHideSidebarClick(object sender, RoutedEventArgs e) => HideSidebar();
    private async void OnAddAccountClick(object sender, RoutedEventArgs e) => await AddAccountAsync();
    private void OnFullscreenClick(object sender, RoutedEventArgs e) => SetFullscreen(!fullscreen);
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => RenderAccounts();
    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        var id = store.GetCurrentId();
        recoveryAttempts.Remove(id);
        if (id > 0) await SwitchTo(id, animate: true, reload: true);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.B && e.KeyboardDevice.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && !fullscreen)
        {
            if (sidebarHidden) OpenDrawer();
            else HideSidebar();
            e.Handled = true;
        }
        else if (key == Key.U && e.KeyboardDevice.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            OnRailQuickUploadClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (key == Key.F11) { SetFullscreen(!fullscreen); e.Handled = true; }
        else if (key == Key.Escape)
        {
            if (TryHandleBrowserEscapeTakeover()) { e.Handled = true; }
            else if (editId > 0) { editId = -1; RenderAccounts(); e.Handled = true; }
            else if (fullscreen) { SetFullscreen(false); e.Handled = true; }
            else if (DrawerContent.Visibility == Visibility.Visible) { CloseDrawer(); e.Handled = true; }
        }
        else if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && key == Key.Left
            && sessions.Current is { CanGoBack: true } host)
        {
            try { host.GoBack(); e.Handled = true; }
            catch (Exception ex) { ReportOperationFailure(Strings.ToastNavBackFailed, ex); }
        }
    }
}
