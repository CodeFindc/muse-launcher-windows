using System.Globalization;
using System.Net;
using System.Net.Http;

namespace MuseLauncher.Core;

/// <summary>远程订阅拉取器（支持标准代理/sing-box 代理，失败自动回退直连，解析 Subscription-Userinfo）。</summary>
public static class SubscriptionFetcher
{
    private const int MaxBodyBytes = 4 * 1024 * 1024;

    public sealed record FetchResult(string Body, string TrafficInfo);

    public static async Task<FetchResult> FetchAsync(string subUrl, string? proxyUrl = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subUrl))
            throw new ArgumentException("订阅链接不能为空", nameof(subUrl));

        Exception? firstErr = null;
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            try
            {
                if (ProxyUriParser.IsBridgeProtocol(proxyUrl))
                {
                    await using var sb = await SingBoxProcessBridge.StartAsync(proxyUrl, ct);
                    return await FetchOnceAsync(subUrl.Trim(), sb.Address, null, ct);
                }
                if (ProxyConfiguration.TryParse(proxyUrl, out var cfg, out _) && cfg != null)
                {
                    await using var bridge = await LoopbackProxyBridge.StartAsync(cfg, ct);
                    return await FetchOnceAsync(subUrl.Trim(), bridge.Address,
                        new NetworkCredential(bridge.Username, bridge.Password), ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                firstErr = ex;
            }
        }

        try
        {
            return await FetchOnceAsync(subUrl.Trim(), null, null, ct);
        }
        catch (Exception ex) when (firstErr != null && ex is not OperationCanceledException)
        {
            throw firstErr;
        }
    }

    private static async Task<FetchResult> FetchOnceAsync(
        string url, Uri? proxyAddress, ICredentials? creds, CancellationToken ct)
    {
        using var handler = new HttpClientHandler
        {
            UseProxy = proxyAddress != null,
            Proxy = proxyAddress != null ? new WebProxy(proxyAddress) { Credentials = creds } : null,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(SelectUserAgent(url));
        using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        var traffic = "";
        if (resp.Headers.TryGetValues("Subscription-Userinfo", out var vals))
            traffic = FormatSubscriptionUserinfo(vals.FirstOrDefault());

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > MaxBodyBytes)
                throw new InvalidDataException("订阅内容超过 4MB 上限");
            ms.Write(buf, 0, n);
        }
        return new FetchResult(System.Text.Encoding.UTF8.GetString(ms.ToArray()), traffic);
    }

    public static string SelectUserAgent(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "sing-box/1.14.9 clash.meta";
        var lower = url.ToLowerInvariant();
        if (lower.Contains("/sfa/", StringComparison.Ordinal)) return "SFA/1.14.9 (sing-box 1.14.9)";
        if (lower.Contains("/singbox/", StringComparison.Ordinal) || lower.Contains("/sft/", StringComparison.Ordinal))
            return "sing-box/1.14.9";
        if (lower.Contains("/mihomo/", StringComparison.Ordinal) || lower.Contains("/clash/", StringComparison.Ordinal)
            || lower.Contains("/openclash/", StringComparison.Ordinal) || lower.Contains("/stash/", StringComparison.Ordinal)
            || lower.EndsWith(".yaml", StringComparison.Ordinal) || lower.EndsWith(".yml", StringComparison.Ordinal))
            return "clash.meta/1.19.0 mihomo";
        if (lower.Contains("/surge/", StringComparison.Ordinal)) return "Surge/5.0";
        if (lower.Contains("/surfboard/", StringComparison.Ordinal)) return "Surfboard/2.25.0";
        if (lower.Contains("/quantumultx/", StringComparison.Ordinal)) return "Quantumult%20X/1.5.0";
        if (lower.Contains("/subscribe/", StringComparison.Ordinal) || lower.Contains("/servers", StringComparison.Ordinal))
            return "Shadowrocket/2.2";
        return "sing-box/1.14.9 clash.meta";
    }

    public static string FormatSubscriptionUserinfo(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return "";
        long upload = -1, download = -1, total = -1, expire = -1;
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = part[..eq].Trim().ToLowerInvariant();
            if (!long.TryParse(part[(eq + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
                continue;
            switch (k)
            {
                case "upload": upload = num; break;
                case "download": download = num; break;
                case "total": total = num; break;
                case "expire": expire = num; break;
            }
        }
        var parts = new List<string>();
        if (total > 0 && (upload >= 0 || download >= 0))
            parts.Add($"{FormatBytes(Math.Max(0, upload) + Math.Max(0, download))} / {FormatBytes(total)}");
        if (expire > 0)
            parts.Add(DateTimeOffset.FromUnixTimeSeconds(expire).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return string.Join(" · ", parts);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024L * 1024L) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
