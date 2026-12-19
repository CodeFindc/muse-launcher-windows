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
    private LocalFilesNodeConfig localFilesConfig = new();
    private MuseFilesNodeClient museFilesNode = null!;
    private long activeFilesNodeAccountId = -1;
    private long inFlightFilesNodeAccountId = -1;
    private long filesNodeConnectEpoch;
    private long manuallyStoppedFilesNodeAccountId = -1;
    private int autoConnectFilesNodeBusy;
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
        var policy = new LocalFilesPolicy(
            () => localFilesConfig,
            extraProtectedDirs: new[] { appDir });
        museFilesNode = new MuseFilesNodeClient(() => localFilesConfig, new LocalFilesCommandEngine(policy))
        {
            ApprovalHandler = HandleLocalFileApprovalAsync,
        };
    }

    private void StopLocalFilesNodeOnClose()
    {
        Interlocked.Increment(ref filesNodeConnectEpoch);
        activeFilesNodeAccountId = -1;
        Interlocked.Exchange(ref inFlightFilesNodeAccountId, -1);
        var node = museFilesNode;
        if (node != null)
            _ = Task.Run(async () => { try { await node.StopAsync().ConfigureAwait(false); } catch { } });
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
            GetConfig = () => localFilesConfig,
            SaveConfig = cfg =>
            {
                localFilesConfig = cfg;
                try { LocalFilesConfigStore.Save(cfg); } catch { }
            },
            ConnectCurrentAccountAsync = () => ConnectLocalFilesNodeForCurrentAccountAsync(isManual: true),
            DisconnectAsync = async () =>
            {
                Interlocked.Increment(ref filesNodeConnectEpoch);
                manuallyStoppedFilesNodeAccountId = store.GetCurrentId();
                activeFilesNodeAccountId = -1;
                Interlocked.Exchange(ref inFlightFilesNodeAccountId, -1);
                await museFilesNode.StopAsync();
            },
            Toast = Toast,
        };
        var win = new LocalFilesNodeWindow(museFilesNode, bridge, palette) { Owner = this };
        win.Closed += (_, _) =>
        {
            if (ReferenceEquals(localFilesNodeWindow, win))
                localFilesNodeWindow = null;
        };
        localFilesNodeWindow = win;
        win.SyncActiveAccountHeader();
        win.Show();
    }

    private async Task ConnectLocalFilesNodeForCurrentAccountAsync(bool isManual = false)
    {
        if (closing) return;
        var acct = store.FindById(store.GetCurrentId());
        if (acct == null)
        {
            if (isManual) Toast("请先选择一个账号");
            return;
        }
        if (isManual) manuallyStoppedFilesNodeAccountId = -1;

        var targetAccountId = acct.Id;
        var myEpoch = Interlocked.Increment(ref filesNodeConnectEpoch);
        Interlocked.Exchange(ref inFlightFilesNodeAccountId, targetAccountId);
        try
        {
            var (ep, blockReason) = await BuildFilesNodeEndpointAsync(targetAccountId);
            // 异步加载凭据返回后强验建连代数、窗口关闭状态、当前活跃账号与手动断开标记，杜绝代理变更/切号/并发建连乱序覆盖
            if (Volatile.Read(ref filesNodeConnectEpoch) != myEpoch
                || closing
                || store.GetCurrentId() != targetAccountId
                || manuallyStoppedFilesNodeAccountId == targetAccountId)
                return;

            if (ep == null)
            {
                var latestAcct = store.FindById(targetAccountId);
                if (latestAcct != null && latestAcct.ForceProxy && string.IsNullOrWhiteSpace((latestAcct.Proxy ?? "").Trim()))
                {
                    activeFilesNodeAccountId = -1;
                    await museFilesNode.StopAsync();
                }
                if (isManual && !string.IsNullOrWhiteSpace(blockReason))
                    Toast(blockReason);
                return;
            }

            // 最后一次核验当前账号代理未在异步读取期间漂移（Fail-Closed）
            var checkAcct = store.FindById(targetAccountId);
            if (checkAcct == null
                || (checkAcct.ForceProxy && string.IsNullOrWhiteSpace((checkAcct.Proxy ?? "").Trim()))
                || !string.Equals((checkAcct.Proxy ?? "").Trim(), ep.RawProxy, StringComparison.Ordinal))
                return;

            activeFilesNodeAccountId = targetAccountId;
            // 重连时动态刷新最新 VM JWT、NotaryToken 与代理策略（防止短命 JWT 过期或切代理后重连死循环）
            await museFilesNode.StartAsync(ep, async _ =>
            {
                if (closing || Volatile.Read(ref filesNodeConnectEpoch) != myEpoch || store.GetCurrentId() != targetAccountId)
                    return null;
                var (refreshed, _) = await BuildFilesNodeEndpointAsync(targetAccountId).ConfigureAwait(false);
                return refreshed;
            });
        }
        finally
        {
            if (Volatile.Read(ref filesNodeConnectEpoch) == myEpoch)
                Interlocked.Exchange(ref inFlightFilesNodeAccountId, -1);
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
        var clientId = LocalFilesConfigStore.GetOrCreateClientId(localFilesConfig, acct.Id);
        var vmId = !string.IsNullOrWhiteSpace(creds.VmId)
            ? creds.VmId
            : (creds.VmHost.Contains('.') ? creds.VmHost[..creds.VmHost.IndexOf('.')] : "");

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
            lang);
        return (ep, null);
    }

    private async Task RestartOrStopFilesNodeForProxyOrAccountChangeAsync(long? affectedAccountId, bool deleted = false)
    {
        var activeId = activeFilesNodeAccountId;
        var inFlightId = Volatile.Read(ref inFlightFilesNodeAccountId);
        var currentId = store.GetCurrentId();
        var affectsRunningOrPending = !affectedAccountId.HasValue
            || activeId == affectedAccountId.Value
            || inFlightId == affectedAccountId.Value
            || currentId == affectedAccountId.Value;
        if (!affectsRunningOrPending) return;

        // 无论是否已建立连接，均先递增建连代数，立即作废正在 await BuildFilesNodeEndpointAsync 中的旧代理建连
        Interlocked.Increment(ref filesNodeConnectEpoch);
        Interlocked.Exchange(ref inFlightFilesNodeAccountId, -1);

        var targetId = activeId > 0 ? activeId : inFlightId;
        if (targetId <= 0) return;

        activeFilesNodeAccountId = -1;
        try { await museFilesNode.StopAsync(); } catch { }
        if (deleted || closing) return;

        // 代理或订阅更新后立即用最新代理配置重建文件节点（若账号新配置触发 ForceProxy 阻断则保持停止）
        if (store.GetCurrentId() == targetId && manuallyStoppedFilesNodeAccountId != targetId)
        {
            await ConnectLocalFilesNodeForCurrentAccountAsync(isManual: false);
        }
    }

    private void OnActiveAccountChangedForFilesNode(long newAccountId)
    {
        localFilesNodeWindow?.SyncActiveAccountHeader();
        if (manuallyStoppedFilesNodeAccountId > 0 && manuallyStoppedFilesNodeAccountId != newAccountId)
            manuallyStoppedFilesNodeAccountId = -1;

        var inFlightId = Volatile.Read(ref inFlightFilesNodeAccountId);
        if ((activeFilesNodeAccountId > 0 && activeFilesNodeAccountId != newAccountId)
            || (inFlightId > 0 && inFlightId != newAccountId))
        {
            Interlocked.Increment(ref filesNodeConnectEpoch);
            activeFilesNodeAccountId = -1;
            Interlocked.Exchange(ref inFlightFilesNodeAccountId, -1);
            _ = Task.Run(async () =>
            {
                try { await museFilesNode.StopAsync().ConfigureAwait(false); } catch { }
                if (localFilesConfig.AutoConnect)
                    TryAutoConnectFilesNodeIfReady(newAccountId);
            });
        }
        else if (localFilesConfig.AutoConnect && museFilesNode.State == MuseNodeConnectionState.Stopped)
        {
            _ = Task.Run(() => TryAutoConnectFilesNodeIfReady(newAccountId));
        }
    }

    private void TryAutoConnectFilesNodeIfReady(long accountId)
    {
        if (closing || !localFilesConfig.AutoConnect) return;
        if (accountId != store.GetCurrentId()) return;
        if (manuallyStoppedFilesNodeAccountId == accountId) return;
        var st = museFilesNode.State;
        if (st is MuseNodeConnectionState.Registered or MuseNodeConnectionState.Connecting
            or MuseNodeConnectionState.Reconnecting or MuseNodeConnectionState.Unpaired)
            return;
        if (Interlocked.CompareExchange(ref autoConnectFilesNodeBusy, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var creds = jarvisStore.Load(accountId);
                if (!creds.HasNativeNoise) return;
                await Dispatcher.InvokeAsync(async () =>
                {
                    if (!closing && store.GetCurrentId() == accountId
                        && localFilesConfig.AutoConnect
                        && manuallyStoppedFilesNodeAccountId != accountId
                        && museFilesNode.State is MuseNodeConnectionState.Stopped or MuseNodeConnectionState.Failed)
                    {
                        await ConnectLocalFilesNodeForCurrentAccountAsync(isManual: false);
                    }
                }).Task.Unwrap().ConfigureAwait(false);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref autoConnectFilesNodeBusy, 0);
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

    private void OnRailLocalBrowserClick(object sender, RoutedEventArgs e) => OpenLocalBrowserCompanion();

    private void OpenLocalBrowserCompanion()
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
            GetCurrentAccount = () => store.FindById(store.GetCurrentId()),
            GetActiveWebHost = () =>
            {
                var cur = store.GetCurrentId();
                return cur > 0 && sessions.Snapshot().TryGetValue(cur, out var h) && !h.IsDisposed ? h : null;
            },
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
        if (closing || localBrowserWindow == null || string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var fn = root.TryGetProperty("fn", out var fnEl) && fnEl.ValueKind == JsonValueKind.String
                ? (fnEl.GetString() ?? "") : "";
            if (fn == "actionProposal" && root.TryGetProperty("json", out var jEl) && jEl.ValueKind == JsonValueKind.String)
            {
                localBrowserWindow.HandleMuseActionProposal(host.AccountId, jEl.GetString() ?? "");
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
