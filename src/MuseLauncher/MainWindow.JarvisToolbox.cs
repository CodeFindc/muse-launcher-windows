using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// MainWindow 的 Jarvis 文件通道（Noise XX 原生上传 + HTTP 网关 + 自动捕获）与全账号共用工具箱集成。
/// </summary>
public partial class MainWindow
{
    private JarvisSessionStore jarvisStore = null!;
    private ToolboxStore toolboxStore = null!;
    private LocalBrowserWindow? localBrowserWindow;
    private LocalFilesNodeWindow? localFilesNodeWindow;
    private volatile LocalFilesNodeConfig localFilesConfig = new();
    private MuseFilesNodePool museFilesNodePool = null!;
    private readonly object filesNodeGate = new();
    private readonly Dictionary<long, long> filesNodeEpochs = new();
    private readonly Dictionary<long, string> filesNodeInFlightProxies = new();
    private readonly HashSet<long> manuallyStoppedFilesNodeAccounts = new();
    private readonly HashSet<long> autoConnectFilesNodeBusySet = new();
    private readonly HashSet<long> deletingFilesNodeAccounts = new();
    private long globalFilesNodeEpoch;
    private bool nativeUploadInFlight;
    private DispatcherTimer? railLongPressTimer;
    private long railLongPressAccountId = -1;
    private bool railLongPressTriggered;

    private void InitJarvisAndToolbox(string appDir)
    {
        jarvisStore = new JarvisSessionStore(
            Path.Combine(appDir, "JarvisSessions"),
            new DpapiSecretProtector("JarvisSession.v1"));
        toolboxStore = new ToolboxStore(
            Path.Combine(appDir, "Toolbox"),
            new DpapiSecretProtector("SharedToolbox.v1"));
        localFilesConfig = LocalFilesConfigStore.Load();
        var browserCfg = LocalBrowserConfigStore.Load();
        LocalBrowserCatalog.SetExtraProtectedProfileRoots(LocalBrowserConfigStore.CollectAllProtectedRoots(browserCfg));
        var policy = new LocalFilesPolicy(
            () => localFilesConfig,
            extraProtectedDirs: new[] { appDir });
        InitBrowserCompanion();
        museFilesNodePool = new MuseFilesNodePool(() => localFilesConfig, new LocalFilesCommandEngine(policy))
        {
            ApprovalHandler = HandleLocalFileApprovalAsync,
        };
        AttachFilesNodePoolStateToCompanion();
    }

    private void StopLocalFilesNodeOnClose()
    {
        lock (filesNodeGate)
        {
            globalFilesNodeEpoch++;
            filesNodeInFlightProxies.Clear();
        }
        var pool = museFilesNodePool;
        if (pool != null)
            _ = Task.Run(async () => { try { await pool.DisposeAsync().ConfigureAwait(false); } catch { } });
    }

    private void OnHostJarvisNativeRequest(AccountWebHost host, string url, IReadOnlyDictionary<string, string> headers)
    {
        if (closing) return;
        var acctId = host.AccountId;
        var hdrCopy = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(() =>
        {
            jarvisStore.CaptureFromNativeRequest(acctId, url, hdrCopy);
            TryAutoConnectFilesNodeIfReady(acctId);
            TrySyncBrowserEndpointIfConnected(acctId);
        });
    }

