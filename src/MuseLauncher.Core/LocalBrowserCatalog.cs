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
    /// 使用持久化独立用户数据目录启动本地 Chrome / Edge / Brave（兼容 Chrome 136+ 强制要求非默认目录才能开启远程调试），
    /// 并轮询等待 CDP 端口就绪。用户在该窗口中登录常用网站后，登录态会长期保留。
    /// </summary>
    public static async Task<CdpBrowserEndpoint> LaunchDebuggableBrowserAsync(
        LocalBrowserInfo browser,
        int port = DefaultDebugPort,
        string? initialUrl = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(browser);
        if (!File.Exists(browser.ExecutablePath))
            throw new FileNotFoundException("未找到本地浏览器可执行文件", browser.ExecutablePath);
        if (port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        // 若目标端口已有可接管浏览器，直接复用
        var existing = await ProbeEndpointAsync(port, ct).ConfigureAwait(false);
        if (existing != null) return existing;

        var safeKind = new string((browser.Kind ?? "chrome").Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
        if (string.IsNullOrEmpty(safeKind)) safeKind = "browser";
        var profileDir = Path.Combine(ProfilesRoot, safeKind + "_" + port);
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
        if (startUrl != "about:blank")
            psi.ArgumentList.Add(startUrl);

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 {browser.Label}");
        _ = proc;

        var deadline = Environment.TickCount64 + 10_000;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var ep = await ProbeEndpointAsync(port, ct).ConfigureAwait(false);
            if (ep != null) return ep;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"{browser.Label} 启动后未能在端口 {port} 就绪（请确认端口未被占用）");
    }
}
