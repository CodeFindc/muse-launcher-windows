using System.Text.Json.Nodes;

namespace MuseLauncher.Core;

/// <summary>
/// 生成 Windows 无 VPN 模式的 sing-box 1.11+ 纯本地代理配置（仅 127.0.0.1:&lt;port&gt; mixed inbound，不含 TUN）。
/// </summary>
public static class SingBoxConfigBuilder
{
    public static string BuildJson(string proxyUri, int localPort)
    {
        if (localPort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(localPort));
        var proxyOutbound = ProxyUriParser.ToSingBoxOutbound(proxyUri);

        var root = new JsonObject
        {
            ["log"] = new JsonObject { ["level"] = "warn", ["timestamp"] = false },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject { ["type"] = "udp", ["tag"] = "dns-remote", ["server"] = "1.1.1.1", ["detour"] = "proxy" },
                    new JsonObject { ["type"] = "udp", ["tag"] = "dns-direct", ["server"] = "223.5.5.5" },
                },
                ["final"] = "dns-remote",
                ["strategy"] = "prefer_ipv4",
            },
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "mixed",
                    ["tag"] = "mixed-in",
                    ["listen"] = "127.0.0.1",
                    ["listen_port"] = localPort,
                },
            },
            ["route"] = new JsonObject
            {
                ["rules"] = new JsonArray
                {
                    new JsonObject { ["action"] = "sniff" },
                    new JsonObject { ["protocol"] = "dns", ["action"] = "hijack-dns" },
                    new JsonObject { ["ip_is_private"] = true, ["outbound"] = "direct" },
                },
                ["default_domain_resolver"] = "dns-direct",
                ["final"] = "proxy",
            },
        };

        var outbounds = new JsonArray();
        var outType = (proxyOutbound["type"]?.GetValue<string>() ?? "").ToLowerInvariant();
        if (outType == "wireguard" && proxyOutbound.ContainsKey("address"))
        {
            root["endpoints"] = new JsonArray { proxyOutbound };
        }
        else
        {
            outbounds.Add(proxyOutbound);
        }
        outbounds.Add(new JsonObject { ["type"] = "direct", ["tag"] = "direct" });
        root["outbounds"] = outbounds;
        return root.ToJsonString();
    }
}