    private void OnHostJarvisEvent(AccountWebHost host, string rawJson)
    {
        if (closing || string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var fn = root.TryGetProperty("fn", out var fnEl) && fnEl.ValueKind == JsonValueKind.String
                ? (fnEl.GetString() ?? "") : "";
            var accountId = host.AccountId;

            switch (fn)
            {
                case "captured":
                {
                    var u = root.TryGetProperty("url", out var uEl) ? uEl.GetString() : "";
                    var a = root.TryGetProperty("auth", out var aEl) ? aEl.GetString() : "";
                    var d = root.TryGetProperty("dir", out var dEl) ? dEl.GetString() : "";
                    _ = Task.Run(() =>
                    {
                        jarvisStore.CaptureFromJsHook(accountId, u, a, d);
                        TryAutoConnectFilesNodeIfReady(accountId);
                        TrySyncBrowserEndpointIfConnected(accountId);
                    });
                    break;
                }
                case "trace":
                {
                    var tag = root.TryGetProperty("tag", out var tEl) ? tEl.GetString() : "JS";
                    var detail = root.TryGetProperty("detail", out var dEl) ? dEl.GetString() : "";
                    _ = Task.Run(() => jarvisStore.RecordTrace(accountId, tag, detail));
                    break;
                }
                case "getSavedStateJson":
                {
                    _ = Task.Run(() =>
                    {
                        var savedJson = jarvisStore.BuildSavedStateJson(accountId);
                        if (savedJson == "{}") return;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!closing && sessions.IsRegistered(accountId, host))
                                host.PostJarvisSavedStateIfOnMuse(savedJson);
                        });
                    });
                    break;
                }
                case "openSystemFilesManager":
                {
                    var acct = store.FindById(accountId);
                    if (acct != null) OpenFileManagerForAccount(acct);
                    break;
                }
                case "openNativeUpload":
                {
                    var mode = root.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.String
                        ? (mEl.GetString() ?? "chat") : "chat";
                    var acct = store.FindById(accountId);
                    if (acct != null) _ = PromptAndUploadViaNativeChannelAsync(acct, host, mode);
                    break;
                }
            }
        }
        catch { }
    }

    private async Task PromptAndUploadViaNativeChannelAsync(Account account, AccountWebHost host, string uploadMode)
    {
        if (closing) return;
        if (nativeUploadInFlight)
        {
            Toast("附件正在上传，请稍候");
            return;
        }
        var ofd = new OpenFileDialog
        {
            Title = "选择要通过原生 Noise 通道上传的文件",
            Multiselect = true,
        };
        if (ofd.ShowDialog(this) != true || ofd.FileNames.Length == 0) return;

        nativeUploadInFlight = true;
        var stagedFiles = new List<(string StagedPath, string OrigName, string Mime)>();
        var uploadedItems = new List<object>();
        var fatalLocalError = false;
        var lastError = "";
        var okCount = 0;

        Toast($"正在通过原生通道上传 {ofd.FileNames.Length} 个文件...");
        try
        {
            var creds = await Task.Run(() => jarvisStore.Load(account.Id));
            var lang = FingerprintProfile.ResolveEffectiveAcceptLanguage(account.FpLanguage, Strings.CurrentPreference);
            var ua = fingerprintIsolationEnabled
                ? FingerprintProfile.Resolve(account.Id, account.FpSeed, null, account.FpTimezone, account.FpLanguage, true).UserAgent
                : JarvisFsClient.DefaultUserAgent;
            var nativeChannel = creds.HasNativeNoise
                ? new HatchNativeChannel(
                    creds.HasValidBaseUrl ? creds.BaseUrl : "https://hatch.metaaivm.com/",
                    creds.VmHost, creds.EffectiveNoiseJwt, ua,
                    creds.VmId, creds.NotaryToken, account.Proxy, lang)
                : null;
            JarvisFsClient? httpClient = null;
            if (creds.IsReady)
            {
                try { httpClient = new JarvisFsClient(creds.BaseUrl, creds.Jwt, null, account.Proxy, ua, lang); }
                catch { }
            }

            try
            {
                foreach (var src in ofd.FileNames)
                {
                    if (!File.Exists(src)) continue;
                    var origName = Path.GetFileName(src);
                    var staged = await AttachmentStagingHelper.StageFileAsync(
                        src, AttachmentStagingHelper.DefaultStagingDirectory,
                        AttachmentStagingHelper.DefaultMaxFileBytes, lifetime.Token);
                    stagedFiles.Add((staged, origName, GuessUploadMime(origName)));
                }
            }
            catch (AttachmentStagingHelper.AttachmentTooLargeException)
            {
                fatalLocalError = true;
                lastError = "所选文件超过 250MB 上限";
            }
            catch (AttachmentStagingHelper.EmptyAttachmentException)
            {
                fatalLocalError = true;
                lastError = "所选文件为空，无法上传";
            }

            if (!fatalLocalError && stagedFiles.Count > 0 && (nativeChannel != null || httpClient != null))
            {
                var targetDir = string.IsNullOrWhiteSpace(creds.LastDir)
                    ? JarvisFsClient.UploadPathPrefix : (creds.LastDir.EndsWith('/') ? creds.LastDir : creds.LastDir + "/");

                await Task.Run(async () =>
                {
                    foreach (var sf in stagedFiles)
                    {
                        var targetPath = JarvisFsClient.MakeUploadPath(sf.OrigName, targetDir);
                        JarvisFsClient.WriteResult? wr = null;
                        if (nativeChannel != null)
                            wr = await nativeChannel.UploadFileAsync(sf.StagedPath, targetPath, true, true, null, lifetime.Token);
                        if ((wr == null || !wr.Ok) && httpClient != null)
                            wr = await httpClient.UploadFileAsync(sf.StagedPath, targetPath, true, true, null, null, lifetime.Token);

                        if (wr is { Ok: true })
                        {
                            okCount++;
                            uploadedItems.Add(new
                            {
                                type = "file_ref",
                                path = wr.Path ?? targetPath,
                                mime_type = sf.Mime,
                                filename = sf.OrigName,
                            });
                        }
                        else
                        {
                            lastError = wr?.Message ?? "原生通道上传失败";
                        }
                    }
                }, lifetime.Token);
            }
            else if (!fatalLocalError && nativeChannel == null && httpClient == null)
            {
                lastError = "尚未捕获 VM 凭据";
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
        }
        finally
        {
            foreach (var sf in stagedFiles)
            {
                try { if (File.Exists(sf.StagedPath)) File.Delete(sf.StagedPath); } catch { }
            }
            nativeUploadInFlight = false;
        }

        if (closing) return;

        if (okCount > 0)
        {
            Toast($"原生通道上传成功 {okCount} 个文件");
            var itemsJson = JsonSerializer.Serialize(uploadedItems);
            await host.NotifyNativeUploadedAttachmentsAsync(itemsJson, uploadMode);
        }
        else if (fatalLocalError)
        {
            Toast(lastError);
        }
        else
        {
            // 原生通道不可用或失败时自动回退 WebView2 CDP 网页直塞上传（绝不因为超限/空文件重复暂存）
            jarvisStore.RecordTrace(account.Id, "NATIVE_UP_FALLBACK", lastError);
            Toast($"原生通道回退网页上传：{lastError}");
            var feedRes = await host.FeedFilesAsync(ofd.FileNames);
            if (feedRes.Mode == SharedFeedMode.DirectInjected)
                Toast($"已通过网页通道注入 {ofd.FileNames.Length} 个文件");
            else if (feedRes.Mode == SharedFeedMode.ArmedChooserIntercept)
                Toast("请点击页面「+」附件按钮即可自动填入文件");
            else
                Toast("上传失败：" + (feedRes.ErrorMessage ?? lastError));
        }
    }

    private void OpenFileManagerForAccount(Account account)
    {
        if (closing) return;
        var win = new FileManagerWindow(
            account,
            jarvisStore,
            () => store.GetDownloadDirectory(),
            palette,
            () => fingerprintIsolationEnabled)
        {
            Owner = this,
        };
        win.Show();
    }

    private void OpenAccountToolbox(Account account)
    {
        if (closing) return;
        var bridge = new AccountToolboxWindow.HostBridge
        {
            GetWebHost = id => sessions.Snapshot().TryGetValue(id, out var h) ? h : null,
            EnsureWebHostAsync = async id =>
            {
                if (sessions.Snapshot().TryGetValue(id, out var existing) && !existing.IsDisposed)
                    return existing;
                await SwitchTo(id, animate: false);
                return sessions.Snapshot().TryGetValue(id, out var created) && !created.IsDisposed ? created : null;
            },
            GetAllAccounts = () => store.All(),
            SwitchToAccountAsync = id => SwitchTo(id, animate: true),
            OpenFileManager = OpenFileManagerForAccount,
        };
        var win = new AccountToolboxWindow(account, toolboxStore, bridge, palette)
        {
            Owner = this,
        };
        win.Show();
    }

    private async void OnRailQuickUploadClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        try
        {
            var current = store.FindById(store.GetCurrentId()) ?? store.All().FirstOrDefault();
            if (current == null)
            {
                Toast("请先创建一个账号");
                return;
            }
            var host = sessions.Current;
            // 校验 WebView2 宿主归属与当前活跃账号一致，防止切号途中操控已隐藏的旧账号页面
            if (host != null && !host.IsDisposed && host.AccountId == current.Id)
            {
                var res = await host.ToggleJarvisUploadBarAsync();
                if (res == "shown" || res == "hidden") return;
            }
            if (closing || store.GetCurrentId() != current.Id) return;
            var freshCurrent = store.FindById(current.Id);
            if (freshCurrent != null)
                OpenFileManagerForAccount(freshCurrent);
        }
        catch { }
    }

    private void OnRailQuickUploadRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (closing) return;
        var current = store.FindById(store.GetCurrentId()) ?? store.All().FirstOrDefault();
        if (current == null)
        {
            Toast("请先创建一个账号");
            return;
        }
        OpenFileManagerForAccount(current);
    }

    private void OnRailToolboxClick(object sender, RoutedEventArgs e)
    {
        var current = store.FindById(store.GetCurrentId()) ?? store.All().FirstOrDefault();
        if (current == null)
        {
            Toast("请先创建一个账号");
            return;
        }
        OpenAccountToolbox(current);
    }

    private void OnRailLocalFilesClick(object sender, RoutedEventArgs e) => OpenLocalFilesNodeWindow();

    private void OpenLocalFilesNodeWindow()
    {
        if (closing) return;
        if (localFilesNodeWindow != null)
        {
            try
            {
                if (localFilesNodeWindow.WindowState == WindowState.Minimized)
                    localFilesNodeWindow.WindowState = WindowState.Normal;
                localFilesNodeWindow.SyncActiveAccountHeader();
                localFilesNodeWindow.Activate();
                return;
            }
            catch
            {
                localFilesNodeWindow = null;
            }
        }

        var bridge = new LocalFilesNodeWindow.HostBridge
        {
            GetCurrentAccount = () => store.FindById(store.GetCurrentId()),
            GetAllAccounts = () => store.All(),
            GetConfig = () => localFilesConfig,
            SaveConfig = cfg =>
            {
                LocalFilesConfigStore.SavePolicyPreservingClientIds(
                    cfg,
                    () => localFilesConfig,
                    merged => localFilesConfig = merged);
            },
            ConnectAccountAsync = id => ConnectLocalFilesNodeForAccountAsync(id, isManual: true),
            DisconnectAccountAsync = DisconnectLocalFilesNodeAccountAsync,
            ConnectAllReadyAsync = ConnectAllReadyFilesNodesAsync,
            DisconnectAllAsync = DisconnectAllLocalFilesNodesAsync,
            Toast = Toast,
        };
        var win = new LocalFilesNodeWindow(museFilesNodePool, bridge, palette) { Owner = this };
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(localFilesNodeWindow, win))
                localFilesNodeWindow = null;
        };
        localFilesNodeWindow = win;
        win.SyncActiveAccountHeader();
        win.Show();
    }

    private async Task ConnectLocalFilesNodeForAccountAsync(long accountId, bool isManual = false)
    {
        if (closing) return;
        var acct = store.FindById(accountId);
        if (acct == null)
        {
            if (isManual) Toast("账号不存在，请先选择一个账号");
            return;
        }

        long myEpoch;
        long myGlobal;
        lock (filesNodeGate)
        {
            if (deletingFilesNodeAccounts.Contains(accountId)) return;
            // 自动建连遇已手动断开账号立即退出，不递增 epoch、不置 inFlight、不落盘分配 ClientId
            if (!isManual && manuallyStoppedFilesNodeAccounts.Contains(accountId)) return;
            if (isManual) manuallyStoppedFilesNodeAccounts.Remove(accountId);
            filesNodeEpochs.TryGetValue(accountId, out var prev);
            myEpoch = prev + 1;
            filesNodeEpochs[accountId] = myEpoch;
            myGlobal = globalFilesNodeEpoch;
            filesNodeInFlightProxies[accountId] = (acct.Proxy ?? "").Trim();
        }

        try
        {
            var (ep, blockReason) = await BuildFilesNodeEndpointAsync(accountId);
            // 异步加载凭据返回后强验该账号建连代数、全局关闭代数、删号标记与手动断开标记，杜绝代理变更/并发建连乱序覆盖
            if (closing || !IsFilesNodeEpochCurrent(accountId, myEpoch, myGlobal))
                return;

            if (ep == null)
            {
                var latestAcct = store.FindById(accountId);
                if (latestAcct != null && latestAcct.ForceProxy && string.IsNullOrWhiteSpace((latestAcct.Proxy ?? "").Trim()))
                {
                    await museFilesNodePool.StopAccountAsync(accountId);
                }
                if (isManual && !string.IsNullOrWhiteSpace(blockReason))
                    Toast($"[{acct.Name}] {blockReason}");
                return;
            }

            // 在 StartAsync 锁内 StopCoreAsync 返回后也二次强验 epoch、未删号及最新 ForceProxy/代理一致性（彻底闭合 3s TOCTOU）
            bool CanStillStart()
            {
                if (closing || !IsFilesNodeEpochCurrent(accountId, myEpoch, myGlobal)) return false;
                var c = store.FindById(accountId);
                if (c == null) return false;
                var p = (c.Proxy ?? "").Trim();
                if (c.ForceProxy && string.IsNullOrWhiteSpace(p)) return false;
                return string.Equals(p, ep.RawProxy, StringComparison.Ordinal);
            }
            if (!CanStillStart()) return;

            // 重连时动态刷新该账号最新 VM JWT、NotaryToken 与代理策略（后台切号时继续保持独立在线）
            await museFilesNodePool.StartAccountAsync(
                ep,
                async _ =>
                {
                    if (closing || !IsFilesNodeEpochCurrent(accountId, myEpoch, myGlobal))
                        return null;
                    var (refreshed, _) = await BuildFilesNodeEndpointAsync(accountId).ConfigureAwait(false);
                    return refreshed;
                },
                canStart: CanStillStart);
        }
        finally
        {
            lock (filesNodeGate)
            {
                if (filesNodeEpochs.TryGetValue(accountId, out var cur) && cur == myEpoch)
                    filesNodeInFlightProxies.Remove(accountId);
            }
        }
    }

    private bool IsFilesNodeEpochCurrent(long accountId, long expectedEpoch, long expectedGlobal)
    {
        lock (filesNodeGate)
        {
            return globalFilesNodeEpoch == expectedGlobal
                && !deletingFilesNodeAccounts.Contains(accountId)
                && filesNodeEpochs.TryGetValue(accountId, out var cur)
                && cur == expectedEpoch
                && !manuallyStoppedFilesNodeAccounts.Contains(accountId);
        }
    }

    private void BeginAccountDeletingForFilesNode(long accountId)
    {
        lock (filesNodeGate)
        {
            deletingFilesNodeAccounts.Add(accountId);
            filesNodeEpochs.TryGetValue(accountId, out var prev);
            filesNodeEpochs[accountId] = prev + 1;
            filesNodeInFlightProxies.Remove(accountId);
        }
    }

    private void EndAccountDeletingForFilesNode(long accountId)
    {
        lock (filesNodeGate)
        {
            deletingFilesNodeAccounts.Remove(accountId);
        }
    }

    private async Task DisconnectLocalFilesNodeAccountAsync(long accountId)
    {
        lock (filesNodeGate)
        {
            filesNodeEpochs.TryGetValue(accountId, out var prev);
            filesNodeEpochs[accountId] = prev + 1;
            filesNodeInFlightProxies.Remove(accountId);
            manuallyStoppedFilesNodeAccounts.Add(accountId);
        }
        await museFilesNodePool.StopAccountAsync(accountId);
    }

    private async Task DisconnectAllLocalFilesNodesAsync()
    {
        var allIds = store.All().Select(a => a.Id).Union(museFilesNodePool.GetTrackedAccountIds()).Distinct().ToList();
        lock (filesNodeGate)
        {
            foreach (var id in allIds)
            {
                filesNodeEpochs.TryGetValue(id, out var prev);
                filesNodeEpochs[id] = prev + 1;
                filesNodeInFlightProxies.Remove(id);
                manuallyStoppedFilesNodeAccounts.Add(id);
            }
        }
        await museFilesNodePool.StopAllAsync();
    }

    private async Task ConnectAllReadyFilesNodesAsync()
    {
        if (closing) return;
        var accounts = store.All();
        if (accounts.Count == 0)
        {
            Toast("暂无可连接的账号");
            return;
        }
        var alreadyOnline = 0;
        var started = 0;
        var skippedNoCreds = 0;
        var skippedProxyBlocked = 0;
        var tasks = new List<Task>();

        foreach (var acct in accounts)
        {
            if (museFilesNodePool.IsAccountActive(acct.Id))
            {
                alreadyOnline++;
                continue;
            }
            if (acct.ForceProxy && string.IsNullOrWhiteSpace((acct.Proxy ?? "").Trim()))
            {
                skippedProxyBlocked++;
                continue;
            }
            var creds = await Task.Run(() => jarvisStore.Load(acct.Id));
            if (closing) return;
            if (!creds.HasNativeNoise)
            {
                skippedNoCreds++;
                continue;
            }
            started++;
            tasks.Add(ConnectLocalFilesNodeForAccountAsync(acct.Id, isManual: true));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);

        if (started > 0)
        {
            var notes = new List<string> { $"已并发发起 {started} 个账号的文件节点连接" };
            if (alreadyOnline > 0) notes.Add($"{alreadyOnline} 个已在线");
            if (skippedNoCreds > 0) notes.Add($"{skippedNoCreds} 个尚未捕获凭据");
            if (skippedProxyBlocked > 0) notes.Add($"{skippedProxyBlocked} 个因强制代理未配置已跳过");
            Toast(string.Join(" · ", notes));
        }
        else if (alreadyOnline > 0)
        {
            Toast($"全部就绪账号均已在线（{alreadyOnline} 个）"
                + (skippedNoCreds > 0 ? $"，另有 {skippedNoCreds} 个需先打开对话页捕获凭据" : ""));
        }
        else if (skippedProxyBlocked > 0)
        {
            Toast($"有 {skippedProxyBlocked} 个账号因开启「强制代理」但未配置代理已被阻断"
                + (skippedNoCreds > 0 ? $"，另有 {skippedNoCreds} 个尚未捕获凭据" : ""));
        }
        else
        {
            Toast("尚无已捕获 VM 凭据的账号，请先打开对应账号的 muse.ai 对话页");
        }
    }

    private async Task<(MuseNodeEndpointConfig? Endpoint, string? BlockReason)> BuildFilesNodeEndpointAsync(long accountId)
    {
        var acct = store.FindById(accountId);
        if (acct == null) return (null, "账号不存在");

        // Fail-Closed 代理校验：开启「强制代理」却无有效代理时严禁直连暴露真实 IP
        var rawProxy = (acct.Proxy ?? "").Trim();
        if (acct.ForceProxy && string.IsNullOrWhiteSpace(rawProxy))
            return (null, "当前账号已开启「强制代理」但未配置代理，已阻止文件节点直连");

        var creds = await Task.Run(() => jarvisStore.Load(acct.Id)).ConfigureAwait(false);
        if (!creds.HasNativeNoise)
            return (null, "当前账号尚未捕获到 Muse VM 凭据，请先在主窗口打开 muse.ai 对话页");

        var lang = FingerprintProfile.ResolveEffectiveAcceptLanguage(acct.FpLanguage, Strings.CurrentPreference);
        var ua = fingerprintIsolationEnabled
            ? FingerprintProfile.Resolve(acct.Id, acct.FpSeed, null, acct.FpTimezone, acct.FpLanguage, true).UserAgent
            : JarvisFsClient.DefaultUserAgent;
        var clientId = LocalFilesConfigStore.GetOrCreateClientId(
            () => localFilesConfig,
            next => localFilesConfig = next,
            acct.Id);
        var vmId = !string.IsNullOrWhiteSpace(creds.VmId)
            ? creds.VmId
            : (creds.VmHost.Contains('.') ? creds.VmHost[..creds.VmHost.IndexOf('.')] : "");
        // 指纹隔离模式下为每个账号生成独立的确定性主机标识，避免并发多账号暴露同一个 Environment.MachineName
        var displayName = fingerprintIsolationEnabled
            ? $"Windows PC (DESKTOP-{ComputeIsolatedHostTag(acct.Id, acct.FpSeed)})"
            : $"Windows PC ({Environment.MachineName})";

        var ep = new MuseNodeEndpointConfig(
            acct.Id,
            acct.Name,
            clientId,
            creds.HasValidBaseUrl ? creds.BaseUrl : "https://hatch.metaaivm.com/",
            vmId,
            creds.EffectiveNoiseJwt,
            creds.NotaryToken,
            ua,
            rawProxy,
            lang,
            displayName);
        return (ep, null);
    }

    private static string ComputeIsolatedHostTag(long accountId, string? fpSeed)
    {
        var input = $"muse-win-host:{accountId}:{fpSeed ?? ""}";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash, 0, 4);
    }

    private async Task RestartOrStopFilesNodeForProxyOrAccountChangeAsync(long? affectedAccountId, bool deleted = false)
    {
        if (affectedAccountId.HasValue)
        {
            var id = affectedAccountId.Value;
            bool wasActiveOrInFlight;
            bool wasManuallyStopped;
            long myEpoch;
            long myGlobal;
            lock (filesNodeGate)
            {
                wasActiveOrInFlight = museFilesNodePool.IsAccountActive(id) || filesNodeInFlightProxies.ContainsKey(id);
                wasManuallyStopped = manuallyStoppedFilesNodeAccounts.Contains(id);
                filesNodeEpochs.TryGetValue(id, out var prev);
                myEpoch = prev + 1;
                filesNodeEpochs[id] = myEpoch;
                myGlobal = globalFilesNodeEpoch;
                filesNodeInFlightProxies.Remove(id);
                if (deleted) manuallyStoppedFilesNodeAccounts.Remove(id);
            }
            if (!wasActiveOrInFlight && !deleted) return;
            try { await museFilesNodePool.StopAccountAsync(id, remove: deleted); } catch { }
            localFilesNodeWindow?.SyncActiveAccountHeader();
            if (deleted || closing) return;
            if (wasActiveOrInFlight && !wasManuallyStopped && IsFilesNodeEpochCurrent(id, myEpoch, myGlobal))
                await ConnectLocalFilesNodeForAccountAsync(id, isManual: false);
            return;
        }

        // 全局订阅刷新或账号导入：逐账号检查代理是否漂移，仅重建代理变化或被删账号，绝不误断未受影响账号
        List<long> candidateIds;
        lock (filesNodeGate)
            candidateIds = museFilesNodePool.GetTrackedAccountIds().Union(filesNodeInFlightProxies.Keys).Distinct().ToList();

        var rebuildTasks = new List<Task>();
        foreach (var id in candidateIds)
        {
            var acct = store.FindById(id);
            if (acct == null)
            {
                rebuildTasks.Add(RestartOrStopFilesNodeForProxyOrAccountChangeAsync(id, deleted: true));
                continue;
            }
            var nextProxy = (acct.Proxy ?? "").Trim();
            var isBlockedForce = acct.ForceProxy && string.IsNullOrWhiteSpace(nextProxy);
            bool drifted;
            lock (filesNodeGate)
            {
                var inFlightDrifted = filesNodeInFlightProxies.TryGetValue(id, out var inFlightProxy)
                    && (isBlockedForce || !string.Equals(inFlightProxy, nextProxy, StringComparison.Ordinal));
                var activeDrifted = museFilesNodePool.IsAccountActive(id)
                    && (isBlockedForce || !string.Equals(museFilesNodePool.GetActiveProxy(id), nextProxy, StringComparison.Ordinal));
                drifted = inFlightDrifted || activeDrifted;
            }
            if (drifted)
                rebuildTasks.Add(RestartOrStopFilesNodeForProxyOrAccountChangeAsync(id, deleted: false));
        }
        if (rebuildTasks.Count > 0)
            await Task.WhenAll(rebuildTasks);
        // 同步检查本地浏览器 browser.endpoint.v1 节点所绑定账号的代理是否发生漂移
        var boundBrowserAcctId = browserCompanion?.ConnectedAccountId ?? -1;
        if (boundBrowserAcctId > 0)
        {
            var boundAcct = store.FindById(boundBrowserAcctId);
            var nextP = (boundAcct?.Proxy ?? "").Trim();
            var blockedF = boundAcct == null || (boundAcct.ForceProxy && string.IsNullOrWhiteSpace(nextP));
            var node = browserCompanion!.EndpointNode;
            var nodeActive = node.ActiveAccountId == boundBrowserAcctId
                && node.State is MuseNodeConnectionState.Registered or MuseNodeConnectionState.Connecting or MuseNodeConnectionState.Reconnecting;
            if (blockedF || (nodeActive && !string.Equals(node.ActiveProxy, nextP, StringComparison.Ordinal)))
                OnBrowserCompanionAccountInvalidated(boundBrowserAcctId);
        }
        localFilesNodeWindow?.SyncActiveAccountHeader();
    }

    private void OnActiveAccountChangedForFilesNode(long newAccountId)
    {
        // 多账号并行模式：切号绝不断开已在线的其他账号文件节点，仅刷新界面并按需自动拉起新切入账号
        localFilesNodeWindow?.SyncActiveAccountHeader();
        if (localFilesConfig.AutoConnect && newAccountId > 0)
        {
            _ = Task.Run(() => TryAutoConnectFilesNodeIfReady(newAccountId));
        }
    }

    private async Task RestartActiveFilesNodesForFingerprintAsync()
    {
        if (closing) return;
        List<long> activeIds;
        lock (filesNodeGate)
        {
            activeIds = museFilesNodePool.GetTrackedAccountIds()
                .Where(id => museFilesNodePool.IsAccountActive(id) || filesNodeInFlightProxies.ContainsKey(id))
                .Distinct()
                .ToList();
        }
        if (activeIds.Count == 0) return;
        await Task.WhenAll(activeIds.Select(id => RestartOrStopFilesNodeForProxyOrAccountChangeAsync(id, deleted: false)));
    }

    private void TryAutoConnectFilesNodeIfReady(long accountId)
    {
        if (closing || !localFilesConfig.AutoConnect || accountId <= 0) return;
        var acct = store.FindById(accountId);
        if (acct == null || (acct.ForceProxy && string.IsNullOrWhiteSpace((acct.Proxy ?? "").Trim())))
            return;
        lock (filesNodeGate)
        {
            if (deletingFilesNodeAccounts.Contains(accountId) || manuallyStoppedFilesNodeAccounts.Contains(accountId)) return;
            var st = museFilesNodePool.GetState(accountId);
            if (st is MuseNodeConnectionState.Registered or MuseNodeConnectionState.Connecting
                or MuseNodeConnectionState.Reconnecting or MuseNodeConnectionState.Unpaired)
                return;
            if (!autoConnectFilesNodeBusySet.Add(accountId)) return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var creds = jarvisStore.Load(accountId);
                if (!creds.HasNativeNoise) return;
                await Dispatcher.InvokeAsync(async () =>
                {
                    if (closing || !localFilesConfig.AutoConnect) return;
                    bool canRun;
                    lock (filesNodeGate)
                    {
                        canRun = !deletingFilesNodeAccounts.Contains(accountId)
                            && !manuallyStoppedFilesNodeAccounts.Contains(accountId)
                            && museFilesNodePool.GetState(accountId) is MuseNodeConnectionState.Stopped or MuseNodeConnectionState.Failed;
                    }
                    if (canRun)
                        await ConnectLocalFilesNodeForAccountAsync(accountId, isManual: false);
                }).Task.Unwrap().ConfigureAwait(false);
            }
            catch { }
            finally
            {
                lock (filesNodeGate) autoConnectFilesNodeBusySet.Remove(accountId);
            }
        });
    }

    private async Task<LocalFileApprovalDecision> HandleLocalFileApprovalAsync(LocalFileApprovalRequest req, CancellationToken ct)
    {
        if (closing) return LocalFileApprovalDecision.Deny;
        var winTcs = new TaskCompletionSource<LocalFilesNodeWindow?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (closing)
            {
                winTcs.TrySetResult(null);
                return;
            }
            OpenLocalFilesNodeWindow();
            winTcs.TrySetResult(localFilesNodeWindow);
        });
        var win = await winTcs.Task.WaitAsync(ct).ConfigureAwait(false);
        if (win == null) return LocalFileApprovalDecision.Deny;
        return await win.EnqueueApprovalAsync(req, ct).ConfigureAwait(false);
    }

    private void OnRailLocalBrowserClick(object sender, RoutedEventArgs e) => ToggleBrowserCompanionBar();

    private void OpenLocalBrowserCompanionWindow()
    {
        if (closing) return;
        if (localBrowserWindow != null)
        {
            try
            {
                if (localBrowserWindow.WindowState == WindowState.Minimized)
                    localBrowserWindow.WindowState = WindowState.Normal;
                localBrowserWindow.SyncActiveAccountHeader();
                localBrowserWindow.Activate();
                return;
            }
            catch
            {
                localBrowserWindow = null;
            }
        }

        var bridge = new LocalBrowserWindow.HostBridge
        {
            Companion = browserCompanion,
            GetCurrentAccount = () => store.FindById(store.GetCurrentId()),
            FindAccountById = id => store.FindById(id),
            GetActiveWebHost = GetActiveMuseWebHost,
            GetAcceptedNativeBrowserToolCount = id => browserCompanion.IsBrowserEndpointReadyForAccount(id) ? 1 : 0,
            SyncObserverToActiveHostAsync = SyncBrowserObserverToActiveHostAsync,
            ResetFallbackStepCounter = ResetFallbackStepCounter,
            EmergencyTakeover = TriggerBrowserEmergencyTakeover,
            ShowCompanionBar = () => ToggleBrowserCompanionBar(forceVisible: true),
            Toast = Toast,
        };
        var win = new LocalBrowserWindow(bridge, palette) { Owner = this };
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(localBrowserWindow, win))
                localBrowserWindow = null;
        };
        localBrowserWindow = win;
        win.SyncActiveAccountHeader();
        win.Show();
    }

    private void OnHostLocalBrowserEvent(AccountWebHost host, string rawJson)
    {
        if (closing || string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var fn = root.TryGetProperty("fn", out var fnEl) && fnEl.ValueKind == JsonValueKind.String
                ? (fnEl.GetString() ?? "") : "";
            if (fn == "actionProposal" && root.TryGetProperty("json", out var jEl) && jEl.ValueKind == JsonValueKind.String)
            {
                HandleFallbackMuseActionProposal(host.AccountId, jEl.GetString() ?? "");
            }
        }
        catch { }
    }

    /// <summary>同步安卓长按左侧账号头像打开工具箱手势（同时完整保留短按切号与右键菜单）。</summary>
    private void AttachRailAvatarLongPress(FrameworkElement target, Account account)
    {
        target.MouseLeftButtonDown += (_, _) =>
        {
            railLongPressTriggered = false;
            railLongPressAccountId = account.Id;
            railLongPressTimer ??= CreateRailLongPressTimer();
            railLongPressTimer.Stop();
            railLongPressTimer.Start();
        };
        target.MouseLeave += (_, _) => CancelRailLongPress();
    }

    private DispatcherTimer CreateRailLongPressTimer()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            var id = railLongPressAccountId;
            railLongPressAccountId = -1;
            if (closing || id <= 0) return;
            var acct = store.FindById(id);
            if (acct == null) return;
            railLongPressTriggered = true;
            OpenAccountToolbox(acct);
        };
        return t;
    }

    private bool ConsumeRailLongPressIfTriggered()
    {
        CancelRailLongPress();
        if (!railLongPressTriggered) return false;
        railLongPressTriggered = false;
        return true;
    }

    private void CancelRailLongPress()
    {
        railLongPressTimer?.Stop();
        railLongPressAccountId = -1;
    }

    private static string GuessUploadMime(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".pdf" => "application/pdf",
            ".txt" or ".md" or ".log" => "text/plain",
            ".json" => "application/json",
            ".zip" => "application/zip",
            _ => "application/octet-stream",
        };
    }
}
