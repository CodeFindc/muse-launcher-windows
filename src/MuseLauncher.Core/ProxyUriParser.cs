using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuseLauncher.Core;

/// <summary>
/// 代理节点 URI 解析器与 sing-box outbound 转换器（支持 VLESS/REALITY/Vision、Trojan、SS、Hy2、VMess、TUIC、singbox://）。
/// </summary>
public static class ProxyUriParser
{
    public const string SchemeSingBox = "singbox://";

    public static bool IsBridgeProtocol(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var lower = raw.Trim().ToLowerInvariant();
        return lower.StartsWith("vless://", StringComparison.Ordinal)
            || lower.StartsWith("trojan://", StringComparison.Ordinal)
            || lower.StartsWith("ss://", StringComparison.Ordinal)
            || lower.StartsWith("hysteria2://", StringComparison.Ordinal)
            || lower.StartsWith("hy2://", StringComparison.Ordinal)
            || lower.StartsWith("vmess://", StringComparison.Ordinal)
            || lower.StartsWith("tuic://", StringComparison.Ordinal)
            || lower.StartsWith("anytls://", StringComparison.Ordinal)
            || lower.StartsWith(SchemeSingBox, StringComparison.Ordinal);
    }

    public static string EncodeSingBoxOutboundUri(JsonObject outbound, string? displayName)
    {
        var json = outbound.ToJsonString();
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var name = (displayName ?? "").Trim();
        return string.IsNullOrEmpty(name)
            ? SchemeSingBox + b64
            : SchemeSingBox + b64 + "#" + Uri.EscapeDataString(name);
    }

