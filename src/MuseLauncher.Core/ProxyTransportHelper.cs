using System.Net;

namespace MuseLauncher.Core;

/// <summary>
/// 面向 Jarvis HTTP 与原生 Noise WebSocket 的统一代理通道租约（严格 Fail-Closed）：
/// - 空代理：按系统默认网络直连；
/// - 订阅/sing-box 协议（vless/trojan/ss/hy2/vmess/tuic/anytls/singbox）：启动独立 SingBoxProcessBridge；
/// - 标准 http/https/socks5/socks5h：启动独立 LoopbackProxyBridge，统一对外提供本地带认证 HTTP CONNECT 入口，
///   使 HttpClient 与 ClientWebSocket 均天然支持 SOCKS5/SOCKS5h 远程 DNS 且不泄漏上游凭据；
/// - 任意非空代理启动或解析失败时立即抛错，绝不静默回退直连泄露真实 IP。
/// </summary>
public sealed class ProxyTransportLease : IAsyncDisposable
{
    private readonly SingBoxProcessBridge? singBox;
    private readonly LoopbackProxyBridge? loopback;

    public IWebProxy? Proxy { get; }
    public string Mode { get; }

    private ProxyTransportLease(IWebProxy? proxy, string mode, SingBoxProcessBridge? singBox = null, LoopbackProxyBridge? loopback = null)
    {
        Proxy = proxy;
        Mode = mode;
        this.singBox = singBox;
        this.loopback = loopback;
    }

    public static async Task<ProxyTransportLease> AcquireAsync(string? rawProxy, CancellationToken ct = default)
    {
        var trimmed = (rawProxy ?? "").Trim();
        if (trimmed.Length == 0)
            return new ProxyTransportLease(null, "direct");

        if (ProxyUriParser.IsBridgeProtocol(trimmed))
        {
            try
            {
                var sb = await SingBoxProcessBridge.StartAsync(trimmed, ct).ConfigureAwait(false);
                return new ProxyTransportLease(new WebProxy(sb.Address), "singbox", singBox: sb);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException("账号 sing-box 代理不可用，已阻止直连以防泄露真实 IP: " + ex.Message, ex);
            }
        }

        ProxyConfiguration? cfg;
        try
        {
            cfg = ProxyConfiguration.Parse(trimmed);
        }
        catch (FormatException ex)
        {
            throw new IOException("账号代理地址无效，已阻止直连: " + ex.Message, ex);
        }

        if (cfg == null)
            return new ProxyTransportLease(null, "direct");

        try
        {
            var br = await LoopbackProxyBridge.StartAsync(cfg, ct).ConfigureAwait(false);
            var wp = new WebProxy(br.Address)
            {
                Credentials = new NetworkCredential(br.Username, br.Password),
            };
            var mode = cfg.Protocol == ProxyProtocol.Socks5 ? "socks5-bridge" : "http-bridge";
            return new ProxyTransportLease(wp, mode, loopback: br);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException("账号代理桥接启动失败，已阻止直连以防泄露真实 IP: " + ex.Message, ex);
        }
    }

    public HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        if (Proxy != null)
        {
            handler.UseProxy = true;
            handler.Proxy = Proxy;
        }
        else
        {
            handler.UseProxy = true;
        }
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout,
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (loopback != null)
        {
            try { await loopback.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (singBox != null)
        {
            try { await singBox.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
