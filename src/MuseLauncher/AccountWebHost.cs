using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using MuseLauncher.Core;

namespace MuseLauncher;

public enum SharedFeedMode
{
    DirectInjected = 0,
    ArmedChooserIntercept = 1,
    Failed = 2,
}

public sealed record SharedFeedResult(SharedFeedMode Mode, string? ErrorMessage = null);

/// <summary>每账号独立的浏览器和本机代理桥接。初始化不导航，由调用方注册事件后开始加载。</summary>
public sealed class AccountWebHost : IAsyncDisposable
{
    public const string StartUrl = "https://muse.ai/";
    public const string AuthCookieName = "hatch_sess";
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(15);
    private static readonly ConcurrentDictionary<string, Task> PendingProfileExits =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly TaskCompletionSource<bool> browserExited =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string profileDirectory;
    private readonly string localBrowserSessionNonce = Guid.NewGuid().ToString("N");
    private bool localBrowserObserverEnabled;
    private CoreWebView2Environment? environment;
    private LoopbackProxyBridge? proxyBridge;
    private SingBoxProcessBridge? singBoxBridge;
    private Task? disposeTask;
    private int? browserProcessId;
    private bool disposing;
    private bool failureReported;
    private bool isDarkTheme = true;
    private int autoApproveLevel;
    private bool taskBoardEnabled;
    private int syncedAutoApproveLevel = -1;
    private bool? syncedTaskBoardEnabled;
    private bool? syncedThemeCookieDark;
    private int activeDownloads;
    private string? activePoolId;
    private string? activePoolName;
    private string[]? pendingSharedFeedFiles;
    private CancellationTokenSource? pendingSharedFeedCts;
    private CoreWebView2DevToolsProtocolEventReceiver? fileChooserReceiver;
    private FingerprintProfile? fingerprintProfile;
    private string? realBrowserUserAgent;
    private bool blockWebRtcLeak;
    private bool hasPlainHttpProxy;