    public static string? ExtractDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        var hash = s.IndexOf('#');
        if (hash >= 0 && hash + 1 < s.Length)
        {
            var frag = UrlDecode(s[(hash + 1)..]).Trim();
            if (!string.IsNullOrEmpty(frag)) return frag;
        }
        if (s.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var body = hash >= 0 ? s["vmess://".Length..hash] : s["vmess://".Length..];
                using var doc = JsonDocument.Parse(DecodeBase64String(body));
                if (doc.RootElement.TryGetProperty("ps", out var ps) && ps.ValueKind == JsonValueKind.String)
                {
                    var name = (ps.GetString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
            catch { }
        }
        return null;
    }

    public static string SanitizeForLog(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return "(direct)";
        var p = proxy.Trim();
        if (IsBridgeProtocol(p))
        {
            var node = ParseNode(p, "");
            if (node != null && !string.IsNullOrEmpty(node.Server) && node.Port > 0)
                return $"{node.Protocol}://{node.Server}:{node.Port}";
            return ProtocolLabel(p).ToLowerInvariant() + "://(redacted)";
        }
        return ProxyConfiguration.TryParse(p, out var cfg, out _) && cfg != null
            ? cfg.DisplayAddress
            : "(invalid)";
    }

    public static string ProtocolLabel(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return "HTTP";
        var s = proxy.Trim();
        var lower = s.ToLowerInvariant();
        if (lower.StartsWith(SchemeSingBox, StringComparison.Ordinal))
        {
            var node = ParseNode(s, "");
            return node?.ProtocolDisplayLabel ?? "SING-BOX";
        }
        if (lower.StartsWith("vless://", StringComparison.Ordinal)) return "VLESS";
        if (lower.StartsWith("trojan://", StringComparison.Ordinal)) return "TROJAN";
        if (lower.StartsWith("ss://", StringComparison.Ordinal)) return "SS";
        if (lower.StartsWith("hysteria2://", StringComparison.Ordinal) || lower.StartsWith("hy2://", StringComparison.Ordinal)) return "HY2";
        if (lower.StartsWith("vmess://", StringComparison.Ordinal)) return "VMESS";
        if (lower.StartsWith("tuic://", StringComparison.Ordinal)) return "TUIC";
        if (lower.StartsWith("anytls://", StringComparison.Ordinal)) return "ANYTLS";
        if (lower.StartsWith("socks5://", StringComparison.Ordinal)) return "SOCKS5";
        if (lower.StartsWith("https://", StringComparison.Ordinal)) return "HTTPS";
        return "HTTP";
    }

    public static ProxyNode? ParseNode(string? rawUri, string subscriptionId)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return null;
        var s = rawUri.Trim();
        var lower = s.ToLowerInvariant();
        try
        {
            if (lower.StartsWith(SchemeSingBox, StringComparison.Ordinal)) return ParseSingBoxNode(s, subscriptionId);
            if (lower.StartsWith("vless://", StringComparison.Ordinal)) return ParseGenericNode(s, "vless", subscriptionId, requireUser: true);
            if (lower.StartsWith("trojan://", StringComparison.Ordinal)) return ParseGenericNode(s, "trojan", subscriptionId, requireUser: true);
            if (lower.StartsWith("ss://", StringComparison.Ordinal)) return ParseSsNode(s, subscriptionId);
            if (lower.StartsWith("hysteria2://", StringComparison.Ordinal) || lower.StartsWith("hy2://", StringComparison.Ordinal))
                return ParseGenericNode(s, "hysteria2", subscriptionId, requireUser: false);
            if (lower.StartsWith("vmess://", StringComparison.Ordinal)) return ParseVmessNode(s, subscriptionId);
            if (lower.StartsWith("tuic://", StringComparison.Ordinal)) return ParseGenericNode(s, "tuic", subscriptionId, requireUser: true);
            if (lower.StartsWith("anytls://", StringComparison.Ordinal)) return ParseGenericNode(s, "anytls", subscriptionId, requireUser: true);
            if (lower.StartsWith("http://", StringComparison.Ordinal)
                || lower.StartsWith("https://", StringComparison.Ordinal)
                || lower.StartsWith("socks5://", StringComparison.Ordinal))
            {
                var u = SplitUri(s);
                if (string.IsNullOrEmpty(u.Host) || u.Port <= 0) return null;
                var name = string.IsNullOrEmpty(u.Fragment) ? $"{u.Host}:{u.Port}" : u.Fragment;
                return new ProxyNode(StableId(subscriptionId, s), subscriptionId, name, u.Scheme, u.Host, u.Port, s);
            }
        }
        catch { }
        return null;
    }

    public static JsonObject ToSingBoxOutbound(string rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
            throw new FormatException("代理节点地址不能为空");
        var s = rawUri.Trim();
        var lower = s.ToLowerInvariant();
        if (lower.StartsWith(SchemeSingBox, StringComparison.Ordinal)) return DecodeSingBoxOutbound(s);
        if (lower.StartsWith("vless://", StringComparison.Ordinal)) return BuildVlessOutbound(s);
        if (lower.StartsWith("trojan://", StringComparison.Ordinal)) return BuildTrojanOutbound(s);
        if (lower.StartsWith("ss://", StringComparison.Ordinal)) return BuildSsOutbound(s);
        if (lower.StartsWith("hysteria2://", StringComparison.Ordinal) || lower.StartsWith("hy2://", StringComparison.Ordinal))
            return BuildHysteria2Outbound(s);
        if (lower.StartsWith("vmess://", StringComparison.Ordinal)) return BuildVmessOutbound(s);
        if (lower.StartsWith("tuic://", StringComparison.Ordinal)) return BuildTuicOutbound(s);
        if (lower.StartsWith("anytls://", StringComparison.Ordinal)) return BuildAnyTlsOutbound(s);
        throw new FormatException("不支持的 sing-box 协议链接");
    }

