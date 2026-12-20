using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuseLauncher.Core;

/// <summary>
/// 跨窗口常驻的本地外部浏览器伴侣控制器（生命周期绑定主窗口而非弹窗，严格按 AccountId 隔离）：
/// - 统一托管 LocalBrowserCdpSession、共享标签页白名单、审批策略与 5 分钟任务授权；
/// - 实现 IMuseBrowserCommandBridge，自动将当前账号已共享的外部浏览器标签能力同步注册到 Muse Noise XX 节点；
/// - 关闭高级管理窗口（LocalBrowserWindow）时绝不断开已连接的浏览器与共享标签；
/// - 同时驱动主窗口顶部的「旁聊 + 共享标签」伴侣条与高级管理窗口，实现双视图实时同步。
/// </summary>
public sealed class LocalBrowserCompanionService : IMuseBrowserCommandBridge, IBrowserEndpointHost, IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan BrowserTaskGrantDuration = TimeSpan.FromMinutes(5);

    private readonly object stateLock = new();
    private readonly List<CdpTabTarget> currentTabs = new();
    private readonly SemaphoreSlim connectGate = new(1, 1);

    private long sessionEpoch;
    private long connectedAccountId = -1;
    private string connectedAccountName = "";
    private int currentPort;
    private string connectedBrowserVersion = "";
    private BrowserApprovalMode approvalMode = BrowserApprovalMode.ConfirmWrites;
    private bool endpointFullControl = true;
    private bool agentLoopEnabled;
    private DateTimeOffset taskGrantUntilUtc = DateTimeOffset.MinValue;
    private string lastStatusMessage = "未连接本地浏览器";
    private int disposed;

    public LocalBrowserCdpSession Cdp { get; } = new();
    public BrowserEndpointV1Engine EndpointEngine { get; }
    public BrowserEndpointNodeClient EndpointNode { get; }

    public bool IsDisposed => Volatile.Read(ref disposed) != 0;
    public long SessionEpoch => Volatile.Read(ref sessionEpoch);
    public long ConnectedAccountId { get { lock (stateLock) return connectedAccountId; } }
    public string ConnectedAccountName { get { lock (stateLock) return connectedAccountName; } }
    string IBrowserEndpointHost.AccountName => ConnectedAccountName;
    public int CurrentPort { get { lock (stateLock) return currentPort; } }
    public string BrowserVersion { get { lock (stateLock) return connectedBrowserVersion; } }
    public string LastStatusMessage { get { lock (stateLock) return lastStatusMessage; } }
    public bool IsConnected => !IsDisposed && CurrentPort > 0 && ConnectedAccountId > 0 && Cdp.IsConnected;
    public bool HasAnyConnectedEndpoint => !IsDisposed && CurrentPort > 0 && ConnectedAccountId > 0;
    public bool IsPausedByUser => Cdp.IsPausedByUser;
    public MuseNodeConnectionState BrowserEndpointState => EndpointNode.State;
    public string BrowserEndpointStatus => EndpointNode.StatusMessage;

    public bool IsBrowserEndpointReadyForAccount(long accountId)
        => !IsDisposed
           && accountId > 0
           && ConnectedAccountId == accountId
           && CurrentPort > 0
           && EndpointNode.IsBrowserEndpointReady
           && EndpointNode.ActiveAccountId == accountId;

    public BrowserApprovalMode ApprovalMode
    {
        get { lock (stateLock) return approvalMode; }
        set
        {
            lock (stateLock) approvalMode = value;
            NotifyStateChanged();
        }
    }

    /// <summary>官方 browser.endpoint.v1 自主完全控制模式（默认开启，对标官方 Chrome 扩展 Use this browser；Esc 接管、SSRF、VM 黑名单与密码脱敏仍强制生效）。</summary>
    public bool EndpointFullControl
    {
        get { lock (stateLock) return endpointFullControl; }
        set
        {
            lock (stateLock) endpointFullControl = value;
            NotifyStateChanged();
        }
    }

    public bool AgentLoopEnabled
    {
        get { lock (stateLock) return agentLoopEnabled; }
        set
        {
            lock (stateLock) agentLoopEnabled = value;
            NotifyStateChanged();
        }
    }

    public bool IsTaskGrantActive
    {
        get { lock (stateLock) return DateTimeOffset.UtcNow < taskGrantUntilUtc; }
    }

    public Func<BrowserBridgeApprovalRequest, CancellationToken, Task<BrowserBridgeApprovalDecision>>? ApprovalHandler { get; set; }
    public Func<long, Task>? SharedCapabilitiesChangedAsync { get; set; }

    public event Action? StateChanged;
    public event Action? TabsChanged;
    public event Action<BrowserActivityLogEntry>? ActivityLogged;
    public event Action? TaskGrantChanged;

    public LocalBrowserCompanionService()
    {
        EndpointEngine = new BrowserEndpointV1Engine(this);
        EndpointNode = new BrowserEndpointNodeClient(EndpointEngine);
        EndpointNode.StateChanged += (_, _) => NotifyStateChanged();
        Cdp.ActivityLogged += entry => ActivityLogged?.Invoke(entry);
    }

    public IReadOnlyList<CdpTabTarget> GetTabsSnapshot()
    {
        lock (stateLock) return currentTabs.ToArray();
    }

    public IReadOnlyList<SharedBrowserTabSummary> GetSharedTabsSnapshot()
    {
        var authorizedIds = new HashSet<string>(Cdp.GetAuthorizedTabIds(), StringComparer.Ordinal);
        if (authorizedIds.Count == 0) return Array.Empty<SharedBrowserTabSummary>();
        var activeId = Cdp.ActiveTabId;

        List<CdpTabTarget> tabs;
        lock (stateLock) tabs = currentTabs.ToList();

        var result = new List<SharedBrowserTabSummary>();
        foreach (var t in tabs)
        {
            if (!authorizedIds.Contains(t.Id)) continue;
            result.Add(new SharedBrowserTabSummary(
                t.Id,
                LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(t.Title, 120),
                t.Url,
                string.Equals(t.Id, activeId, StringComparison.Ordinal)));
        }
        // 若刚附着了标签页但 currentTabs 尚未包含，兜底补入当前活跃已授权标签
        if (!string.IsNullOrEmpty(activeId) && authorizedIds.Contains(activeId)
            && !result.Any(x => string.Equals(x.TabId, activeId, StringComparison.Ordinal)))
        {
            result.Insert(0, new SharedBrowserTabSummary(
                activeId,
                LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(Cdp.ActiveTabTitle, 120),
                Cdp.ActiveTabUrl,
                true));
        }
        return result;
    }

    public void GrantTaskApproval(string? command = null)
    {
        if (string.Equals(command, "browser.close", StringComparison.OrdinalIgnoreCase)) return;
        lock (stateLock) taskGrantUntilUtc = DateTimeOffset.UtcNow + BrowserTaskGrantDuration;
        TaskGrantChanged?.Invoke();
        NotifyStateChanged();
    }

    public void RevokeTaskGrant()
    {
        bool had;
        lock (stateLock)
        {
            had = DateTimeOffset.UtcNow < taskGrantUntilUtc;
            taskGrantUntilUtc = DateTimeOffset.MinValue;
        }
        if (had)
        {
            TaskGrantChanged?.Invoke();
            NotifyStateChanged();
        }
    }

    public void PauseForUserTakeover(string? statusMessage = null)
    {
        Cdp.PauseForUserTakeover();
        RevokeTaskGrant();
        if (!string.IsNullOrWhiteSpace(statusMessage))
        {
            lock (stateLock) lastStatusMessage = statusMessage;
        }
        NotifyStateChanged();
    }

    public void ResumeAgentControl(string? statusMessage = null)
    {
        Cdp.ResumeAgentControl();
        if (!string.IsNullOrWhiteSpace(statusMessage))
        {
            lock (stateLock) lastStatusMessage = statusMessage;
        }
        NotifyStateChanged();
    }

    /// <summary>绑定外部浏览器调试端点到指定账号，强制清理任何残留跨账号授权标签与旧 WebSocket。</summary>
    public async Task ConnectEndpointAsync(
        long accountId,
        CdpBrowserEndpoint ep,
        bool autoAttachFirstTab,
        bool autoAuthorizeFirstTab,
        CancellationToken ct = default,
        bool onlyIfDisconnected = false,
        string? accountName = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(ep);
        if (accountId <= 0) throw new ArgumentOutOfRangeException(nameof(accountId));

        long prevAccountId;
        long myEpoch;
        await connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (onlyIfDisconnected && HasAnyConnectedEndpoint)
                return;
            myEpoch = Interlocked.Increment(ref sessionEpoch);
            lock (stateLock) prevAccountId = connectedAccountId;

            if (CurrentPort != ep.Port || prevAccountId != accountId || Cdp.IsConnected || Cdp.GetAuthorizedTabIds().Count > 0)
            {
                if (prevAccountId > 0 && prevAccountId != accountId)
                {
                    try { await EndpointNode.StopAsync(resetEngine: true).ConfigureAwait(false); } catch { }
                }
                else
                {
                    EndpointEngine.ResetState();
                }
                foreach (var tid in Cdp.GetAuthorizedTabIds())
                    Cdp.RevokeTab(tid);
                RevokeTaskGrant();
                await Cdp.DisconnectWebSocketAsync().ConfigureAwait(false);
            }

            lock (stateLock)
            {
                currentPort = ep.Port;
                connectedAccountId = accountId;
                connectedAccountName = accountName ?? "";
                connectedBrowserVersion = string.IsNullOrWhiteSpace(ep.BrowserVersion) ? "Chromium" : ep.BrowserVersion;
                lastStatusMessage = $"已连接 {connectedBrowserVersion} (:{ep.Port})";
            }
        }
        finally
        {
            connectGate.Release();
        }

        if (prevAccountId > 0 && prevAccountId != accountId)
            TriggerSharedCapabilitiesSync(prevAccountId);

        await RefreshTabsAsync(accountId, autoAttachFirstTab, autoAuthorizeFirstTab, myEpoch, ct).ConfigureAwait(false);
        if (SessionEpoch == myEpoch)
            TriggerSharedCapabilitiesSync(accountId);
    }

    public async Task<IReadOnlyList<CdpTabTarget>> RefreshTabsAsync(
        long expectedAccountId,
        bool autoAttachFirstTab = false,
        bool autoAuthorizeFirstTab = false,
        long? expectedEpoch = null,
        CancellationToken ct = default)
    {
        if (IsDisposed) return Array.Empty<CdpTabTarget>();
        var myEpoch = expectedEpoch ?? SessionEpoch;
        int myPort;
        long myAcctId;
        string myBrowserVer;
        lock (stateLock)
        {
            myPort = currentPort;
            myAcctId = connectedAccountId;
            myBrowserVer = connectedBrowserVersion;
        }
        if (myPort <= 0 || myAcctId <= 0 || myAcctId != expectedAccountId)
            return Array.Empty<CdpTabTarget>();

        var tabs = await LocalBrowserCatalog.ListPageTabsAsync(myPort, ct).ConfigureAwait(false);
        if (IsDisposed || SessionEpoch != myEpoch || ConnectedAccountId != myAcctId || CurrentPort != myPort)
            return Array.Empty<CdpTabTarget>();

        // 清理已关闭标签页的孤立授权 ID 与失效任务目标
        var liveIds = new HashSet<string>(tabs.Select(t => t.Id), StringComparer.Ordinal);
        EndpointEngine.PruneClosedTabs(liveIds);
        var prunedAny = false;
        foreach (var authId in Cdp.GetAuthorizedTabIds())
        {
            if (!liveIds.Contains(authId))
            {
                Cdp.RevokeTab(authId);
                prunedAny = true;
            }
        }

        lock (stateLock)
        {
            currentTabs.Clear();
            currentTabs.AddRange(tabs);
        }

        var attachedNow = false;
        if (autoAttachFirstTab && tabs.Count > 0 && !Cdp.IsConnected)
        {
            var preferred = tabs.FirstOrDefault(t => LocalBrowserAgentProtocol.ValidateNavigationUrl(t.Url) != null);
            if (preferred != null)
            {
                await Cdp.AttachToTabAsync(myPort, preferred, myBrowserVer, autoAuthorize: autoAuthorizeFirstTab, ct).ConfigureAwait(false);
                if (IsDisposed || SessionEpoch != myEpoch || ConnectedAccountId != myAcctId)
                {
                    Cdp.RevokeTab(preferred.Id);
                    _ = Cdp.DisconnectWebSocketAsync();
                    return Array.Empty<CdpTabTarget>();
                }
                attachedNow = true;
            }
        }

        if (prunedAny || (attachedNow && autoAuthorizeFirstTab))
            TriggerSharedCapabilitiesSync(myAcctId);

        NotifyTabsChanged();
        NotifyStateChanged();
        return tabs;
    }

    /// <summary>一键「共享此标签给 Muse」：安全校验公网 URL、授权并附着该标签、同步热推原生 browser.* 能力至 VM。</summary>
    public async Task ShareTabAsync(long accountId, CdpTabTarget tab, bool activateInBrowser = true, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentNullException.ThrowIfNull(tab);
        var myEpoch = SessionEpoch;
        int myPort;
        string myVer;
        lock (stateLock)
        {
            if (connectedAccountId != accountId || currentPort <= 0)
                throw new InvalidOperationException("请先为当前账号连接或启动本地浏览器");
            myPort = currentPort;
            myVer = connectedBrowserVersion;
        }

        await Cdp.AttachToTabAsync(myPort, tab, myVer, autoAuthorize: true, ct).ConfigureAwait(false);
        if (IsDisposed || SessionEpoch != myEpoch || ConnectedAccountId != accountId)
        {
            Cdp.RevokeTab(tab.Id);
            _ = Cdp.DisconnectWebSocketAsync();
            return;
        }

        if (activateInBrowser)
        {
            try { await LocalBrowserCatalog.ActivateTabAsync(myPort, tab.Id, ct).ConfigureAwait(false); }
            catch { }
        }
        EndpointEngine.QueueUserSharedTab(tab.Id);

        lock (stateLock)
            lastStatusMessage = $"已共享标签：{LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(tab.Title, 60)}";

        NotifyTabsChanged();
        NotifyStateChanged();
        TriggerSharedCapabilitiesSync(accountId);
    }

    /// <summary>取消共享指定标签：立刻撤回授权，若当前正在控制该标签则切到下一个已共享标签或断开 WS，并热推最新能力。</summary>
    public async Task UnshareTabAsync(long accountId, string tabId, CancellationToken ct = default)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(tabId)) return;
        var myEpoch = SessionEpoch;
        int myPort;
        string myVer;
        lock (stateLock)
        {
            if (connectedAccountId != accountId || currentPort <= 0) return;
            myPort = currentPort;
            myVer = connectedBrowserVersion;
        }

        Cdp.RevokeTab(tabId);
        EndpointEngine.RemoveUserSharedTab(tabId);
        if (string.Equals(Cdp.ActiveTabId, tabId, StringComparison.Ordinal))
        {
            var remainingIds = new HashSet<string>(Cdp.GetAuthorizedTabIds(), StringComparer.Ordinal);
            CdpTabTarget? fallback;
            lock (stateLock)
                fallback = currentTabs.FirstOrDefault(t => remainingIds.Contains(t.Id));

            if (fallback != null)
            {
                try
                {
                    await Cdp.AttachToTabAsync(myPort, fallback, myVer, autoAuthorize: false, ct).ConfigureAwait(false);
                }
                catch
                {
                    await Cdp.DisconnectWebSocketAsync().ConfigureAwait(false);
                }
            }
            else
            {
                await Cdp.DisconnectWebSocketAsync().ConfigureAwait(false);
            }
        }

        if (SessionEpoch == myEpoch && ConnectedAccountId == accountId)
        {
            lock (stateLock)
                lastStatusMessage = Cdp.GetAuthorizedTabIds().Count > 0
                    ? $"已取消共享标签，剩余 {Cdp.GetAuthorizedTabIds().Count} 个共享标签"
                    : "已取消所有共享标签（Muse 当前无法操作本地浏览器）";
            NotifyTabsChanged();
            NotifyStateChanged();
            TriggerSharedCapabilitiesSync(accountId);
        }
    }

    /// <summary>仅切换授权勾选状态（用于管理窗口复选框），开启时强制校验公网 http(s) URL，拒绝受限/内网标签页并同步热推能力。</summary>
    public bool SetTabAuthorized(long accountId, string tabId, bool authorized)
    {
        if (IsDisposed || ConnectedAccountId != accountId || string.IsNullOrWhiteSpace(tabId)) return false;
        if (authorized)
        {
            CdpTabTarget? tab;
            lock (stateLock)
                tab = currentTabs.FirstOrDefault(t => string.Equals(t.Id, tabId, StringComparison.Ordinal));
            if (tab == null || LocalBrowserAgentProtocol.ValidateNavigationUrl(tab.Url) == null)
                return false;
            Cdp.AuthorizeTab(tabId);
            EndpointEngine.QueueUserSharedTab(tabId);
        }
        else
        {
            Cdp.RevokeTab(tabId);
            EndpointEngine.RemoveUserSharedTab(tabId);
        }
        NotifyTabsChanged();
        NotifyStateChanged();
        TriggerSharedCapabilitiesSync(accountId);
        return true;
    }

    public async Task<CdpTabTarget?> CreateAndShareTabAsync(long accountId, string url = "https://www.google.com/", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var myEpoch = SessionEpoch;
        int myPort;
        lock (stateLock)
        {
            if (connectedAccountId != accountId || currentPort <= 0)
                throw new InvalidOperationException("请先为当前账号连接或启动本地浏览器");
            myPort = currentPort;
        }
        var created = await LocalBrowserCatalog.CreateTabAsync(myPort, url, ct).ConfigureAwait(false);
        if (created == null || IsDisposed || SessionEpoch != myEpoch || ConnectedAccountId != accountId)
            return null;
        await ShareTabAsync(accountId, created, activateInBrowser: true, ct).ConfigureAwait(false);
        await RefreshTabsAsync(accountId, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, myEpoch, ct).ConfigureAwait(false);
        return created;
    }

    public async Task CloseTabAsync(long accountId, string tabId, CancellationToken ct = default)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(tabId)) return;
        var myEpoch = SessionEpoch;
        int myPort;
        lock (stateLock)
        {
            if (connectedAccountId != accountId || currentPort <= 0) return;
            myPort = currentPort;
        }
        if (string.Equals(Cdp.ActiveTabId, tabId, StringComparison.Ordinal))
            await Cdp.DisconnectWebSocketAsync().ConfigureAwait(false);
        Cdp.RevokeTab(tabId);
        EndpointEngine.RemoveUserSharedTab(tabId);
        await LocalBrowserCatalog.CloseTabAsync(myPort, tabId, ct).ConfigureAwait(false);
        if (SessionEpoch == myEpoch && ConnectedAccountId == accountId)
        {
            await RefreshTabsAsync(accountId, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, myEpoch, ct).ConfigureAwait(false);
            TriggerSharedCapabilitiesSync(accountId);
        }
    }

    /// <summary>在外部浏览器中直接切到并显示指定标签页。</summary>
    public async Task<bool> FocusTabInBrowserAsync(long accountId, string tabId, CancellationToken ct = default)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(tabId)) return false;
        int myPort;
        lock (stateLock)
        {
            if (connectedAccountId != accountId || currentPort <= 0) return false;
            myPort = currentPort;
        }
        return await LocalBrowserCatalog.ActivateTabAsync(myPort, tabId, ct).ConfigureAwait(false);
    }

    /// <summary>切号、账号失效或用户显式断开时，彻底清空当前账号的浏览器绑定与共享标签并同步断开 browser.endpoint.v1 节点。</summary>
    public async Task ResetSessionAsync(string reason, bool clearAuditLog = true)
    {
        long prevAccountId;
        Interlocked.Increment(ref sessionEpoch);
        lock (stateLock)
        {
            prevAccountId = connectedAccountId;
            connectedAccountId = -1;
            connectedAccountName = "";
            currentPort = 0;
            connectedBrowserVersion = "";
            agentLoopEnabled = false;
            currentTabs.Clear();
            lastStatusMessage = string.IsNullOrWhiteSpace(reason) ? "已断开本地浏览器连接" : reason;
        }
        RevokeTaskGrant();
        try { await EndpointNode.StopAsync(resetEngine: true).ConfigureAwait(false); } catch { }
        foreach (var tid in Cdp.GetAuthorizedTabIds())
            Cdp.RevokeTab(tid);
        if (clearAuditLog)
            Cdp.ClearActivityLog();
        try { await Cdp.DisconnectWebSocketAsync().ConfigureAwait(false); } catch { }

        NotifyTabsChanged();
        NotifyStateChanged();
        if (prevAccountId > 0)
            TriggerSharedCapabilitiesSync(prevAccountId);
    }

    // ------------------- IBrowserEndpointHost 实现（驱动官方 browser.endpoint.v1） ------------------- //

    async Task<IReadOnlyList<CdpTabTarget>> IBrowserEndpointHost.ListLiveTabsAsync(CancellationToken ct)
    {
        var port = CurrentPort;
        if (IsDisposed || port <= 0) return Array.Empty<CdpTabTarget>();
        var tabs = await LocalBrowserCatalog.ListPageTabsAsync(port, ct).ConfigureAwait(false);
        if (!IsDisposed && CurrentPort == port)
        {
            var liveIds = new HashSet<string>(tabs.Select(t => t.Id), StringComparer.Ordinal);
            EndpointEngine.PruneClosedTabs(liveIds);
            lock (stateLock)
            {
                currentTabs.Clear();
                currentTabs.AddRange(tabs);
            }
            NotifyTabsChanged();
        }
        return tabs;
    }

    IReadOnlyList<string> IBrowserEndpointHost.GetSharedTabIds()
        => Cdp.GetAuthorizedTabIds();

    string? IBrowserEndpointHost.GetPreferredSharedTabId()
    {
        var active = Cdp.ActiveTabId;
        if (!string.IsNullOrEmpty(active) && Cdp.IsTabAuthorized(active))
            return active;
        return Cdp.GetAuthorizedTabIds().FirstOrDefault();
    }

    async Task<CdpTabTarget?> IBrowserEndpointHost.CreateBlankTabAsync(bool background, CancellationToken ct)
    {
        var myEpoch = SessionEpoch;
        var port = CurrentPort;
        if (IsDisposed || port <= 0) return null;
        var created = await LocalBrowserCatalog.CreateTabAsync(port, "about:blank", ct).ConfigureAwait(false);
        if (created == null || IsDisposed || SessionEpoch != myEpoch || CurrentPort != port)
            return null;
        Cdp.AuthorizeTab(created.Id);
        if (!background)
        {
            try { await LocalBrowserCatalog.ActivateTabAsync(port, created.Id, ct).ConfigureAwait(false); } catch { }
        }
        _ = Task.Run(async () =>
        {
            try { await RefreshTabsAsync(ConnectedAccountId, false, false, myEpoch, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }, CancellationToken.None);
        return created;
    }

    async Task<bool> IBrowserEndpointHost.CloseTabAsync(string cdpTabId, CancellationToken ct)
    {
        var port = CurrentPort;
        if (IsDisposed || port <= 0 || string.IsNullOrWhiteSpace(cdpTabId)) return false;
        if (string.Equals(Cdp.ActiveTabId, cdpTabId, StringComparison.Ordinal))
            await Cdp.DisconnectWebSocketAsync().ConfigureAwait(false);
        Cdp.RevokeTab(cdpTabId);
        var closed = await LocalBrowserCatalog.CloseTabAsync(port, cdpTabId, ct).ConfigureAwait(false);
        EndpointEngine.RemoveUserSharedTab(cdpTabId);
        NotifyTabsChanged();
        return closed;
    }

    async Task IBrowserEndpointHost.ActivateTabAsync(string cdpTabId, CancellationToken ct)
    {
        var port = CurrentPort;
        if (IsDisposed || port <= 0 || string.IsNullOrWhiteSpace(cdpTabId)) return;
        try { await LocalBrowserCatalog.ActivateTabAsync(port, cdpTabId, ct).ConfigureAwait(false); } catch { }
    }

    async Task IBrowserEndpointHost.EnsureTabAttachedAsync(string cdpTabId, bool autoAuthorize, CancellationToken ct)
    {
        var myEpoch = SessionEpoch;
        int myPort;
        string myVer;
        lock (stateLock)
        {
            myPort = currentPort;
            myVer = connectedBrowserVersion;
        }
        if (IsDisposed || myPort <= 0)
            throw new InvalidOperationException("本地浏览器未连接");

        if (Cdp.IsConnected && string.Equals(Cdp.ActiveTabId, cdpTabId, StringComparison.Ordinal))
        {
            if (autoAuthorize) Cdp.AuthorizeTab(cdpTabId);
            return;
        }

        var live = await LocalBrowserCatalog.ListPageTabsAsync(myPort, ct).ConfigureAwait(false);
        var target = live.FirstOrDefault(t => string.Equals(t.Id, cdpTabId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("目标标签页不存在或已关闭");
        if (IsDisposed || SessionEpoch != myEpoch || CurrentPort != myPort)
            throw new OperationCanceledException("浏览器会话已切换");

        await Cdp.AttachToTabAsync(myPort, target, myVer, autoAuthorize: autoAuthorize, ct).ConfigureAwait(false);
        if (IsDisposed || SessionEpoch != myEpoch || CurrentPort != myPort)
        {
            if (autoAuthorize) Cdp.RevokeTab(target.Id);
            _ = Cdp.DisconnectWebSocketAsync();
            throw new OperationCanceledException("浏览器会话已切换");
        }
        NotifyTabsChanged();
    }

    async Task<bool> IBrowserEndpointHost.RequestApprovalIfNeededAsync(
        string commandName,
        string description,
        string argsJson,
        bool isWriteAction,
        CancellationToken ct)
    {
        var myEpoch = SessionEpoch;
        var myAcctId = ConnectedAccountId;
        var myAcctName = ConnectedAccountName;
        if (IsDisposed || myAcctId <= 0 || Cdp.IsPausedByUser) return false;

        // 官方 browser.endpoint.v1 在「自主完全控制」模式（且未选 ConfirmAll）下直接放行（对齐官方 Chrome 扩展 Use this browser，
        // 避免高频导航/点击/输入因等待弹窗而触发 VM RPC 预算超时回退云浏览器）；Esc 接管与 SSRF/黑名单/密码脱敏仍全时硬保护
        var mode = ApprovalMode;
        if (EndpointFullControl && mode != BrowserApprovalMode.ConfirmAll)
            return true;

        var needApproval = LocalBrowserAgentProtocol.RequiresConfirmation(commandName, mode) && !IsTaskGrantActive;
        if (!needApproval) return true;

        var handler = ApprovalHandler;
        if (handler == null) return false;

        var req = new BrowserBridgeApprovalRequest(
            Guid.NewGuid().ToString("N"),
            myAcctId,
            myAcctName,
            commandName,
            description,
            argsJson,
            isWriteAction);

        BrowserBridgeApprovalDecision decision;
        try { decision = await handler(req, ct).ConfigureAwait(false); }
        catch { decision = BrowserBridgeApprovalDecision.Deny; }

        if (IsDisposed || SessionEpoch != myEpoch || ConnectedAccountId != myAcctId || Cdp.IsPausedByUser)
            return false;
        if (decision == BrowserBridgeApprovalDecision.Deny)
            return false;
        if (decision == BrowserBridgeApprovalDecision.AllowForTask)
            GrantTaskApproval(commandName);
        return true;
    }

    Task<string> IBrowserEndpointHost.EvaluateJsonAsync(string expression, CancellationToken ct)
        => Cdp.EvaluateJsonInternalAsync(expression, ct);

    Task<string> IBrowserEndpointHost.EvaluateForRefAsync(string refId, string expression, CancellationToken ct)
        => Cdp.EvaluateForRefInternalAsync(refId, expression, ct);

    Task<string> IBrowserEndpointHost.ObserveMultiFrameJsonAsync(CancellationToken ct)
        => Cdp.ObservePageMultiFrameInternalAsync(ct);

    async Task<(double X, double Y)?> IBrowserEndpointHost.LocateRefCenterAsync(string refId, CancellationToken ct)
        => await Cdp.LocateElementCenterInternalAsync(refId, ct).ConfigureAwait(false);

    async Task<LocalBrowserCdpSession.CdpFillOutcome?> IBrowserEndpointHost.FillRefAsync(string refId, string text, bool append, CancellationToken ct)
        => await Cdp.FillElementInternalAsync(refId, text, append, ct).ConfigureAwait(false);

    async Task<LocalBrowserCdpSession.CdpFillOutcome?> IBrowserEndpointHost.FillAtAsync(double x, double y, string text, bool append, CancellationToken ct)
        => await Cdp.FillAtPointInternalAsync(x, y, text, append, ct).ConfigureAwait(false);

    async Task<string?> IBrowserEndpointHost.ReadPageMultiFrameAsync(string readKind, CancellationToken ct)
        => await Cdp.ReadPageMultiFrameInternalAsync(readKind, ct).ConfigureAwait(false);

    async Task<bool?> IBrowserEndpointHost.CheckWaitConditionMultiFrameAsync(
        string waitText,
        string absentText,
        string refId,
        string state,
        string expectedVal,
        CancellationToken ct)
        => await Cdp.CheckWaitConditionMultiFrameInternalAsync(waitText, absentText, refId, state, expectedVal, ct).ConfigureAwait(false);

    Task<JsonElement> IBrowserEndpointHost.SendCdpAsync(string method, object? parameters, CancellationToken ct)
        => Cdp.SendCdpAsync(method, parameters, ct);

    Task IBrowserEndpointHost.DispatchKeyChordAsync(string chord, CancellationToken ct)
        => Cdp.DispatchKeyChordInternalAsync(chord, ct);

    Task IBrowserEndpointHost.WaitForDocumentReadyAsync(CancellationToken ct, int timeoutMs)
        => Cdp.WaitForDocumentReadyInternalAsync(ct, timeoutMs);

    Task IBrowserEndpointHost.WaitForNavigationAsync(string? previousUrl, string? targetUrl, CancellationToken ct, int timeoutMs)
        => Cdp.WaitForNavigationInternalAsync(previousUrl, targetUrl, ct, timeoutMs);

    Task<string> IBrowserEndpointHost.EnsureCurrentPageUrlSafeAsync(bool allowAboutBlank, CancellationToken ct)
        => Cdp.EnsureCurrentPageUrlSafeInternalAsync(allowAboutBlank, ct);

    void IBrowserEndpointHost.SetControlPaused(bool paused, string? reason)
    {
        if (paused) PauseForUserTakeover(reason);
        else ResumeAgentControl(reason);
    }

    void IBrowserEndpointHost.UpdateActiveTabMetadata(string? url, string? title)
    {
        Cdp.UpdateActiveMetaFromEndpoint(url, title);
        var activeId = Cdp.ActiveTabId;
        if (string.IsNullOrEmpty(activeId)) return;
        var changed = false;
        lock (stateLock)
        {
            for (var i = 0; i < currentTabs.Count; i++)
            {
                if (!string.Equals(currentTabs[i].Id, activeId, StringComparison.Ordinal)) continue;
                var cur = currentTabs[i];
                var nextUrl = string.IsNullOrWhiteSpace(url) ? cur.Url : url.Trim();
                var nextTitle = title == null ? cur.Title : LocalBrowserAgentProtocol.SanitizeUntrustedSingleLine(title, 160);
                if (!string.Equals(cur.Url, nextUrl, StringComparison.Ordinal) || !string.Equals(cur.Title, nextTitle, StringComparison.Ordinal))
                {
                    currentTabs[i] = cur with { Url = nextUrl, Title = nextTitle };
                    changed = true;
                }
                break;
            }
        }
        if (changed) NotifyTabsChanged();
    }

    void IBrowserEndpointHost.LogActivity(string command, string target, bool ok, string detail)
        => Cdp.LogExternalActivity(command, target, ok, detail);

    // ------------------- IMuseBrowserCommandBridge 实现 ------------------- //

    public JsonObject? BuildDeviceCommandsForAccount(long accountId)
    {
        if (IsDisposed || accountId <= 0) return null;
        if (ConnectedAccountId != accountId || !Cdp.IsConnected) return null;
        var sharedTabs = GetSharedTabsSnapshot();
        if (sharedTabs.Count == 0) return null;
        return LocalBrowserCommandCatalog.BuildOfficialBrowserDeviceCommandsJson(sharedTabs, BrowserVersion);
    }

    public bool CanAccountInvoke(long accountId)
    {
        if (IsDisposed || accountId <= 0) return false;
        return ConnectedAccountId == accountId
               && CurrentPort > 0
               && Cdp.IsConnected
               && Cdp.GetAuthorizedTabIds().Count > 0;
    }

    public async Task<LocalFileCommandResult> ExecuteCommandForAccountAsync(
        long accountId,
        string accountName,
        string invokeId,
        string command,
        JsonObject args,
        CancellationToken ct)
    {
        var cmd = (command ?? "").Trim().ToLowerInvariant();
        if (!LocalBrowserAgentProtocol.IsSupportedCommand(cmd))
            return LocalFileCommandResult.Fail("unsupported_command", $"Unsupported browser command: {cmd}");

        var myEpoch = SessionEpoch;
        if (!CanAccountInvoke(accountId))
            return LocalFileCommandResult.Fail("permission_denied", "No shared local browser tab is connected for this account.");

        if (Cdp.IsPausedByUser && cmd is not ("browser.status" or "browser.tabs"))
            return LocalFileCommandResult.Fail("user_action_required", "Local browser control is currently paused by the user (Esc takeover).");

        using var argsDoc = JsonDocument.Parse(args?.ToJsonString() ?? "{}");
        var argsEl = argsDoc.RootElement.Clone();

        var needApproval = LocalBrowserAgentProtocol.RequiresConfirmation(cmd, ApprovalMode) && !IsTaskGrantActive;
        if (needApproval)
        {
            var handler = ApprovalHandler;
            if (handler == null)
                return LocalFileCommandResult.Fail("permission_denied", "This browser action requires user confirmation in Muse Launcher.");

            var actionReq = new BrowserActionRequest(cmd, argsEl, "", invokeId);
            var approvalReq = new BrowserBridgeApprovalRequest(
                invokeId,
                accountId,
                accountName ?? "",
                cmd,
                LocalBrowserAgentProtocol.DescribeAction(actionReq),
                args?.ToJsonString() ?? "{}",
                !LocalBrowserAgentProtocol.IsReadOnlyCommand(cmd));

            BrowserBridgeApprovalDecision decision;
            try
            {
                decision = await handler(approvalReq, ct).ConfigureAwait(false);
            }
            catch
            {
                decision = BrowserBridgeApprovalDecision.Deny;
            }

            // 审批返回后强验代次、账号归属与未暂停，杜绝切号/按 Esc 后旧审批放行
            if (IsDisposed || SessionEpoch != myEpoch || !CanAccountInvoke(accountId) || Cdp.IsPausedByUser)
                return LocalFileCommandResult.Fail("cancelled", "Browser session changed or paused before approval completed.");
            if (decision == BrowserBridgeApprovalDecision.Deny)
                return LocalFileCommandResult.Fail("permission_denied", "The user declined this local browser action.");
            if (decision == BrowserBridgeApprovalDecision.AllowForTask)
                GrantTaskApproval(cmd);
        }

        // 执行前再次复验账号归属（防并发切号竞态）
        if (IsDisposed || SessionEpoch != myEpoch || !CanAccountInvoke(accountId))
            return LocalFileCommandResult.Fail("cancelled", "Browser session disconnected or switched accounts.");

        var res = await Cdp.ExecuteCommandAsync(cmd, argsEl, bypassPauseCheck: false, ct).ConfigureAwait(false);

        if (res.Ok && cmd is "browser.open" or "browser.close" or "browser.switch_tab" or "browser.click" or "browser.navigate")
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RefreshTabsAsync(accountId, autoAttachFirstTab: false, autoAuthorizeFirstTab: false, myEpoch, CancellationToken.None).ConfigureAwait(false);
                    if (cmd is "browser.open" or "browser.close" or "browser.switch_tab")
                        TriggerSharedCapabilitiesSync(accountId);
                }
                catch { }
            }, CancellationToken.None);
        }

        return LocalBrowserCommandCatalog.ToNodeInvokeResult(res, res.ScreenshotMimeType);
    }

    private void TriggerSharedCapabilitiesSync(long accountId)
    {
        var cb = SharedCapabilitiesChangedAsync;
        if (cb == null || accountId <= 0) return;
        _ = Task.Run(async () =>
        {
            try { await cb(accountId).ConfigureAwait(false); }
            catch { }
        }, CancellationToken.None);
    }

    private void NotifyStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    private void NotifyTabsChanged()
    {
        try { TabsChanged?.Invoke(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Interlocked.Increment(ref sessionEpoch);
        try { EndpointNode.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        try { Cdp.Dispose(); } catch { }
        try { connectGate.Dispose(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Interlocked.Increment(ref sessionEpoch);
        try { await EndpointNode.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await Cdp.DisposeAsync().ConfigureAwait(false); } catch { }
        try { connectGate.Dispose(); } catch { }
    }
}