    public long AccountId { get; }
    public WebView2 Control { get; }
    internal CoreWebView2Environment? WebViewEnvironment => environment;
    internal FingerprintProfile? Fingerprint => fingerprintProfile;
    internal string? RealBrowserUserAgent => realBrowserUserAgent;
    internal bool BlockWebRtcLeak => blockWebRtcLeak;
    internal bool HasPlainHttpProxy => hasPlainHttpProxy;
    public bool Loaded { get; private set; }
    public bool Errored { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool HasNavigated { get; private set; }
    public long? LoadStartAt { get; private set; }
    public string CurrentUrl { get; private set; } = "";
    public bool IsNavigating { get; private set; }
    public bool IsSuspended { get; private set; }
    public long LastActiveAt { get; private set; } = Environment.TickCount64;
    public bool IsBusyInBackground => activeDownloads > 0 || (!disposing && Control.CoreWebView2?.IsDocumentPlayingAudio == true);
    public bool IsDisposed => disposing;

    public CoreWebView2 Core
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposing, this);
            return Control.CoreWebView2 ?? throw new InvalidOperationException("浏览器尚未初始化");
        }
    }

    public event Action<AccountWebHost>? NavigationStarting;
    public event Action<AccountWebHost, bool, string?>? NavigationCompleted;
    public event Action<AccountWebHost>? RendererFailed;
    public event Action<AccountWebHost, string>? CurrentUrlChanged;
    public event Action<AccountWebHost, string>? TaskEventReceived;
    public event Action<AccountWebHost, string>? PoolEventReceived;
    public event Action<AccountWebHost, string>? MuseAvatarReceived;
    public event Action<AccountWebHost, string>? JarvisEventReceived;
    public event Action<AccountWebHost, string>? LocalBrowserEventReceived;
    public event Action<AccountWebHost, string, IReadOnlyDictionary<string, string>>? JarvisNativeRequestObserved;
    public event Action<AccountWebHost, string>? DownloadCompleted;
    public event Action<AccountWebHost, bool, string?>? SharedFeedCompleted;

    internal AccountWebHost(long accountId, string profileDirectory, WebView2 control)
    {
        AccountId = accountId;
        this.profileDirectory = profileDirectory;
        Control = control;
    }

    public static string ProfilesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "Profiles");

    public static string ProfileDir(long id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        return Path.Combine(ProfilesRoot, "acct_" + id);
    }

    public static async Task<AccountWebHost> CreateAsync(
        long accountId,
        BrowserSessionConfiguration configuration,
        Action<WebView2> attachControl,
        CancellationToken cancellationToken = default,
        bool isDarkTheme = true,
        string? downloadDirectory = null,
        int autoApproveLevel = 0,
        bool taskBoardEnabled = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var isSingBox = ProxyUriParser.IsBridgeProtocol(configuration.Proxy);
        ProxyConfiguration? proxy = null;
        if (isSingBox)
        {
            _ = ProxyUriParser.ToSingBoxOutbound(configuration.Proxy);
        }
        else
        {
            proxy = ProxyConfiguration.Parse(configuration.Proxy);
            if (configuration.ForceProxy && proxy == null)
                throw new FormatException("启用代理绕过控制时必须填写有效代理，不能回退为系统网络");
        }

        var profile = Path.GetFullPath(configuration.ProfileDirectory ?? ProfileDir(accountId));
        if (PendingProfileExits.TryGetValue(profile, out var pendingExit))
        {
            try { await pendingExit.WaitAsync(ExitTimeout, cancellationToken); }
            catch (TimeoutException)
            {
                throw new IOException("旧浏览器仍在使用该账号目录。请稍后重试，或关闭其他使用此目录的启动器。");
            }
            PendingProfileExits.TryRemove(profile, out _);
        }

        var control = new WebView2
        {
            DefaultBackgroundColor = ThemePalette.For(isDarkTheme).WebViewBgColor,
            Visibility = Visibility.Hidden,
        };
        var host = new AccountWebHost(accountId, profile, control)
        {
            isDarkTheme = isDarkTheme,
            autoApproveLevel = AutoApproveHelper.ClampLevel(autoApproveLevel),
            taskBoardEnabled = taskBoardEnabled,
        };
        try
        {
            if (isSingBox)
                host.singBoxBridge = await SingBoxProcessBridge.StartAsync(configuration.Proxy, cancellationToken);
            else if (proxy != null)
                host.proxyBridge = await LoopbackProxyBridge.StartAsync(proxy, cancellationToken);

            var arguments = new List<string>();
            var hasProxy = host.singBoxBridge != null || host.proxyBridge != null;
            var isPlainHttpProxy = host.proxyBridge != null && proxy != null
                && proxy.Protocol is ProxyProtocol.Http or ProxyProtocol.Https;
            var shouldBlockWebRtc = hasProxy || configuration.FingerprintIsolationEnabled;
            if (host.singBoxBridge != null)
                arguments.Add("--proxy-server=" + host.singBoxBridge.Address.GetLeftPart(UriPartial.Authority));
            else if (host.proxyBridge != null)
                arguments.Add("--proxy-server=" + host.proxyBridge.Address.GetLeftPart(UriPartial.Authority));
            if (configuration.ForceProxy)
                arguments.Add("--proxy-bypass-list=<-loopback>");
            if (shouldBlockWebRtc)
                arguments.Add("--force-webrtc-ip-handling-policy=disable_non_proxied_udp");

            var normLang = FingerprintProfile.NormalizeLanguage(configuration.FpLanguage);
            var envLanguage = !string.IsNullOrEmpty(normLang)
                ? normLang
                : LanguageHelper.ToBrowserLocaleTag(Strings.CurrentPreference);

            var options = new CoreWebView2EnvironmentOptions(string.Join(" ", arguments))
            {
                ExclusiveUserDataFolderAccess = true,
                Language = envLanguage,
            };
            host.environment = await CoreWebView2Environment.CreateAsync(null, profile, options);
            host.environment.BrowserProcessExited += host.OnBrowserProcessExited;
            cancellationToken.ThrowIfCancellationRequested();

            attachControl(control);
            // WebView2 的初始化不能真正取消；始终等待结束后清理，避免同一目录的初始化重叠。
            await control.EnsureCoreWebView2Async(host.environment);
            host.browserProcessId = (int)control.CoreWebView2.BrowserProcessId;
            cancellationToken.ThrowIfCancellationRequested();

            var realUa = "";
            try { realUa = control.CoreWebView2.Settings.UserAgent ?? ""; } catch { }
            var fp = FingerprintProfile.Resolve(
                accountId,
                configuration.FpSeed,
                realUa,
                configuration.FpTimezone,
                configuration.FpLanguage,
                configuration.FingerprintIsolationEnabled);
            host.fingerprintProfile = fp;
            host.realBrowserUserAgent = realUa;
            host.blockWebRtcLeak = shouldBlockWebRtc;
            host.hasPlainHttpProxy = isPlainHttpProxy;

            try
            {
                await ApplyFingerprintIsolationAsync(
                    control.CoreWebView2, fp, realUa, shouldBlockWebRtc, isPlainHttpProxy);
                await control.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    MergedPoolBridgeHelper.BuildEarlyNetworkSpyScript());
                await control.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    MuseAvatarHelper.BuildEarlyBlobHookScript());
                await control.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    JarvisSessionStore.BuildAutoCaptureScript());
                await control.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    LocalBrowserAgentProtocol.BuildMuseReplyObserverScript(host.localBrowserSessionNonce));
            }
            catch { }
            host.AttachEvents();
            host.ApplyDownloadDirectory(downloadDirectory);
            await host.ApplyThemeAsync(isDarkTheme, syncDom: false);
            Log.I("MuseWebview", $"created id={accountId} proxy={(isSingBox ? ProxyUriParser.SanitizeForLog(configuration.Proxy) : (proxy == null ? "system" : proxy.DisplayAddress))} tz={(string.IsNullOrEmpty(fp.Timezone) ? "sys" : fp.Timezone)} lang={(string.IsNullOrEmpty(fp.Language) ? "sys" : fp.Language)} fp={(fp.SpoofDevice ? fp.Seed : "off")}");
            return host;
        }
        catch
        {
            if (host.browserProcessId == null && control.CoreWebView2 != null)
            {
                try { host.browserProcessId = (int)control.CoreWebView2.BrowserProcessId; } catch { }
            }
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 在目标 CoreWebView2（主账号页或工具箱隔离内置浏览器）首次导航前施加完整隔离：
    /// 1. CDP 原生时区覆盖（Emulation.setTimezoneOverride，V8/ICU 原生生效、全 Worker/iframe 一致）；
    /// 2. CDP 原生区域设置覆盖（Emulation.setLocaleOverride）；
    /// 3. CDP User-Agent + Sec-CH-UA* 高熵元数据 + Accept-Language 覆盖（Emulation.setUserAgentOverride）；
    /// 4. 早期 DocumentCreated JS 注入（Canvas/Audio/Battery/硬件核数内存/NavigatorUAData/SpeechSynthesis/WebRTC/Worker/iframe + JS 时区兜底）。
    /// </summary>
    internal static async Task ApplyFingerprintIsolationAsync(
        CoreWebView2 core,
        FingerprintProfile? fp,
        string? realBrowserUa,
        bool blockWebRtcLeak,
        bool hasPlainHttpProxy)
    {
        if (fp == null) return;

        if (fp.SpoofDevice)
        {
            try { core.Settings.UserAgent = fp.UserAgent; } catch { }
        }

        var cdpTzApplied = false;
        if (!string.IsNullOrEmpty(fp.Timezone))
        {
            try
            {
                var tzJson = JsonSerializer.Serialize(new { timezoneId = fp.Timezone });
                var res = await core.CallDevToolsProtocolMethodAsync("Emulation.setTimezoneOverride", tzJson);
                if (string.IsNullOrEmpty(res) || !res.Contains("\"error\"", StringComparison.OrdinalIgnoreCase))
                    cdpTzApplied = true;
            }
            catch (Exception ex)
            {
                Log.I("MuseFp", $"CDP setTimezoneOverride fallback to JS: {ex.GetType().Name}");
            }
        }

        if (!string.IsNullOrEmpty(fp.Language))
        {
            try
            {
                var locJson = JsonSerializer.Serialize(new { locale = fp.Language });
                await core.CallDevToolsProtocolMethodAsync("Emulation.setLocaleOverride", locJson);
            }
            catch (Exception ex)
            {
                Log.I("MuseFp", $"CDP setLocaleOverride skipped: {ex.GetType().Name}");
            }
        }

        var uaOverrideJson = fp.BuildCdpUserAgentOverrideParamsJson(realBrowserUa);
        if (!string.IsNullOrEmpty(uaOverrideJson))
        {
            try
            {
                await core.CallDevToolsProtocolMethodAsync("Emulation.setUserAgentOverride", uaOverrideJson);
            }
            catch (Exception ex)
            {
                Log.I("MuseFp", $"CDP setUserAgentOverride skipped: {ex.GetType().Name}");
            }
        }

        var fpScript = FingerprintProfile.BuildDocumentStartScript(
            fp,
            blockWebRtcLeak: blockWebRtcLeak,
            hasPlainHttpProxy: hasPlainHttpProxy,
            nativeCdpTzApplied: cdpTzApplied);
        if (!string.IsNullOrEmpty(fpScript))
        {
            try
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(fpScript);
            }
            catch (Exception ex)
            {
                Log.I("MuseFp", $"AddScriptToExecuteOnDocumentCreated failed: {ex.GetType().Name}");
            }
        }
    }

    internal void AttachProxyAuthHandler(CoreWebView2 targetCore)
    {
        targetCore.BasicAuthenticationRequested += (_, e) =>
        {
            if (disposing || proxyBridge == null) return;
            // 只给本机桥接完整 origin 的固定 realm 提供随机本地凭证，绝不向 WebView2 提交上游密码。
            if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var challenge)
                || challenge.Scheme != proxyBridge.Address.Scheme
                || !string.Equals(challenge.Host, proxyBridge.Address.Host, StringComparison.OrdinalIgnoreCase)
                || challenge.Port != proxyBridge.Address.Port
                || !string.Equals(e.Challenge.Trim(),
                    "Basic realm=\"" + LoopbackProxyBridge.AuthenticationRealm + "\"", StringComparison.OrdinalIgnoreCase))
                return;

            e.Response.UserName = proxyBridge.Username;
            e.Response.Password = proxyBridge.Password;
        };
    }

    internal async Task<bool> SetLocalBrowserObserverEnabledAsync(bool enabled, int cooldownMs = 0, bool resetBaseline = false)
    {
        localBrowserObserverEnabled = enabled;
        if (disposing || Control.CoreWebView2 == null) return false;
        var current = Control.CoreWebView2.Source ?? CurrentUrl;
        if (!MuseUrlHelper.IsMusePage(current)) return false;
        try
        {
            var flag = enabled ? "true" : "false";
            var resetFlag = resetBaseline ? "true" : "false";
            var cd = Math.Max(0, cooldownMs);
            var res = await Control.CoreWebView2.ExecuteScriptAsync(
                $"try{{window.__museLocalBrowserObserver?window.__museLocalBrowserObserver.setEnabled({flag},{cd},{resetFlag}):'missing'}}catch(e){{'err'}}");
            return res.Contains(enabled ? "on" : "off", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal async Task<string> SendMuseChatMessageAsync(string text, bool autoSubmit)
    {
        if (disposing || Control.CoreWebView2 == null) return "disposed";
        var current = Control.CoreWebView2.Source ?? CurrentUrl;
        if (!MuseUrlHelper.IsMusePage(current)) return "wrong_host";
        try
        {
            if (autoSubmit)
            {
                // 若当前处于空白新对话页，允许发送后单次 SPA pushState 到 /c/<id> 不触发 2.5s 静默冷却
                try
                {
                    await Control.CoreWebView2.ExecuteScriptAsync(
                        "try{if(window.__museLocalBrowserObserver&&window.__museLocalBrowserObserver.markOutgoingSend)window.__museLocalBrowserObserver.markOutgoingSend();}catch(e){}");
                }
                catch { }
            }
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(
                LocalBrowserAgentProtocol.BuildSendChatMessageScript(text, autoSubmit));
            return raw?.Trim('"') ?? "";
        }
        catch (Exception ex) { return "err:" + ex.Message; }
    }

    private void AttachEvents()
    {
        var core = Core;
        AttachProxyAuthHandler(core);
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            if (disposing || !IsWebUri(e.Uri)) return;
            // Muse 与第三方登录页在应用内打开；普通外部链接用系统默认浏览器打开，避免离开对话回不来
            if (MuseUrlHelper.IsInAppAuthHost(e.Uri)) core.Navigate(e.Uri);
            else App.TryOpenUrl(e.Uri);
        };
        core.NavigationStarting += (_, e) =>
        {
            if (disposing) { e.Cancel = true; return; }
            if (!MuseUrlHelper.IsAllowedNavigationUri(e.Uri)) { e.Cancel = true; return; }
            HasNavigated = true;
            IsNavigating = true;
            Errored = false;
            ErrorMessage = null;
            LoadStartAt = Environment.TickCount64;
            NavigationStarting?.Invoke(this);
        };
        core.SourceChanged += (_, _) =>
        {
            if (disposing) return;
            var url = core.Source ?? "";
            if (!string.Equals(CurrentUrl, url, StringComparison.Ordinal))
            {
                CurrentUrl = url;
                CurrentUrlChanged?.Invoke(this, url);
            }
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (disposing || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
            IsNavigating = false;
            var url = core.Source ?? "";
            if (!string.Equals(CurrentUrl, url, StringComparison.Ordinal))
            {
                CurrentUrl = url;
                CurrentUrlChanged?.Invoke(this, url);
            }
            var success = e.IsSuccess && e.HttpStatusCode < 400;
            Errored = !success;
            Loaded |= success;
            ErrorMessage = success ? null : e.IsSuccess
                ? "HTTP " + e.HttpStatusCode + Strings.WebErrAuthHint
                : DescribeError(e.WebErrorStatus);
            if (LoadStartAt is long started)
            {
                Log.I("MusePerf", $"load end id={AccountId} cost={Environment.TickCount64 - started}ms errored={!success}");
                LoadStartAt = null;
            }
            if (success && MuseUrlHelper.IsMusePage(url))
            {
                syncedAutoApproveLevel = -1;
                syncedTaskBoardEnabled = null;
                _ = syncedThemeCookieDark == isDarkTheme
                    ? SyncThemeDomOnlyAsync(isDarkTheme)
                    : ApplyThemeAsync(isDarkTheme, syncDom: true);
                if (autoApproveLevel > AutoApproveHelper.LevelOff) _ = ApplyAutoApproveLevelAsync(autoApproveLevel);
                if (taskBoardEnabled) _ = ApplyTaskBoardAsync(true);
                if (!string.IsNullOrEmpty(activePoolId)) _ = ApplyPoolBridgeAsync(activePoolId, activePoolName);
                if (localBrowserObserverEnabled) _ = SetLocalBrowserObserverEnabledAsync(true, cooldownMs: 2500, resetBaseline: true);
                _ = core.ExecuteScriptAsync("try{if(window.__museJarvisRescan)window.__museJarvisRescan();}catch(e){}");
                _ = ScheduleMuseAvatarExtractAsync();
            }
            NavigationCompleted?.Invoke(this, success, ErrorMessage);
        };
        core.WebMessageReceived += (_, e) =>
        {
            if (disposing) return;
            if (!MuseUrlHelper.IsMusePage(e.Source)) return;
            string raw;
            try { raw = e.TryGetWebMessageAsString(); }
            catch { raw = e.WebMessageAsJson; }
            if (string.IsNullOrWhiteSpace(raw)) return;

            // 严格按顶层 JSON 键路由（避免消息内容含 "__musePool"/"__museAvatar" 子串时劫持路由），并强验 LocalBrowser 单次会话 nonce
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("__museLocalBrowser", out var lbEl) && lbEl.ValueKind == JsonValueKind.True)
                    {
                        var msgNonce = root.TryGetProperty("nonce", out var nEl) && nEl.ValueKind == JsonValueKind.String
                            ? (nEl.GetString() ?? "") : "";
                        if (!string.Equals(msgNonce, localBrowserSessionNonce, StringComparison.Ordinal))
                            return;
                        LocalBrowserEventReceived?.Invoke(this, raw);
                        return;
                    }
                    if (root.TryGetProperty("__museJarvis", out var jvEl) && jvEl.ValueKind == JsonValueKind.True)
                    {
                        JarvisEventReceived?.Invoke(this, raw);
                        return;
                    }
                    if (root.TryGetProperty("__musePool", out var plEl) && plEl.ValueKind == JsonValueKind.True)
                    {
                        PoolEventReceived?.Invoke(this, raw);
                        return;
                    }
                    if (root.TryGetProperty("__museAvatar", out var avEl) && avEl.ValueKind == JsonValueKind.True)
                    {
                        MuseAvatarReceived?.Invoke(this, raw);
                        return;
                    }
                }
            }
            catch
            {
                // 非 JSON 负载仅允许兼容任务看板文本消息
            }

            if (taskBoardEnabled)
                TaskEventReceived?.Invoke(this, raw);
        };
        try
        {
            // 仅对受信任的 Jarvis/Hatch 域注册被动请求监听，第三方域名零拦截零开销
            core.AddWebResourceRequestedFilter("https://*.metaaivm.com/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://*.ecto1usercontent.com/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://*.metaaiusercontent.com/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://muse.ai/hatch/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://*.muse.ai/hatch/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (disposing || e.Request == null || string.IsNullOrEmpty(e.Request.Uri)) return;
                var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var h in e.Request.Headers) hdrs[h.Key] = h.Value;
                }
                catch { }
                JarvisNativeRequestObserved?.Invoke(this, e.Request.Uri, hdrs);
            };
        }
        catch { }
        core.PermissionRequested += (_, e) =>
        {
            if (disposing) return;
            if (e.PermissionKind is CoreWebView2PermissionKind.Microphone
                or CoreWebView2PermissionKind.Camera
                or CoreWebView2PermissionKind.ClipboardRead
                && MuseUrlHelper.IsTrustedWebPermissionOrigin(e.Uri))
            {
                e.State = CoreWebView2PermissionState.Allow;
            }
        };
        core.DownloadStarting += (_, e) =>
        {
            if (disposing || e.DownloadOperation == null) return;
            Interlocked.Increment(ref activeDownloads);
            var op = e.DownloadOperation;
            void OnStateChanged(object? s, object args)
            {
                if (op.State != CoreWebView2DownloadState.InProgress)
                {
                    op.StateChanged -= OnStateChanged;
                    Interlocked.Decrement(ref activeDownloads);
                    if (!disposing && op.State == CoreWebView2DownloadState.Completed)
                    {
                        var resultPath = op.ResultFilePath;
                        if (!string.IsNullOrWhiteSpace(resultPath))
                        {
                            Control.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!disposing) DownloadCompleted?.Invoke(this, resultPath);
                            }));
                        }
                    }
                }
            }
            op.StateChanged += OnStateChanged;
        };
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                or CoreWebView2ProcessFailedKind.FrameRenderProcessExited)
            {
                Log.I("MuseWebview", $"process failed id={AccountId} kind={e.ProcessFailedKind}");
                ReportFailure();
            }
        };
        core.Settings.AreDefaultContextMenusEnabled = true;
    }

    private void ReportFailure()
    {
        if (disposing || failureReported) return;
        failureReported = true;
        // 不在 WebView2 的同步回调中销毁控件或创建新窗口。
        Control.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!disposing) RendererFailed?.Invoke(this);
        }));
    }

    private void OnBrowserProcessExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs e)
    {
        if (browserProcessId is int expected && e.BrowserProcessId != expected) return;
        browserExited.TrySetResult(true);
        if (environment != null) environment.BrowserProcessExited -= OnBrowserProcessExited;
        if (!disposing) ReportFailure();
    }

    private static bool IsWebUri(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private static string DescribeError(CoreWebView2WebErrorStatus status) => status switch
    {
        CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect => Strings.WebErrCertMismatch,
        CoreWebView2WebErrorStatus.CertificateExpired => Strings.WebErrCertExpired,
        CoreWebView2WebErrorStatus.CertificateIsInvalid => Strings.WebErrCertInvalid,
        CoreWebView2WebErrorStatus.ServerUnreachable => Strings.WebErrHostUnreachable,
        CoreWebView2WebErrorStatus.Timeout => Strings.WebErrTimeout,
        CoreWebView2WebErrorStatus.ConnectionAborted => Strings.WebErrAborted,
        CoreWebView2WebErrorStatus.ConnectionReset => Strings.WebErrReset,
        CoreWebView2WebErrorStatus.CannotConnect => Strings.WebErrCannotConnect,
        CoreWebView2WebErrorStatus.HostNameNotResolved => Strings.WebErrDnsFailed,
        CoreWebView2WebErrorStatus.ValidProxyAuthenticationRequired => Strings.WebErrProxyAuth,
        CoreWebView2WebErrorStatus.ValidAuthenticationCredentialsRequired => Strings.WebErrSiteAuth,
        _ => status.ToString(),
    };

    public void SetVisible(bool visible)
    {
        if (disposing) return;
        if (visible)
        {
            ResumeIfSuspended();
            LastActiveAt = Environment.TickCount64;
        }
        else
        {
            LastActiveAt = Environment.TickCount64;
        }
        Control.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    public void TouchActivity() => LastActiveAt = Environment.TickCount64;

    public void ApplyDownloadDirectory(string? directory)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                Control.CoreWebView2.Profile.DefaultDownloadFolderPath = directory;
        }
        catch (Exception ex)
        {
            Log.I("MuseWebview", $"set download dir failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task ApplyThemeAsync(bool dark, bool syncDom = true)
    {
        isDarkTheme = dark;
        if (disposing || Control.CoreWebView2 == null) return;
        try
        {
            Control.DefaultBackgroundColor = ThemePalette.For(dark).WebViewBgColor;
            var core = Control.CoreWebView2;
            core.Profile.PreferredColorScheme = dark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;

            var existing = await core.CookieManager.GetCookiesAsync("https://muse.ai/");
            string? currentVal = null;
            foreach (var c in existing)
            {
                if (string.Equals(c.Name, ThemeHelper.ThemeCookieName, StringComparison.Ordinal))
                {
                    currentVal = c.Value;
                    if (!string.Equals(c.Domain, ThemeHelper.ThemeCookieDomain, StringComparison.OrdinalIgnoreCase))
                        core.CookieManager.DeleteCookie(c);
                }
            }
            var newVal = ThemeHelper.BuildUpdatedThemeCookieValue(currentVal, dark);
            var cookie = core.CookieManager.CreateCookie(ThemeHelper.ThemeCookieName, newVal, ThemeHelper.ThemeCookieDomain, "/");
            cookie.IsSecure = true;
            cookie.SameSite = CoreWebView2CookieSameSiteKind.Lax;
            cookie.Expires = DateTime.UtcNow.AddYears(1);
            core.CookieManager.AddOrUpdateCookie(cookie);
            syncedThemeCookieDark = dark;

            if (syncDom && !IsSuspended && MuseUrlHelper.IsMusePage(core.Source))
                await core.ExecuteScriptAsync(ThemeHelper.BuildDomThemeSyncScript(dark));
        }
        catch (Exception ex)
        {
            Log.I("MuseTheme", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    private async Task SyncThemeDomOnlyAsync(bool dark)
    {
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return;
        var core = Control.CoreWebView2;
        if (!MuseUrlHelper.IsMusePage(core.Source)) return;
        try
        {
            await core.ExecuteScriptAsync(ThemeHelper.BuildDomThemeSyncScript(dark));
        }
        catch (Exception ex)
        {
            Log.I("MuseTheme", $"dom sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task ApplyAutoApproveLevelAsync(int level)
    {
        autoApproveLevel = AutoApproveHelper.ClampLevel(level);
        if (disposing || Control.CoreWebView2 == null) return;
        if (autoApproveLevel >= AutoApproveHelper.LevelMultiAccount && IsSuspended)
            ResumeIfSuspended();
        if (IsSuspended) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        if (syncedAutoApproveLevel == autoApproveLevel) return;
        if (syncedAutoApproveLevel == -1 && autoApproveLevel == AutoApproveHelper.LevelOff)
        {
            syncedAutoApproveLevel = AutoApproveHelper.LevelOff;
            return;
        }
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(AutoApproveHelper.BuildSyncScript(autoApproveLevel));
            syncedAutoApproveLevel = autoApproveLevel;
        }
        catch (Exception ex)
        {
            Log.I("MuseAutoApprove", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task ApplyTaskBoardAsync(bool enabled)
    {
        taskBoardEnabled = enabled;
        if (disposing || IsSuspended || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        if (syncedTaskBoardEnabled == enabled) return;
        if (syncedTaskBoardEnabled == null && !enabled)
        {
            syncedTaskBoardEnabled = false;
            return;
        }
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(TaskProbeHelper.BuildSyncScript(enabled));
            syncedTaskBoardEnabled = enabled;
        }
        catch (Exception ex)
        {
            Log.I("MuseTaskBoard", $"sync failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task<bool> TrySuspendAsync()
    {
        if (disposing || IsSuspended || IsBusyInBackground || Control.CoreWebView2 == null) return false;
        try
        {
            Control.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            var ok = await Control.CoreWebView2.TrySuspendAsync();
            if (ok)
            {
                IsSuspended = true;
                Log.I("MusePerf", $"suspended background id={AccountId}");
            }
            return ok;
        }
        catch (Exception ex)
        {
            Log.I("MusePerf", $"suspend failed id={AccountId} type={ex.GetType().Name}");
            return false;
        }
    }

    public void ResumeIfSuspended()
    {
        if (disposing || !IsSuspended || Control.CoreWebView2 == null) return;
        try
        {
            Control.CoreWebView2.Resume();
            Control.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            IsSuspended = false;
            Log.I("MusePerf", $"resumed id={AccountId}");
        }
        catch (Exception ex)
        {
            Log.I("MusePerf", $"resume failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public void Reload()
    {
        ResumeIfSuspended();
        Core.Reload();
    }

    public void Navigate(string url)
    {
        ResumeIfSuspended();
        Core.Navigate(url);
    }

    public bool CanGoBack => !disposing && Control.CoreWebView2?.CanGoBack == true;
    public void GoBack()
    {
        ResumeIfSuspended();
        Core.GoBack();
    }

    /// <summary>
    /// 将本地共享区文件直接投喂给当前账号的 Muse 页面：
    /// 1) 优先通过 WebView2 CDP 查找已挂载的 input[type=file] 并用 DOM.setFileInputFiles 无弹窗直塞；
    /// 2) 若页面尚未挂载文件输入框（如 React 懒挂载），则启用一次性 Page.setInterceptFileChooserDialog 拦截，
    ///    在用户点一下页面「+」附件按钮的瞬间自动填入并立即关闭拦截（45 秒超时自动复位），绝不劫持日常上传。
    /// </summary>
    public async Task<SharedFeedResult> FeedFilesAsync(IReadOnlyList<string> filePaths)
    {
        if (disposing || Control.CoreWebView2 == null)
            return new SharedFeedResult(SharedFeedMode.Failed, "浏览器尚未就绪");
        if (filePaths == null || filePaths.Count == 0)
            return new SharedFeedResult(SharedFeedMode.Failed, "没有可投喂的文件");

        var sourcePaths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (sourcePaths.Length == 0)
            return new SharedFeedResult(SharedFeedMode.Failed, "共享区源文件不存在");

        // 64 KiB 流式暂存至本地 cache/uploads（校验非空、<= 250 MiB、清洗安全文件名并免疫源文件被占用）
        var stagedList = new List<string>(sourcePaths.Length);
        try
        {
            foreach (var src in sourcePaths)
            {
                var staged = await AttachmentStagingHelper.StageFileAsync(
                    src, AttachmentStagingHelper.DefaultStagingDirectory,
                    AttachmentStagingHelper.DefaultMaxFileBytes);
                stagedList.Add(staged);
            }
        }
        catch (AttachmentStagingHelper.AttachmentTooLargeException)
        {
            CleanupStagedFiles(stagedList);
            return new SharedFeedResult(SharedFeedMode.Failed, "所选文件超过 250MB 上限，无法上传");
        }
        catch (AttachmentStagingHelper.EmptyAttachmentException)
        {
            CleanupStagedFiles(stagedList);
            return new SharedFeedResult(SharedFeedMode.Failed, "所选文件为空，无法上传");
        }
        catch (Exception ex)
        {
            CleanupStagedFiles(stagedList);
            return new SharedFeedResult(SharedFeedMode.Failed, "读取上传文件失败：" + ex.Message);
        }
        var fullPaths = stagedList.ToArray();

        ResumeIfSuspended();
        await CancelPendingSharedFeedAsync();

        var core = Control.CoreWebView2;
        try
        {
            // 等待 SPA 水合完成（避免 SSR 初始 <input type=file> 尚未绑定 React onChange 时触发直塞失效）
            for (var wait = 0; wait < 10; wait++)
            {
                var hydrated = await core.ExecuteScriptAsync(
                    "(function(){var a=document.querySelectorAll('input[type=\"file\"]');if(!a.length)return '0';var f=a[a.length-1];return Object.keys(f).some(function(k){return k.indexOf('__reactProps')===0||k.indexOf('__reactFiber')===0;})?'1':'0';})()");
                if (hydrated != null && hydrated.Contains('1')) break;
                await Task.Delay(250);
            }
            await core.CallDevToolsProtocolMethodAsync("DOM.enable", "{}");
            var docJson = await core.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{\"depth\":1,\"pierce\":true}");
            long rootNodeId = 0;
            using (var doc = JsonDocument.Parse(docJson))
            {
                if (doc.RootElement.TryGetProperty("root", out var rootEl)
                    && rootEl.TryGetProperty("nodeId", out var nidEl)
                    && nidEl.TryGetInt64(out var parsedRoot))
                {
                    rootNodeId = parsedRoot;
                }
            }

            if (rootNodeId > 0)
            {
                var queryJson = await core.CallDevToolsProtocolMethodAsync("DOM.querySelectorAll",
                    JsonSerializer.Serialize(new { nodeId = rootNodeId, selector = "input[type=file]" }));
                var nodeIds = new List<long>();
                using (var qDoc = JsonDocument.Parse(queryJson))
                {
                    if (qDoc.RootElement.TryGetProperty("nodeIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            if (el.TryGetInt64(out var id) && id > 0) nodeIds.Add(id);
                        }
                    }
                }

                // 优先取最后一个 file input（SPA 聊天页的当前输入区通常在 DOM 靠后位置）
                for (var i = nodeIds.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        var setPayload = JsonSerializer.Serialize(new { nodeId = nodeIds[i], files = fullPaths });
                        await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", setPayload);
                        Log.I("MuseSharedSpace", $"cdp direct feed ok id={AccountId} files={fullPaths.Length}");
                        return new SharedFeedResult(SharedFeedMode.DirectInjected);
                    }
                    catch
                    {
                        // 尝试下一个候选 input[type=file]
                    }
                }
            }

            // 兜底：一次性文件选择器拦截（用户点页面「+」号即刻直填并自动关闭拦截）
            await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
            EnsureFileChooserReceiverAttached(core);
            pendingSharedFeedFiles = fullPaths;
            var cts = new CancellationTokenSource();
            pendingSharedFeedCts = cts;
            await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":true}");
            _ = AutoExpirePendingSharedFeedAsync(cts.Token);
            Log.I("MuseSharedSpace", $"cdp chooser intercept armed id={AccountId} files={fullPaths.Length}");
            return new SharedFeedResult(SharedFeedMode.ArmedChooserIntercept);
        }
        catch (Exception ex)
        {
            await CancelPendingSharedFeedAsync();
            Log.I("MuseSharedSpace", $"cdp feed failed id={AccountId} type={ex.GetType().Name}");
            return new SharedFeedResult(SharedFeedMode.Failed, ex.Message);
        }
    }

    public async Task CancelPendingSharedFeedAsync()
    {
        var cts = Interlocked.Exchange(ref pendingSharedFeedCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        var hadPending = Interlocked.Exchange(ref pendingSharedFeedFiles, null) != null;
        if (!hadPending || disposing || Control.CoreWebView2 == null) return;
        try
        {
            await Control.CoreWebView2.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":false}");
        }
        catch { }
    }

    private void EnsureFileChooserReceiverAttached(CoreWebView2 core)
    {
        if (fileChooserReceiver != null) return;
        fileChooserReceiver = core.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");
        fileChooserReceiver.DevToolsProtocolEventReceived += OnDevToolsFileChooserOpened;
    }

    private async void OnDevToolsFileChooserOpened(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
    {
        var files = Interlocked.Exchange(ref pendingSharedFeedFiles, null);
        var cts = Interlocked.Exchange(ref pendingSharedFeedCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        if (disposing || Control.CoreWebView2 == null) return;
        var core = Control.CoreWebView2;
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", "{\"enabled\":false}");
        }
        catch { }

        if (files == null || files.Length == 0) return;

        try
        {
            long backendNodeId = 0;
            using (var doc = JsonDocument.Parse(e.ParameterObjectAsJson))
            {
                if (doc.RootElement.TryGetProperty("backendNodeId", out var bEl) && bEl.TryGetInt64(out var parsed))
                    backendNodeId = parsed;
            }
            if (backendNodeId <= 0)
            {
                SharedFeedCompleted?.Invoke(this, false, "未能定位页面上传控件");
                return;
            }
            var payload = JsonSerializer.Serialize(new { backendNodeId, files });
            await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", payload);
            Log.I("MuseSharedSpace", $"cdp intercepted feed ok id={AccountId} files={files.Length}");
            SharedFeedCompleted?.Invoke(this, true, null);
        }
        catch (Exception ex)
        {
            Log.I("MuseSharedSpace", $"cdp intercepted feed failed id={AccountId} type={ex.GetType().Name}");
            SharedFeedCompleted?.Invoke(this, false, ex.Message);
        }
    }

    private static void CleanupStagedFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
    }

    private async Task AutoExpirePendingSharedFeedAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), token);
            if (!disposing)
                await Control.Dispatcher.InvokeAsync(async () => await CancelPendingSharedFeedAsync()).Task.Unwrap();
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>
    /// 将工作流提示词/调度信封填入当前 Muse 页面的聊天输入框（React 兼容）；autoSend=true 时自动触发发送按钮。
    /// </summary>
    public async Task<bool> InjectPromptTextAsync(string promptText, bool autoSend = false)
    {
        if (disposing || Control.CoreWebView2 == null || string.IsNullOrWhiteSpace(promptText))
            return false;
        ResumeIfSuspended();
        var serializedText = JsonSerializer.Serialize(promptText);
        var autoSendLiteral = autoSend ? "true" : "false";
        var script = $$"""
            (function(){
              var text = {{serializedText}};
              var autoSend = {{autoSendLiteral}};
              function isVisible(el){
                if(!el || !el.isConnected) return false;
                var r = el.getBoundingClientRect();
                return r && r.width > 10 && r.height > 10;
              }
              var boxes = Array.prototype.slice.call(document.querySelectorAll('textarea, [contenteditable="true"][role="textbox"], [contenteditable="true"]'));
              var target = null;
              for(var i = boxes.length - 1; i >= 0; i--){
                if(isVisible(boxes[i])){ target = boxes[i]; break; }
              }
              if(!target) return '0';
              target.focus();
              if(target.tagName === 'TEXTAREA' || target.tagName === 'INPUT'){
                var proto = target.tagName === 'TEXTAREA' ? window.HTMLTextAreaElement.prototype : window.HTMLInputElement.prototype;
                var desc = Object.getOwnPropertyDescriptor(proto, 'value');
                if(desc && desc.set) desc.set.call(target, text);
                else target.value = text;
                target.dispatchEvent(new Event('input', { bubbles: true }));
                target.dispatchEvent(new Event('change', { bubbles: true }));
              } else {
                try {
                  document.execCommand('selectAll', false, null);
                  if(!document.execCommand('insertText', false, text)){
                    target.textContent = text;
                  }
                } catch(e) {
                  target.textContent = text;
                }
                target.dispatchEvent(new InputEvent('input', { bubbles: true, data: text, inputType: 'insertText' }));
              }
              if(autoSend){
                function trySend(attempt){
                  var btns = document.querySelectorAll('button, [role="button"], input[type="submit"]');
                  var candidate = null;
                  for(var j = btns.length - 1; j >= 0; j--){
                    var b = btns[j];
                    if(!isVisible(b)) continue;
                    var aria = (b.getAttribute('aria-label') || '').trim();
                    var sig = [aria, b.getAttribute('title'), b.getAttribute('data-testid'), b.textContent].join(' ').trim();
                    if(/(语音|附加|返回|voice|attach|back|upload|mic)/i.test(sig)) continue;
                    if(/^(发送|提交|send|submit)$/i.test(aria) || /(发送消息|发送提示|\bsend\b|arrow-up|paper-plane)/i.test(sig)){ candidate = b; break; }
                  }
                  if(candidate && !candidate.disabled && candidate.getAttribute('aria-disabled') !== 'true'){
                    candidate.click();
                    return;
                  }
                  if(attempt < 16){
                    setTimeout(function(){ trySend(attempt + 1); }, 350);
                  } else {
                    target.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true }));
                  }
                }
                setTimeout(function(){ trySend(0); }, 350);
              }
              return '1';
            })();
            """;
        try
        {
            var res = await Control.CoreWebView2.ExecuteScriptAsync(script);
            return res != null && res.Contains('1');
        }
        catch (Exception ex)
        {
            Log.I("MuseWorkflow", $"inject prompt failed id={AccountId} type={ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>从当前 Muse 页面提取最新代码块或助手回复文本（用于一键解析 DAG / L1 收卷 / Critic 裁决）。</summary>
    public async Task<string> ExtractLatestAssistantTextAsync()
    {
        if (disposing || Control.CoreWebView2 == null) return "";
        ResumeIfSuspended();
        const string script = """
            (function(){
              var root = document.querySelector('main') || document.body;
              if(!root) return '';
              var codes = root.querySelectorAll('pre code, pre');
              for(var i = codes.length - 1; i >= 0; i--){
                var t = (codes[i].textContent || '').trim();
                if(t.length >= 2 && t.indexOf('{') !== -1 && t.indexOf('}') !== -1){
                  return t;
                }
              }
              var msgs = root.querySelectorAll('[data-message-author-role="assistant"], article, [class*="assistant"], [class*="message"]');
              for(var j = msgs.length - 1; j >= 0; j--){
                var mt = (msgs[j].textContent || '').trim();
                if(mt.length >= 2 && mt.indexOf('{') !== -1 && mt.indexOf('}') !== -1){
                  return mt;
                }
              }
              return '';
            })();
            """;
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(script);
            if (string.IsNullOrWhiteSpace(raw) || raw == "null") return "";
            return JsonSerializer.Deserialize<string>(raw) ?? "";
        }
        catch
        {
            return "";
        }
    }

    public async Task ApplyPoolBridgeAsync(string? poolId, string? poolName)
    {
        activePoolId = poolId;
        activePoolName = poolName;
        if (disposing || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        try
        {
            var script = string.IsNullOrEmpty(poolId)
                ? MergedPoolBridgeHelper.BuildStopScript()
                : MergedPoolBridgeHelper.BuildStartBridgeScript(poolId, poolName ?? "", AccountId);
            await Control.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            Log.I("MusePool", $"apply bridge failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task SetQuotaGuardAsync(string mode)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(MergedPoolBridgeHelper.BuildSetQuotaGuardScript(mode));
        }
        catch { }
    }

    public async Task ProbeQuotaAsync(bool force = true)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(MergedPoolBridgeHelper.BuildProbeQuotaScript(force));
        }
        catch { }
    }

    public async Task TriggerSendNowAsync()
    {
        if (disposing || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        try
        {
            await Control.CoreWebView2.ExecuteScriptAsync(MergedPoolBridgeHelper.BuildTriggerSendScript());
        }
        catch { }
    }

    public async Task InjectMergedHistoryAsync(
        string poolName,
        IReadOnlyList<MergedPoolThread> threads,
        string? activeChatUrl,
        bool chinese,
        IReadOnlyDictionary<long, string>? accountNames = null,
        IReadOnlySet<long>? activeMemberIds = null,
        IReadOnlyDictionary<long, bool>? memberLoggedMap = null)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        try
        {
            var script = MergedPoolBridgeHelper.BuildInjectMergedHistoryScript(
                poolName, threads, activeChatUrl, chinese, accountNames, activeMemberIds, memberLoggedMap);
            await Control.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    public async Task TriggerExtractHandoffSnapshotAsync(string token, long maxVideoBytes = 250L * 1024L * 1024L, long maxImageBytes = 20L * 1024L * 1024L)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        ResumeIfSuspended();
        try
        {
            var script = MergedPoolBridgeHelper.BuildExtractHandoffSnapshotScript(token, maxVideoBytes, maxImageBytes);
            await Control.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            Log.I("MusePool", $"extract handoff failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    public async Task InjectStitchedHistoryAsync(string stitchedInnerHtml, bool isDark)
    {
        if (disposing || Control.CoreWebView2 == null || string.IsNullOrWhiteSpace(stitchedInnerHtml)) return;
        ResumeIfSuspended();
        try
        {
            var script = MergedPoolBridgeHelper.BuildStitchHistoryScript(stitchedInnerHtml, isDark);
            await Control.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception ex)
        {
            Log.I("MusePool", $"stitch history failed id={AccountId} type={ex.GetType().Name}");
        }
    }

    /// <summary>导出整个 profile 中尚有效的 muse.ai Cookie；不导航，也不记录 Cookie 内容。</summary>
    public async Task<List<CredentialCookie>> ExportMuseCookiesAsync()
    {
        try
        {
            var cookies = await Core.CookieManager.GetCookiesAsync(null);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            return cookies
                .Where(cookie => IsMuseCookieDomain(cookie.Domain))
                .Select(ToCredentialCookie)
                .Where(cookie => cookie.IsSession || cookie.ExpiresUnixSeconds > now)
                .ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            throw new InvalidDataException("Cookie 导出失败");
        }
    }

    /// <summary>
    /// 使用归档的同一套规则校验后写入 Cookie，并从整个 profile 回读核对；不触发导航。
    /// 新建 Cookie 默认为 session；仅持久 Cookie 设置 Expires，保留浏览器报告的域表示。
    /// </summary>
    public async Task<bool> RestoreMuseCookiesAsync(IReadOnlyList<CredentialCookie> cookies)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(cookies);
            var sources = cookies.ToList();
            CredentialArchive.Validate(new CredentialBundle
            {
                Accounts = new() { new CredentialAccount { CookiesCaptured = true, Cookies = sources } },
            });

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            sources = sources.Where(cookie => cookie.IsSession || cookie.ExpiresUnixSeconds > now).ToList();
            if (!sources.Any(cookie => string.Equals(cookie.Name, AuthCookieName, StringComparison.Ordinal)))
                return false;

            var manager = Core.CookieManager;
            var validated = new List<(CredentialCookie Source, CoreWebView2Cookie Cookie)>();
            foreach (var source in sources)
            {
                var cookie = manager.CreateCookie(source.Name, source.Value, source.Domain, source.Path);
                cookie.IsSecure = source.IsSecure;
                cookie.IsHttpOnly = source.IsHttpOnly;
                cookie.SameSite = ParseSameSite(source.SameSite);
                if (!source.IsSession)
                    cookie.Expires = DateTimeOffset.FromUnixTimeMilliseconds(
                        (long)Math.Round(source.ExpiresUnixSeconds!.Value * 1000d)).UtcDateTime;
                validated.Add((source, cookie));
            }

            foreach (var item in validated) manager.AddOrUpdateCookie(item.Cookie);
            var stored = await manager.GetCookiesAsync(null);
            foreach (var item in validated)
            {
                var actual = stored.FirstOrDefault(cookie => CookieIdentityEquals(cookie, item.Source));
                if (actual == null)
                {
                    // Cookie may expire between validation and the asynchronous readback.
                    if (!item.Source.IsSession && item.Source.ExpiresUnixSeconds
                        <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d) continue;
                    if (item.Source.Name == AuthCookieName) continue;
                    throw new InvalidDataException("Cookie 恢复校验失败");
                }
                if (!CookieAttributesEqual(actual, item.Source))
                    throw new InvalidDataException("Cookie 恢复校验失败");
            }

            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
            return sources.Where(source => source.Name == AuthCookieName)
                .Any(source => stored.Any(cookie => CookieIdentityEquals(cookie, source)
                    && CookieAttributesEqual(cookie, source)
                    && (cookie.IsSession || ToCredentialCookie(cookie).ExpiresUnixSeconds > now)));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // COM and validation exceptions can contain Cookie values; never retain an inner exception.
            throw new InvalidDataException("Cookie 恢复失败");
        }
    }

    public async Task<List<string>> GetMuseCookieNamesAsync()
    {
        var cookies = await Core.CookieManager.GetCookiesAsync("https://muse.ai/");
        return cookies.Select(c => c.Name).ToList();
    }

    private static CredentialCookie ToCredentialCookie(CoreWebView2Cookie cookie)
    {
        var session = cookie.IsSession;
        double? expiry = session
            ? null
            : new DateTimeOffset(DateTime.SpecifyKind(cookie.Expires, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds() / 1000d;
        return new CredentialCookie
        {
            Name = cookie.Name,
            Value = cookie.Value,
            Domain = cookie.Domain,
            Path = cookie.Path,
            IsSecure = cookie.IsSecure,
            IsHttpOnly = cookie.IsHttpOnly,
            IsSession = session,
            SameSite = cookie.SameSite.ToString(),
            ExpiresUnixSeconds = expiry,
        };
    }

    private static CoreWebView2CookieSameSiteKind ParseSameSite(string sameSite)
    {
        if (!Enum.TryParse<CoreWebView2CookieSameSiteKind>(sameSite, ignoreCase: false, out var parsed)
            || !Enum.IsDefined(parsed) || parsed.ToString() != sameSite)
            throw new InvalidDataException("Cookie 数据无效");
        return parsed;
    }

    private static bool CookieIdentityEquals(CoreWebView2Cookie actual, CredentialCookie expected)
        => string.Equals(actual.Name, expected.Name, StringComparison.Ordinal)
        && string.Equals(actual.Domain, expected.Domain, StringComparison.OrdinalIgnoreCase)
        && string.Equals(actual.Path, expected.Path, StringComparison.Ordinal);

    private static bool CookieAttributesEqual(CoreWebView2Cookie actual, CredentialCookie expected)
    {
        var actualExpiry = actual.IsSession
            ? (double?)null
            : new DateTimeOffset(DateTime.SpecifyKind(actual.Expires, DateTimeKind.Utc))
                .ToUnixTimeMilliseconds() / 1000d;
        return actual.Value == expected.Value
            && actual.IsSecure == expected.IsSecure
            && actual.IsHttpOnly == expected.IsHttpOnly
            && actual.IsSession == expected.IsSession
            && actual.SameSite.ToString() == expected.SameSite
            && ((actualExpiry is null && expected.ExpiresUnixSeconds is null)
                || (actualExpiry is double actualSeconds && expected.ExpiresUnixSeconds is double expectedSeconds
                    && Math.Abs(actualSeconds - expectedSeconds) < 0.001));
    }

    private static bool IsMuseCookieDomain(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return false;
        var value = domain.StartsWith('.') ? domain[1..] : domain;
        return value.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
            || value.EndsWith(".muse.ai", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>诊断只输出 localStorage 键和 cookie 名，不记录 cookie 值。</summary>
    public Task<string> EvalAuthStateAsync() => Core.ExecuteScriptAsync(
        "(function(){try{return JSON.stringify({storageKeys:Object.keys(localStorage),"
        + "cookieNames:document.cookie.split(';').filter(Boolean).map(x=>x.trim().split('=')[0])})}"
        + "catch(e){return 'unavailable'}})()");

    /// <summary>向当前 muse.ai 顶层文档安全回传已保存的 Jarvis 状态（先复验当前 URL 防跨导航 TOCTOU）。</summary>
    public void PostJarvisSavedStateIfOnMuse(string savedStateJson)
    {
        if (disposing || Control.CoreWebView2 == null || string.IsNullOrEmpty(savedStateJson) || savedStateJson == "{}")
            return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source))
            return;
        try
        {
            Control.CoreWebView2.PostWebMessageAsString("jarvis_state:" + savedStateJson);
        }
        catch { }
    }

    /// <summary>按需切换 muse.ai 页内悬浮上传条（shown / hidden / not_upload_page / no_hook）。</summary>
    public async Task<string> ToggleJarvisUploadBarAsync()
    {
        if (disposing || Control.CoreWebView2 == null) return "no_hook";
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return "not_muse";
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(
                "(function(){try{if(window.__museJarvisToggleUploadBar)return window.__museJarvisToggleUploadBar();return 'no_hook';}catch(e){return 'err';}})();");
            return string.IsNullOrWhiteSpace(raw) ? "err" : raw.Trim().Trim('"');
        }
        catch
        {
            return "err";
        }
    }

    /// <summary>原生通道上传完成后回注 file_ref 附件或刷新 System files 页面（强验 muse.ai 来源）。</summary>
    public async Task NotifyNativeUploadedAttachmentsAsync(string fileRefItemsJson, string uploadMode)
    {
        if (disposing || Control.CoreWebView2 == null) return;
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return;
        try
        {
            if (string.Equals(uploadMode, "files", StringComparison.OrdinalIgnoreCase))
            {
                await Control.CoreWebView2.ExecuteScriptAsync("window.location.reload()");
            }
            else
            {
                var quoted = JsonSerializer.Serialize(fileRefItemsJson);
                await Control.CoreWebView2.ExecuteScriptAsync(
                    $"try{{if(window.__museJarvisAddPendingAttachments)window.__museJarvisAddPendingAttachments({quoted});}}catch(e){{}}");
            }
        }
        catch { }
    }

    /// <summary>在当前 muse.ai 账号页切回主聊天（/）。</summary>
    public async Task<string> SwitchToMainChatAsync()
    {
        if (disposing || Control.CoreWebView2 == null) return "unavailable";
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source))
        {
            Navigate(StartUrl);
            return "navigated_main";
        }
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(LocalBrowserAgentProtocol.BuildSwitchToMainChatScript());
            return string.IsNullOrWhiteSpace(raw) ? "err" : raw.Trim().Trim('"');
        }
        catch { return "err"; }
    }

    /// <summary>打开/收起 muse.ai 原生「聊天与旁聊（Side chats）」列表抽屉，方便自由选择任意旁聊。</summary>
    public async Task<string> ToggleSideChatsDrawerAsync()
    {
        if (disposing || Control.CoreWebView2 == null) return "unavailable";
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source)) return "not_muse";
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(LocalBrowserAgentProtocol.BuildToggleSideChatsScript());
            return string.IsNullOrWhiteSpace(raw) ? "err" : raw.Trim().Trim('"');
        }
        catch { return "err"; }
    }

    /// <summary>在当前 muse.ai 账号页一键新建旁聊（/thread/new），专门用于操作共享浏览器标签页而不打扰主聊天。</summary>
    public async Task<string> StartNewSideChatAsync()
    {
        if (disposing || Control.CoreWebView2 == null) return "unavailable";
        if (!MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source))
        {
            Navigate("https://muse.ai/thread/new");
            return "navigated_new_thread";
        }
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(LocalBrowserAgentProtocol.BuildStartNewSideChatScript());
            return string.IsNullOrWhiteSpace(raw) ? "err" : raw.Trim().Trim('"');
        }
        catch { return "err"; }
    }

    /// <summary>读取当前 muse.ai 会话类型（main / side_chat / new_side_chat / other）及标题。</summary>
    public async Task<(string Kind, string Path, string Title)> ReadChatContextAsync()
    {
        if (disposing || Control.CoreWebView2 == null || !MuseUrlHelper.IsMusePage(Control.CoreWebView2.Source))
            return ("other", "", "");
        try
        {
            var raw = await Control.CoreWebView2.ExecuteScriptAsync(LocalBrowserAgentProtocol.BuildReadChatContextScript());
            if (string.IsNullOrWhiteSpace(raw) || raw == "null") return ("other", "", "");
            var json = JsonSerializer.Deserialize<string>(raw) ?? "";
            if (string.IsNullOrWhiteSpace(json)) return ("other", "", "");
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var kind = r.TryGetProperty("kind", out var k) ? (k.GetString() ?? "other") : "other";
            var path = r.TryGetProperty("path", out var p) ? (p.GetString() ?? "") : "";
            var title = r.TryGetProperty("title", out var t) ? (t.GetString() ?? "") : "";
            return (kind, path, title);
        }
        catch
        {
            return ("other", "", "");
        }
    }

    private async Task ScheduleMuseAvatarExtractAsync()
    {
        foreach (var delayMs in new[] { 1500, 4500 })
        {
            try
            {
                await Task.Delay(delayMs);
                if (disposing || Control.CoreWebView2 == null) return;
                var url = Control.CoreWebView2.Source ?? "";
                if (!MuseUrlHelper.IsMusePage(url)) return;
                await Control.CoreWebView2.ExecuteScriptAsync(MuseAvatarHelper.BuildExtractScript());
            }
            catch { }
        }
    }

    public ValueTask DisposeAsync()
    {
        Control.Dispatcher.VerifyAccess();
        disposeTask ??= DisposeCoreAsync();
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        disposing = true;
        NavigationStarting = null;
        NavigationCompleted = null;
        RendererFailed = null;
        CurrentUrlChanged = null;
        TaskEventReceived = null;
        PoolEventReceived = null;
        MuseAvatarReceived = null;
        JarvisEventReceived = null;
        LocalBrowserEventReceived = null;
        JarvisNativeRequestObserved = null;
        DownloadCompleted = null;
        SharedFeedCompleted = null;
        pendingSharedFeedFiles = null;
        var cts = Interlocked.Exchange(ref pendingSharedFeedCts, null);
        if (cts != null) { try { cts.Cancel(); } catch { } cts.Dispose(); }
        if (fileChooserReceiver != null)
        {
            try { fileChooserReceiver.DevToolsProtocolEventReceived -= OnDevToolsFileChooserOpened; } catch { }
            fileChooserReceiver = null;
        }
        if (browserProcessId != null)
            PendingProfileExits[profileDirectory] = browserExited.Task;

        Exception? failure = null;
        try
        {
            if (Control.Parent is System.Windows.Controls.Panel panel) panel.Children.Remove(Control);
            Control.Dispose();
        }
        catch (Exception ex) { failure = ex; }
        try
        {
            if (proxyBridge != null) await proxyBridge.DisposeAsync();
        }
        catch (Exception ex) { failure ??= ex; }
        try
        {
            if (singBoxBridge != null) await singBoxBridge.DisposeAsync();
        }
        catch (Exception ex) { failure ??= ex; }

        if (browserProcessId != null)
        {
            try
            {
                await browserExited.Task.WaitAsync(ExitTimeout);
                PendingProfileExits.TryRemove(profileDirectory, out _);
            }
            catch (TimeoutException)
            {
                failure ??= new IOException("等待旧浏览器退出超时。账号数据未删除，请关闭其他使用此目录的窗口后重试。");
            }
        }
        else if (environment != null)
        {
            environment.BrowserProcessExited -= OnBrowserProcessExited;
        }
        if (failure != null) throw failure;
    }
}