    private static ProxyNode? ParseSingBoxNode(string s, string subId)
    {
        var obj = DecodeSingBoxOutbound(s);
        var type = (obj["type"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(type)) return null;
        var server = (obj["server"]?.GetValue<string>() ?? "").Trim();
        var port = obj["server_port"] != null ? ParseIntSafe(obj["server_port"]!.ToString()) : 0;
        var name = ExtractDisplayName(s);
        if (string.IsNullOrEmpty(name)) name = (obj["tag"]?.GetValue<string>() ?? "").Trim();
        if (string.IsNullOrEmpty(name)) name = !string.IsNullOrEmpty(server) ? $"{server}:{port}" : type;
        return new ProxyNode(StableId(subId, s), subId, name, type, server, Math.Max(0, port), s);
    }

    private static JsonObject DecodeSingBoxOutbound(string s)
    {
        var body = s[SchemeSingBox.Length..];
        var hash = body.IndexOf('#');
        if (hash >= 0) body = body[..hash];
        var json = DecodeBase64String(body);
        var node = JsonNode.Parse(json) as JsonObject
            ?? throw new FormatException("无效的 sing-box 节点 JSON");
        if (string.IsNullOrWhiteSpace(node["type"]?.GetValue<string>()))
            throw new FormatException("sing-box 节点缺少 type 字段");
        node["tag"] = "proxy";
        return node;
    }

    private static ProxyNode? ParseGenericNode(string s, string protocol, string subId, bool requireUser)
    {
        var u = SplitUri(s);
        if ((requireUser && string.IsNullOrEmpty(u.UserInfo)) || string.IsNullOrEmpty(u.Host) || u.Port <= 0)
            return null;
        var name = string.IsNullOrEmpty(u.Fragment) ? $"{u.Host}:{u.Port}" : u.Fragment;
        return new ProxyNode(StableId(subId, s), subId, name, protocol, u.Host, u.Port, s);
    }

    private static JsonObject BuildVlessOutbound(string s)
    {
        var u = SplitUri(s);
        if (string.IsNullOrEmpty(u.UserInfo) || string.IsNullOrEmpty(u.Host) || u.Port <= 0)
            throw new FormatException("无效的 VLESS 链接");
        var o = new JsonObject
        {
            ["type"] = "vless",
            ["tag"] = "proxy",
            ["server"] = u.Host,
            ["server_port"] = u.Port,
            ["uuid"] = UrlDecode(u.UserInfo),
        };
        var flow = Param(u.Query, "flow", "");
        if (!string.IsNullOrEmpty(flow)) o["flow"] = flow;
        var pe = Param(u.Query, "packetEncoding", Param(u.Query, "packet_encoding", "xudp"));
        if (!string.IsNullOrEmpty(pe) && !pe.Equals("none", StringComparison.OrdinalIgnoreCase))
            o["packet_encoding"] = pe;

        var sec = Param(u.Query, "security", "none").ToLowerInvariant();
        if (sec is "tls" or "reality")
            o["tls"] = BuildTls(u, sec == "reality");

        var tr = BuildTransport(u);
        if (tr != null) o["transport"] = tr;
        return o;
    }

    private static JsonObject BuildTrojanOutbound(string s)
    {
        var u = SplitUri(s);
        if (string.IsNullOrEmpty(u.UserInfo) || string.IsNullOrEmpty(u.Host) || u.Port <= 0)
            throw new FormatException("无效的 Trojan 链接");
        var o = new JsonObject
        {
            ["type"] = "trojan",
            ["tag"] = "proxy",
            ["server"] = u.Host,
            ["server_port"] = u.Port,
            ["password"] = UrlDecode(u.UserInfo),
        };
        var sec = Param(u.Query, "security", "tls").ToLowerInvariant();
        if (sec != "none")
            o["tls"] = BuildTls(u, sec == "reality");
        var tr = BuildTransport(u);
        if (tr != null) o["transport"] = tr;
        return o;
    }

    private static ProxyNode? ParseSsNode(string s, string subId)
    {
        var parts = ParseSsParts(s);
        if (parts == null) return null;
        var name = string.IsNullOrEmpty(parts.Name) ? $"{parts.Host}:{parts.Port}" : parts.Name;
        return new ProxyNode(StableId(subId, s), subId, name, "shadowsocks", parts.Host, parts.Port, s);
    }

    private static JsonObject BuildSsOutbound(string s)
    {
        var p = ParseSsParts(s) ?? throw new FormatException("无效的 Shadowsocks 链接");
        return new JsonObject
        {
            ["type"] = "shadowsocks",
            ["tag"] = "proxy",
            ["server"] = p.Host,
            ["server_port"] = p.Port,
            ["method"] = p.Method,
            ["password"] = p.Password,
        };
    }

    private sealed record SsParts(string Method, string Password, string Host, int Port, string Name);

    private static SsParts? ParseSsParts(string s)
    {
        var body = s["ss://".Length..];
        var name = "";
        var hash = body.IndexOf('#');
        if (hash >= 0) { name = UrlDecode(body[(hash + 1)..]).Trim(); body = body[..hash]; }
        var q = body.IndexOf('?');
        if (q >= 0) body = body[..q];

        string userPart, hostPort;
        var at = body.LastIndexOf('@');
        if (at >= 0)
        {
            userPart = body[..at];
            hostPort = body[(at + 1)..];
            userPart = userPart.Contains(':') ? UrlDecode(userPart) : DecodeBase64String(userPart);
        }
        else
        {
            var decoded = DecodeBase64String(body);
            var dAt = decoded.LastIndexOf('@');
            if (dAt < 0) return null;
            userPart = decoded[..dAt];
            hostPort = decoded[(dAt + 1)..];
        }
        var colon = userPart.IndexOf(':');
        if (colon <= 0) return null;
        var hp = ParseHostPort(hostPort);
        if (hp == null) return null;
        return new SsParts(userPart[..colon], userPart[(colon + 1)..], hp.Value.Host, hp.Value.Port, name);
    }

    private static JsonObject BuildHysteria2Outbound(string s)
    {
        var u = SplitUri(s);
        if (string.IsNullOrEmpty(u.Host) || u.Port <= 0)
            throw new FormatException("无效的 Hysteria2 链接");
        var o = new JsonObject
        {
            ["type"] = "hysteria2",
            ["tag"] = "proxy",
            ["server"] = u.Host,
            ["server_port"] = u.Port,
        };
        if (!string.IsNullOrEmpty(u.UserInfo)) o["password"] = UrlDecode(u.UserInfo);
        var obfs = Param(u.Query, "obfs", "");
        if (!string.IsNullOrEmpty(obfs) && !obfs.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var obfsObj = new JsonObject { ["type"] = obfs };
            var pw = Param(u.Query, "obfs-password", "");
            if (!string.IsNullOrEmpty(pw)) obfsObj["password"] = pw;
            o["obfs"] = obfsObj;
        }
        var tls = new JsonObject { ["enabled"] = true, ["server_name"] = Param(u.Query, "sni", u.Host) };
        if (IsTruthy(Param(u.Query, "insecure", Param(u.Query, "allowInsecure", ""))))
            tls["insecure"] = true;
        o["tls"] = tls;
        return o;
    }

    private static ProxyNode? ParseVmessNode(string s, string subId)
    {
        using var doc = DecodeVmess(s);
        var r = doc.RootElement;
        var host = GetJsonStr(r, "add");
        var port = GetJsonInt(r, "port");
        var uuid = GetJsonStr(r, "id");
        if (string.IsNullOrEmpty(host) || port <= 0 || string.IsNullOrEmpty(uuid)) return null;
        var name = GetJsonStr(r, "ps");
        if (string.IsNullOrEmpty(name)) name = $"{host}:{port}";
        return new ProxyNode(StableId(subId, s), subId, name, "vmess", host, port, s);
    }

    private static JsonObject BuildVmessOutbound(string s)
    {
        using var doc = DecodeVmess(s);
        var r = doc.RootElement;
        var host = GetJsonStr(r, "add");
        var port = GetJsonInt(r, "port");
        var uuid = GetJsonStr(r, "id");
        if (string.IsNullOrEmpty(host) || port <= 0 || string.IsNullOrEmpty(uuid))
            throw new FormatException("无效的 VMess 链接");
        var o = new JsonObject
        {
            ["type"] = "vmess",
            ["tag"] = "proxy",
            ["server"] = host,
            ["server_port"] = port,
            ["uuid"] = uuid,
            ["security"] = string.IsNullOrEmpty(GetJsonStr(r, "scy")) ? "auto" : GetJsonStr(r, "scy"),
        };
        var aid = GetJsonInt(r, "aid");
        if (aid > 0) o["alter_id"] = aid;
        if (GetJsonStr(r, "tls").Equals("tls", StringComparison.OrdinalIgnoreCase))
        {
            var sni = GetJsonStr(r, "sni");
            if (string.IsNullOrEmpty(sni)) sni = GetJsonStr(r, "host");
            if (string.IsNullOrEmpty(sni)) sni = host;
            var tls = new JsonObject { ["enabled"] = true, ["server_name"] = sni };
            var fp = GetJsonStr(r, "fp");
            if (!string.IsNullOrEmpty(fp))
                tls["utls"] = new JsonObject { ["enabled"] = true, ["fingerprint"] = fp };
            o["tls"] = tls;
        }
        var net = GetJsonStr(r, "net").ToLowerInvariant();
        var path = GetJsonStr(r, "path");
        var hostHdr = GetJsonStr(r, "host");
        if (net == "ws")
        {
            var tr = new JsonObject { ["type"] = "ws" };
            if (!string.IsNullOrEmpty(path)) tr["path"] = path;
            if (!string.IsNullOrEmpty(hostHdr)) tr["headers"] = new JsonObject { ["Host"] = hostHdr };
            o["transport"] = tr;
        }
        else if (net == "grpc")
        {
            var tr = new JsonObject { ["type"] = "grpc" };
            if (!string.IsNullOrEmpty(path)) tr["service_name"] = path;
            o["transport"] = tr;
        }
        return o;
    }

    private static JsonDocument DecodeVmess(string s)
    {
        var body = s["vmess://".Length..];
        var hash = body.IndexOf('#');
        if (hash >= 0) body = body[..hash];
        return JsonDocument.Parse(DecodeBase64String(body));
    }

    private static JsonObject BuildTuicOutbound(string s)
    {
        var u = SplitUri(s);
        if (string.IsNullOrEmpty(u.UserInfo) || string.IsNullOrEmpty(u.Host) || u.Port <= 0)
            throw new FormatException("无效的 TUIC 链接");
        var decoded = UrlDecode(u.UserInfo);
        var colon = decoded.IndexOf(':');
        var uuid = colon >= 0 ? decoded[..colon] : decoded;
        var password = colon >= 0 ? decoded[(colon + 1)..] : "";
        var o = new JsonObject
        {
            ["type"] = "tuic",
            ["tag"] = "proxy",
            ["server"] = u.Host,
            ["server_port"] = u.Port,
            ["uuid"] = uuid,
            ["congestion_control"] = Param(u.Query, "congestion_control", "bbr"),
        };
        if (!string.IsNullOrEmpty(password)) o["password"] = password;
        var tls = new JsonObject { ["enabled"] = true, ["server_name"] = Param(u.Query, "sni", u.Host) };
        var alpn = Param(u.Query, "alpn", "h3");
        var alpnArr = new JsonArray();
        foreach (var item in alpn.Split(',', StringSplitOptions.RemoveEmptyEntries))
            alpnArr.Add(item.Trim());
        if (alpnArr.Count > 0) tls["alpn"] = alpnArr;
        if (IsTruthy(Param(u.Query, "allow_insecure", Param(u.Query, "insecure", ""))))
            tls["insecure"] = true;
        o["tls"] = tls;
        return o;
    }

    private static JsonObject BuildAnyTlsOutbound(string s)
    {
        var u = SplitUri(s);
        if (string.IsNullOrEmpty(u.UserInfo) || string.IsNullOrEmpty(u.Host) || u.Port <= 0)
            throw new FormatException("无效的 AnyTLS 链接");
        return new JsonObject
        {
            ["type"] = "anytls",
            ["tag"] = "proxy",
            ["server"] = u.Host,
            ["server_port"] = u.Port,
            ["password"] = UrlDecode(u.UserInfo),
            ["tls"] = BuildTls(u, reality: false),
        };
    }

    private static JsonObject BuildTls(ParsedUri u, bool reality)
    {
        var sni = Param(u.Query, "sni", Param(u.Query, "peer", Param(u.Query, "host", u.Host)));
        var tls = new JsonObject { ["enabled"] = true };
        if (!string.IsNullOrEmpty(sni)) tls["server_name"] = sni;
        if (IsTruthy(Param(u.Query, "allowInsecure", Param(u.Query, "insecure", ""))))
            tls["insecure"] = true;
        var alpn = Param(u.Query, "alpn", "");
        if (!string.IsNullOrEmpty(alpn))
        {
            var arr = new JsonArray();
            foreach (var item in alpn.Split(',', StringSplitOptions.RemoveEmptyEntries))
                arr.Add(item.Trim());
            if (arr.Count > 0) tls["alpn"] = arr;
        }
        var fp = Param(u.Query, "fp", reality ? "chrome" : "");
        if (!string.IsNullOrEmpty(fp))
            tls["utls"] = new JsonObject { ["enabled"] = true, ["fingerprint"] = fp };
        if (reality)
        {
            var pbk = Param(u.Query, "pbk", "");
            if (string.IsNullOrEmpty(pbk))
                throw new FormatException("REALITY 节点缺少 pbk (public_key)");
            var r = new JsonObject { ["enabled"] = true, ["public_key"] = pbk };
            var sid = Param(u.Query, "sid", "");
            if (!string.IsNullOrEmpty(sid)) r["short_id"] = sid;
            tls["reality"] = r;
        }
        return tls;
    }

    private static JsonObject? BuildTransport(ParsedUri u)
    {
        var type = Param(u.Query, "type", "tcp").ToLowerInvariant();
        if (type is "tcp" or "none" or "") return null;
        var path = Param(u.Query, "path", "");
        var host = Param(u.Query, "host", "");
        if (type == "ws")
        {
            var tr = new JsonObject { ["type"] = "ws" };
            if (!string.IsNullOrEmpty(path))
            {
                var edIdx = path.IndexOf("?ed=", StringComparison.Ordinal);
                if (edIdx >= 0)
                {
                    var edStr = path[(edIdx + 4)..];
                    var amp = edStr.IndexOf('&');
                    if (amp >= 0) edStr = edStr[..amp];
                    var ed = ParseIntSafe(edStr);
                    path = path[..edIdx];
                    if (ed > 0)
                    {
                        tr["max_early_data"] = ed;
                        tr["early_data_header_name"] = "Sec-WebSocket-Protocol";
                    }
                }
                tr["path"] = string.IsNullOrEmpty(path) ? "/" : path;
            }
            if (!string.IsNullOrEmpty(host))
                tr["headers"] = new JsonObject { ["Host"] = host };
            return tr;
        }
        if (type == "grpc")
        {
            var tr = new JsonObject { ["type"] = "grpc" };
            var sn = Param(u.Query, "serviceName", path);
            if (!string.IsNullOrEmpty(sn)) tr["service_name"] = sn;
            return tr;
        }
        if (type is "http" or "h2")
        {
            var tr = new JsonObject { ["type"] = "http" };
            if (!string.IsNullOrEmpty(path)) tr["path"] = path;
            if (!string.IsNullOrEmpty(host))
            {
                var arr = new JsonArray();
                foreach (var h in host.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    arr.Add(h.Trim());
                if (arr.Count > 0) tr["host"] = arr;
            }
            return tr;
        }
        if (type == "httpupgrade")
        {
            var tr = new JsonObject { ["type"] = "httpupgrade" };
            if (!string.IsNullOrEmpty(path)) tr["path"] = path;
            if (!string.IsNullOrEmpty(host)) tr["host"] = host;
            return tr;
        }
        return null;
    }

    private sealed record ParsedUri(string Scheme, string UserInfo, string Host, int Port,
        Dictionary<string, string> Query, string Fragment);

    private static ParsedUri SplitUri(string raw)
    {
        var idx = raw.IndexOf("://", StringComparison.Ordinal);
        if (idx <= 0) throw new FormatException("缺少协议前缀");
        var scheme = raw[..idx].ToLowerInvariant();
        var rest = raw[(idx + 3)..];

        var fragment = "";
        var hash = rest.IndexOf('#');
        if (hash >= 0) { fragment = UrlDecode(rest[(hash + 1)..]).Trim(); rest = rest[..hash]; }

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        var q = rest.IndexOf('?');
        if (q >= 0)
        {
            var qs = rest[(q + 1)..];
            rest = rest[..q];
            foreach (var pair in qs.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0) query[UrlDecode(pair[..eq])] = UrlDecode(pair[(eq + 1)..]);
            }
        }
        var slash = rest.IndexOf('/');
        if (slash >= 0) rest = rest[..slash];

        var userInfo = "";
        var at = rest.LastIndexOf('@');
        string authority;
        if (at >= 0) { userInfo = rest[..at]; authority = rest[(at + 1)..]; }
        else authority = rest;

        var hp = ParseHostPort(authority) ?? throw new FormatException("无效的主机或端口");
        return new ParsedUri(scheme, userInfo, hp.Host, hp.Port, query, fragment);
    }

    internal static (string Host, int Port)? ParseHostPort(string authority)
    {
        var s = (authority ?? "").Trim();
        if (string.IsNullOrEmpty(s)) return null;
        string host, portStr;
        if (s[0] == '[')
        {
            var close = s.IndexOf(']');
            if (close < 0 || close + 2 > s.Length || s[close + 1] != ':') return null;
            host = s[1..close];
            portStr = s[(close + 2)..];
        }
        else
        {
            var colon = s.LastIndexOf(':');
            if (colon <= 0 || colon == s.Length - 1) return null;
            host = s[..colon];
            portStr = s[(colon + 1)..];
        }
        var port = ParseIntSafe(portStr);
        return !string.IsNullOrEmpty(host) && port is > 0 and <= 65535 ? (host, port) : null;
    }

    private static string Param(Dictionary<string, string> q, string key, string fallback) =>
        q.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : fallback;

    private static bool IsTruthy(string v) => v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);

    internal static int ParseIntSafe(string? s) =>
        int.TryParse((s ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1;

    private static string GetJsonStr(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v)
            ? (v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : v.ToString().Trim())
            : "";

    private static int GetJsonInt(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v)
            ? (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : ParseIntSafe(v.ToString()))
            : -1;

    internal static string DecodeBase64String(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (char.IsWhiteSpace(c)) continue;
            sb.Append(c == '-' ? '+' : c == '_' ? '/' : c);
        }
        var clean = sb.ToString();
        var mod = clean.Length % 4;
        if (mod == 2) clean += "==";
        else if (mod == 3) clean += "=";
        return Encoding.UTF8.GetString(Convert.FromBase64String(clean));
    }

    internal static string UrlDecode(string s)
    {
        try { return Uri.UnescapeDataString(s); }
        catch { return s; }
    }

    internal static string StableId(string subId, string rawUri)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{subId}|{rawUri}"));
        return Convert.ToHexString(bytes[..8]).ToLowerInvariant();
    }
}
