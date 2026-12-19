using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace MuseLauncher.Core;

public sealed record LocalBrowserInfo(
    string Kind,
    string Label,
    string ExecutablePath);

public sealed record CdpBrowserEndpoint(
    int Port,
    string BrowserVersion,
    string UserAgent,
    string WebSocketDebuggerUrl);

public sealed record CdpTabTarget(
    string Id,
    string Type,
    string Title,
    string Url,
    string WebSocketDebuggerUrl);

/// <summary>
/// Windows 本地浏览器发现、CDP 调试端口探测与可接管实例启动器（支持 Chrome / Edge / Brave / Vivaldi / Arc / Chromium / 自定义）。
/// 所有本地 CDP HTTP 请求严格强制 UseProxy = false（仅访问 127.0.0.1，绝不经过账号外部代理）。
/// </summary>
public static class LocalBrowserCatalog
{
    public const int DefaultDebugPort = 9222;
    public static readonly int[] CommonDebugPorts = { 9222, 9223, 9229, 9333 };

    private sealed class ManagedBrowserEntry
    {
        public Process Process { get; }
        public IAsyncDisposable? ProxyBridge { get; }
        public long AccountId { get; }
        public string RawProxy { get; }
        public bool ForceProxy { get; }

        public ManagedBrowserEntry(Process process, IAsyncDisposable? proxyBridge, long accountId, string rawProxy, bool forceProxy)
        {
            Process = process;
            ProxyBridge = proxyBridge;
            AccountId = accountId;
            RawProxy = rawProxy;
            ForceProxy = forceProxy;
        }
    }

    private static readonly ConcurrentDictionary<int, ManagedBrowserEntry> LaunchedBrowsers = new();

