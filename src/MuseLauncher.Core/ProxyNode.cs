namespace MuseLauncher.Core;

/// <summary>
/// 统一的代理节点模型（纯 .NET，可单元测试）。
/// rawUri 既支持标准分享链接（vless://、trojan://、ss://、hy2://、vmess://、tuic://、http://、socks5://），
/// 也支持无损保留原生 sing-box outbound JSON 的 singbox://&lt;base64url&gt;#&lt;name&gt;。
/// </summary>
public sealed class ProxyNode
{
    public string Id { get; }
    public string SubscriptionId { get; }
    public string Name { get; }
    public string Protocol { get; }
    public string Server { get; }
    public int Port { get; }
    public string RawUri { get; }

    public ProxyNode(
        string id,
        string subscriptionId,
        string name,
        string protocol,
        string server,
        int port,
        string rawUri)
    {
        Id = id ?? "";
        SubscriptionId = subscriptionId ?? "";
        Name = name ?? "";
        Protocol = (protocol ?? "").ToLowerInvariant();
        Server = server ?? "";
        Port = port;
        RawUri = rawUri ?? "";
    }

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Name)) return Name;
            if (!string.IsNullOrWhiteSpace(Server) && Port > 0) return $"{Server}:{Port}";
            return ProtocolDisplayLabel;
        }
    }

    public string ProtocolDisplayLabel => Protocol switch
    {
        "vless" => "VLESS",
        "trojan" => "TROJAN",
        "shadowsocks" or "ss" => "SS",
        "hysteria2" or "hy2" => "HY2",
        "hysteria" => "HY1",
        "vmess" => "VMESS",
        "tuic" => "TUIC",
        "wireguard" or "wg" => "WG",
        "anytls" => "ANYTLS",
        "shadowtls" => "STLS",
        "socks" or "socks5" => "SOCKS5",
        "socks4" => "SOCKS4",
        "https" => "HTTPS",
        "http" => "HTTP",
        _ => string.IsNullOrEmpty(Protocol) ? "PROXY" : Protocol.ToUpperInvariant(),
    };

    public string EndpointSummary =>
        string.IsNullOrEmpty(Server) ? "" : (Port > 0 ? $"{Server}:{Port}" : Server);

    /// <summary>多关键词空格分词匹配（不区分大小写）。</summary>
    public bool MatchesQuery(string? query, string? subscriptionName)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var haystack = $"{Name} {Protocol} {ProtocolDisplayLabel} {Server} {subscriptionName ?? ""}"
            .ToLowerInvariant();
        foreach (var token in query.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public ProxyNode WithSubscriptionId(string subId) =>
        new(Id, subId, Name, Protocol, Server, Port, RawUri);
}