    static LocalBrowserCatalog()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CloseAllLaunchedBrowsers();
    }

    public static string ProfilesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "LocalBrowserProfiles");

    public static IReadOnlyList<LocalBrowserInfo> DetectInstalledBrowsers(string? customExePath = null)
    {
        var result = new List<LocalBrowserInfo>();
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        void TryAdd(string kind, string label, params string[] candidates)
        {
            foreach (var p in candidates)
            {
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                {
                    result.Add(new LocalBrowserInfo(kind, label, p));
                    return;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(customExePath) && File.Exists(customExePath.Trim()))
        {
            result.Add(new LocalBrowserInfo("custom", "自定义浏览器 (" + Path.GetFileName(customExePath.Trim()) + ")", customExePath.Trim()));
        }

        TryAdd("chrome", "Google Chrome",
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(local, "Google", "Chrome", "Application", "chrome.exe"));

        TryAdd("edge", "Microsoft Edge",
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(local, "Microsoft", "Edge", "Application", "msedge.exe"));

        TryAdd("brave", "Brave Browser",
            Path.Combine(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(pf86, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"));

        TryAdd("vivaldi", "Vivaldi",
            Path.Combine(local, "Vivaldi", "Application", "vivaldi.exe"),
            Path.Combine(pf, "Vivaldi", "Application", "vivaldi.exe"));

        TryAdd("chromium", "Chromium",
            Path.Combine(local, "Chromium", "Application", "chrome.exe"),
            Path.Combine(pf, "Chromium", "Application", "chrome.exe"));

        TryAdd("arc", "Arc Browser",
            Path.Combine(local, "Arc", "Application", "Arc.exe"));

        return result;
    }

    internal static HttpClient CreateLoopbackHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            Proxy = null,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        return new HttpClient(handler) { Timeout = timeout };
    }

    /// <summary>探测本机指定端口是否运行着支持 CDP 的 Chromium 浏览器。</summary>
    public static async Task<CdpBrowserEndpoint?> ProbeEndpointAsync(int port, CancellationToken ct = default)
    {
        if (port is <= 0 or > 65535) return null;
        try
        {
            using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(2));
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/version", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var browser = root.TryGetProperty("Browser", out var bEl) && bEl.ValueKind == JsonValueKind.String ? (bEl.GetString() ?? "") : "";
            var ua = root.TryGetProperty("User-Agent", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : "";
            var ws = root.TryGetProperty("webSocketDebuggerUrl", out var wEl) && wEl.ValueKind == JsonValueKind.String ? (wEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(ws)) return null;
            return new CdpBrowserEndpoint(port, browser, ua, ws);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>扫描常用本地 CDP 端口，返回首个在线浏览器端点。</summary>
    public static async Task<CdpBrowserEndpoint?> AutoDiscoverEndpointAsync(int preferredPort = DefaultDebugPort, CancellationToken ct = default)
    {
        var ports = new List<int> { preferredPort };
        foreach (var p in CommonDebugPorts)
            if (!ports.Contains(p)) ports.Add(p);

        foreach (var p in ports)
        {
            ct.ThrowIfCancellationRequested();
            var ep = await ProbeEndpointAsync(p, ct).ConfigureAwait(false);
            if (ep != null) return ep;
        }
        return null;
    }

    /// <summary>枚举已连接本地浏览器中的所有 page 标签页。</summary>
    public static async Task<IReadOnlyList<CdpTabTarget>> ListPageTabsAsync(int port, CancellationToken ct = default)
    {
        if (port is <= 0 or > 65535) return Array.Empty<CdpTabTarget>();
        using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(3));
        using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/list", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<CdpTabTarget>();

        var tabs = new List<CdpTabTarget>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var type = item.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "") : "";
            if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase)) continue;
            var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "";
            var title = item.TryGetProperty("title", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? (tiEl.GetString() ?? "") : "";
            var url = item.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : "";
            var ws = item.TryGetProperty("webSocketDebuggerUrl", out var wEl) && wEl.ValueKind == JsonValueKind.String ? (wEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(ws)) continue;
            tabs.Add(new CdpTabTarget(id, type, title, url, ws));
        }
        return tabs;
    }

    public static async Task<CdpTabTarget?> CreateTabAsync(int port, string? initialUrl = null, CancellationToken ct = default)
    {
        var safeUrl = string.IsNullOrWhiteSpace(initialUrl)
            ? "about:blank"
            : (LocalBrowserAgentProtocol.ValidateNavigationUrl(initialUrl)
                ?? throw new ArgumentException("仅允许打开 http:// 或 https:// 网址", nameof(initialUrl)));
        var endpoint = $"http://127.0.0.1:{port}/json/new?{Uri.EscapeDataString(safeUrl)}";
        using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(5));
        HttpResponseMessage resp;
        try
        {
            using var putReq = new HttpRequestMessage(HttpMethod.Put, endpoint);
            resp = await http.SendAsync(putReq, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                resp = await http.GetAsync(endpoint, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            resp = await http.GetAsync(endpoint, ct).ConfigureAwait(false);
        }

        using (resp)
        {
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "";
            var title = root.TryGetProperty("title", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? (tiEl.GetString() ?? "") : "";
            var url = root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : safeUrl;
            var ws = root.TryGetProperty("webSocketDebuggerUrl", out var wEl) && wEl.ValueKind == JsonValueKind.String ? (wEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(ws)) return null;
            return new CdpTabTarget(id, "page", title, url, ws);
        }
    }

    public static async Task<bool> ActivateTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return false;
        try
        {
            using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(3));
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/activate/{Uri.EscapeDataString(tabId)}", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public static async Task<bool> CloseTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return false;
        try
        {
            using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(3));
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/close/{Uri.EscapeDataString(tabId)}", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>
    /// 使用按账号隔离的持久化独立用户数据目录启动本地 Chrome / Edge / Brave（兼容 Chrome 136+ 强制要求非默认目录），
    /// 自动透传账号代理与 WebRTC 防泄露参数（ForceProxy 严格 Fail-Closed），并托管子进程生命周期杜绝孤儿 CDP 端口。
    /// </summary>
    public static async Task<CdpBrowserEndpoint> LaunchDebuggableBrowserAsync(
        LocalBrowserInfo browser,
        int port = DefaultDebugPort,
        string? initialUrl = null,
        CancellationToken ct = default,
        long accountId = 0,
        string? accountProxy = null,
        bool forceProxy = false,
        bool blockWebRtc = false)
    {
        ArgumentNullException.ThrowIfNull(browser);
        if (!File.Exists(browser.ExecutablePath))
            throw new FileNotFoundException("未找到本地浏览器可执行文件", browser.ExecutablePath);
        if (port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        var rawProxy = (accountProxy ?? "").Trim();
        if (forceProxy && string.IsNullOrWhiteSpace(rawProxy))
            throw new InvalidOperationException("当前账号已开启「强制代理」但未配置代理，已阻止启动本地浏览器直连。");

        // 仅当该端口由同一账号 + 同一代理 + 同一 ForceProxy 启动且仍存活时才允许复用，绝不跨号/绕过代理复用端口 9222
        var existing = await ProbeEndpointAsync(port, ct).ConfigureAwait(false);
        if (existing != null)
        {
            if (LaunchedBrowsers.TryGetValue(port, out var managed)
                && !SafeHasExited(managed.Process)
                && managed.AccountId == accountId
                && string.Equals(managed.RawProxy, rawProxy, StringComparison.Ordinal)
                && managed.ForceProxy == forceProxy)
            {
                return existing;
            }
            throw new InvalidOperationException(
                $"端口 {port} 已被其他浏览器或不同账号/代理占用。为防止代理绕过与账号串号，请更换空闲调试端口（如 {Math.Min(65535, port + 1)}）后重试。");
        }

        IAsyncDisposable? proxyBridge = null;
        string? proxyServerArg = null;
        var registeredManaged = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(rawProxy))
            {
                if (ProxyUriParser.IsBridgeProtocol(rawProxy))
                {
                    var sb = await SingBoxProcessBridge.StartAsync(rawProxy, ct).ConfigureAwait(false);
                    proxyBridge = sb;
                    proxyServerArg = sb.Address.GetLeftPart(UriPartial.Authority);
                }
                else
                {
                    var parsed = ProxyConfiguration.Parse(rawProxy)
                        ?? throw new FormatException("当前账号代理地址格式无效，已阻止启动本地浏览器直连。");
                    if (parsed.HasCredentials || parsed.Protocol is ProxyProtocol.Https or ProxyProtocol.Socks5)
                    {
                        var lb = await LoopbackProxyBridge.StartAsync(
                            parsed,
                            new ProxyBridgeOptions { RequireLocalAuth = false },
                            ct).ConfigureAwait(false);
                        proxyBridge = lb;
                        proxyServerArg = lb.Address.GetLeftPart(UriPartial.Authority);
                    }
                    else
                    {
                        var hostPart = parsed.Host.Contains(':') && !parsed.Host.StartsWith('[')
                            ? $"[{parsed.Host}]"
                            : parsed.Host;
                        proxyServerArg = $"http://{hostPart}:{parsed.Port}";
                    }
                }
            }

            var safeKind = new string((browser.Kind ?? "chrome").Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
            if (string.IsNullOrEmpty(safeKind)) safeKind = "browser";
            var profileName = accountId > 0 ? $"{safeKind}_acct{accountId}_{port}" : $"{safeKind}_{port}";
            var profileDir = Path.Combine(ProfilesRoot, profileName);
            Directory.CreateDirectory(profileDir);

            var startUrl = LocalBrowserAgentProtocol.ValidateNavigationUrl(initialUrl) ?? "about:blank";
            var psi = new ProcessStartInfo
            {
                FileName = browser.ExecutablePath,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add($"--remote-debugging-port={port}");
            psi.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
            psi.ArgumentList.Add($"--user-data-dir={profileDir}");
            psi.ArgumentList.Add("--no-first-run");
            psi.ArgumentList.Add("--no-default-browser-check");
            psi.ArgumentList.Add("--new-window");
            if (!string.IsNullOrWhiteSpace(proxyServerArg))
                psi.ArgumentList.Add($"--proxy-server={proxyServerArg}");
            if (forceProxy)
                psi.ArgumentList.Add("--proxy-bypass-list=<-loopback>");
            if (!string.IsNullOrWhiteSpace(proxyServerArg) || blockWebRtc)
                psi.ArgumentList.Add("--force-webrtc-ip-handling-policy=disable_non_proxied_udp");
            if (startUrl != "about:blank")
                psi.ArgumentList.Add(startUrl);

            var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"无法启动 {browser.Label}");
            var entry = new ManagedBrowserEntry(proc, proxyBridge, accountId, rawProxy, forceProxy);
            TrackManagedBrowser(port, entry);
            registeredManaged = true;
            proxyBridge = null; // 所有权已移交托管表

            var deadline = Environment.TickCount64 + 10_000;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var ep = await ProbeEndpointAsync(port, ct).ConfigureAwait(false);
                if (ep != null) return ep;
                if (SafeHasExited(proc))
                    throw new InvalidOperationException($"{browser.Label} 启动后立即退出（请确认该配置目录未被其他浏览器占用）");
                await Task.Delay(200, ct).ConfigureAwait(false);
            }

            throw new TimeoutException($"{browser.Label} 启动后未能在端口 {port} 就绪（请确认端口未被占用）");
        }
        catch
        {
            if (registeredManaged)
                CloseLaunchedBrowser(port);
            if (proxyBridge != null)
            {
                try { await proxyBridge.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            throw;
        }
    }

    private static void TrackManagedBrowser(int port, ManagedBrowserEntry entry)
    {
        if (LaunchedBrowsers.TryRemove(port, out var old))
            DisposeManagedEntry(old);
        LaunchedBrowsers[port] = entry;
        try
        {
            // 先订阅 Exited 事件再开启 EnableRaisingEvents，杜绝进程瞬时退出导致漏回调
            entry.Process.Exited += (_, _) =>
            {
                // 原子按键值对移除，防止新启动同端口浏览器被旧进程 Exited 回调误删
                if (LaunchedBrowsers.TryRemove(new KeyValuePair<int, ManagedBrowserEntry>(port, entry)))
                    DisposeManagedEntry(entry);
            };
            entry.Process.EnableRaisingEvents = true;
            if (SafeHasExited(entry.Process))
            {
                if (LaunchedBrowsers.TryRemove(new KeyValuePair<int, ManagedBrowserEntry>(port, entry)))
                    DisposeManagedEntry(entry);
            }
        }
        catch { }
    }

    public static bool TryGetManagedBrowserAccountId(int port, out long ownerAccountId)
    {
        if (LaunchedBrowsers.TryGetValue(port, out var entry) && !SafeHasExited(entry.Process))
        {
            ownerAccountId = entry.AccountId;
            return true;
        }
        ownerAccountId = 0;
        return false;
    }

    /// <summary>代理订阅更新后，自动关闭代理配置已发生漂移或已删除账号对应的托管本地浏览器，返回受影响账号列表。</summary>
    public static List<long> CloseLaunchedBrowsersWithStaleProxy(Func<long, (string RawProxy, bool ForceProxy)?> accountLookup)
    {
        var affected = new List<long>();
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            var entry = kv.Value;
            if (entry.AccountId <= 0) continue;
            var latest = accountLookup(entry.AccountId);
            var stale = latest == null
                || !string.Equals(latest.Value.RawProxy, entry.RawProxy, StringComparison.Ordinal)
                || latest.Value.ForceProxy != entry.ForceProxy;
            if (stale && LaunchedBrowsers.TryRemove(kv))
            {
                DisposeManagedEntry(entry);
                affected.Add(entry.AccountId);
            }
        }
        return affected;
    }

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; }
        catch { return true; }
    }

    public static void CloseLaunchedBrowser(int port)
    {
        if (LaunchedBrowsers.TryRemove(port, out var entry))
            DisposeManagedEntry(entry);
    }

    /// <summary>账号修改代理或删除时，立即关闭该账号已拉起的全部本地浏览器与代理桥。</summary>
    public static void CloseLaunchedBrowsersForAccount(long accountId)
    {
        if (accountId <= 0) return;
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            if (kv.Value.AccountId != accountId) continue;
            if (LaunchedBrowsers.TryRemove(kv))
                DisposeManagedEntry(kv.Value);
        }
    }

    public static void CloseAllLaunchedBrowsers()
    {
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            if (LaunchedBrowsers.TryRemove(kv.Key, out var entry))
                DisposeManagedEntry(entry);
        }
    }

    private static void DisposeManagedEntry(ManagedBrowserEntry entry)
    {
        try { if (!entry.Process.HasExited) entry.Process.Kill(entireProcessTree: true); } catch { }
        try { entry.Process.Dispose(); } catch { }
        if (entry.ProxyBridge != null)
        {
            _ = Task.Run(async () =>
            {
                try { await entry.ProxyBridge.DisposeAsync().ConfigureAwait(false); } catch { }
            });
        }
    }
}
