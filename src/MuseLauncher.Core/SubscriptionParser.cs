using System.Text.Json.Nodes;

namespace MuseLauncher.Core;

/// <summary>
/// 多格式订阅解析器（纯 .NET，可单元测试）：
/// 1. 原生 sing-box JSON 订阅（完整保留全部协议与高级字段）；
/// 2. Clash / Mihomo YAML 订阅（轻量解析 proxies: 段）；
/// 3. Base64 或纯文本多行 URI 列表。
/// </summary>
public static class SubscriptionParser
{
    public const string FormatSingBox = "sing-box";
    public const string FormatClash = "clash";
    public const string FormatSurge = "surge";
    public const string FormatQuantumultX = "quantumultx";
    public const string FormatUriList = "uri-list";
    public const string FormatUnknown = "unknown";

    private static readonly HashSet<string> NonNodeSingBoxTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "direct", "block", "dns", "selector", "urltest",
    };

    public sealed record ParseResult(string Format, List<ProxyNode> Nodes, int SkippedCount);

    public static ParseResult Parse(string? rawContent, string subscriptionId)
    {
        if (string.IsNullOrWhiteSpace(rawContent))
            return new ParseResult(FormatUnknown, new List<ProxyNode>(), 0);
        var trimmed = rawContent.TrimStart('\uFEFF').Trim();
        if (trimmed.Length == 0)
            return new ParseResult(FormatUnknown, new List<ProxyNode>(), 0);

        // 1. 原生 sing-box JSON
        if (trimmed[0] is '{' or '[')
        {
            var sb = TryParseSingBoxJson(trimmed, subscriptionId);
            if (sb != null) return sb;
        }

        // 2. Clash / Mihomo / OpenClash / Stash YAML
        if (trimmed.StartsWith("proxies:", StringComparison.Ordinal) || trimmed.Contains("\nproxies:", StringComparison.Ordinal))
        {
            var clash = TryParseClashYaml(trimmed, subscriptionId);
            if (clash != null && clash.Nodes.Count > 0) return clash;
        }

        // 3. Surge / Surfboard / Loon .conf ([Proxy])
        if (trimmed.Contains("[Proxy]", StringComparison.OrdinalIgnoreCase))
        {
            var surge = TryParseSurgeConf(trimmed, subscriptionId);
            if (surge != null && surge.Nodes.Count > 0) return surge;
        }

        // 4. QuantumultX ([server_local] 或 shadowsocks=/trojan=/vmess=/vless=)
        if (LooksLikeQuantumultX(trimmed))
        {
            var qx = TryParseQuantumultX(trimmed, subscriptionId);
            if (qx != null && qx.Nodes.Count > 0) return qx;
        }

        // 5. 纯文本多行 URI 或 Base64 编码
        var uriText = trimmed;
        if (!ContainsKnownUriScheme(trimmed))
        {
            try
            {
                var decoded = ProxyUriParser.DecodeBase64String(trimmed);
                if (ContainsKnownUriScheme(decoded))
                    uriText = decoded;
                else if (decoded.TrimStart().StartsWith('{') || decoded.TrimStart().StartsWith('['))
                {
                    var sb = TryParseSingBoxJson(decoded.Trim(), subscriptionId);
                    if (sb != null) return sb;
                }
            }
            catch { }
        }
        return ParseUriLines(uriText, subscriptionId);
    }

    private static ParseResult? TryParseSingBoxJson(string json, string subId)
    {
        try
        {
            var root = JsonNode.Parse(json);
            var items = new List<JsonObject>();
            if (root is JsonObject obj)
            {
                if (obj["outbounds"] is JsonArray outArr)
                {
                    foreach (var n in outArr) if (n is JsonObject o) items.Add(o);
                }
                if (obj["endpoints"] is JsonArray epArr)
                {
                    foreach (var n in epArr) if (n is JsonObject o) items.Add(o);
                }
                if (items.Count == 0 && !string.IsNullOrWhiteSpace(obj["type"]?.GetValue<string>()))
                    items.Add(obj);
            }
            else if (root is JsonArray arr)
            {
                foreach (var n in arr) if (n is JsonObject o) items.Add(o);
            }
            if (items.Count == 0) return null;

            var nodes = new List<ProxyNode>();
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var type = (item["type"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(type) || NonNodeSingBoxTypes.Contains(type)) continue;

                var tag = (item["tag"]?.GetValue<string>() ?? "").Trim();
                var server = (item["server"]?.GetValue<string>() ?? "").Trim();
                var port = item["server_port"] != null ? ProxyUriParser.ParseIntSafe(item["server_port"]!.ToString()) : 0;
                if (string.IsNullOrEmpty(server) && type == "wireguard" && item["peers"] is JsonArray peers && peers.Count > 0 && peers[0] is JsonObject p0)
                {
                    server = (p0["address"]?.GetValue<string>() ?? p0["server"]?.GetValue<string>() ?? "").Trim();
                    var pp = p0["port"] ?? p0["server_port"];
                    if (pp != null) port = ProxyUriParser.ParseIntSafe(pp.ToString());
                }
                if (string.IsNullOrEmpty(tag))
                    tag = !string.IsNullOrEmpty(server) ? $"{server}:{port}" : $"{type}-{i + 1}";

                var copy = (JsonObject)JsonNode.Parse(item.ToJsonString())!;
                copy.Remove("detour");
                var rawUri = ProxyUriParser.EncodeSingBoxOutboundUri(copy, tag);
                nodes.Add(new ProxyNode(ProxyUriParser.StableId(subId, rawUri), subId, tag, type, server, Math.Max(0, port), rawUri));
            }
            if (nodes.Count == 0) return null;
            return new ParseResult(FormatSingBox, nodes, 0);
        }
        catch
        {
            return null;
        }
    }

    private static ParseResult? TryParseClashYaml(string yaml, string subId)
    {
        var lines = yaml.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var proxiesLine = Array.FindIndex(lines, l =>
        {
            var t = l.Trim();
            return t == "proxies:" || t.StartsWith("proxies: ", StringComparison.Ordinal);
        });
        if (proxiesLine < 0) return null;

        var nodes = new List<ProxyNode>();
        var skipped = 0;
        var i = proxiesLine + 1;
        while (i < lines.Length)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) { i++; continue; }
            var indent = LeadingSpaces(rawLine);
            if (indent == 0 && !trimmed.StartsWith('-')) break;
            if (!trimmed.StartsWith('-')) { i++; continue; }

            var afterDash = trimmed[1..].Trim();
            if (afterDash.StartsWith('{'))
            {
                var flow = afterDash;
                while (!flow.TrimEnd().EndsWith('}') && i + 1 < lines.Length)
                    flow += " " + lines[++i].Trim();
                var node = ClashMapToNode(ParseFlowMap(flow.Trim()), subId);
                if (node != null) nodes.Add(node); else skipped++;
                i++;
            }
            else
            {
                var itemIndent = indent;
                var map = new Dictionary<string, object>(StringComparer.Ordinal);
                if (afterDash.Length > 0) PutSimpleKv(map, afterDash);
                i++;
                string? nestedKey = null;
                var nestedIndent = -1;
                while (i < lines.Length)
                {
                    var subRaw = lines[i];
                    var subTrim = subRaw.Trim();
                    if (subTrim.Length == 0 || subTrim.StartsWith('#')) { i++; continue; }
                    var subIndent = LeadingSpaces(subRaw);
                    if (subIndent <= itemIndent) break;
                    if (nestedKey != null && subIndent > nestedIndent)
                    {
                        if (map.TryGetValue(nestedKey, out var nObj) && nObj is Dictionary<string, object> nMap)
                            PutSimpleKv(nMap, subTrim);
                        i++;
                        continue;
                    }
                    nestedKey = null;
                    nestedIndent = -1;
                    var colon = FindTopLevelColon(subTrim);
                    if (colon > 0)
                    {
                        var k = Unquote(subTrim[..colon].Trim());
                        var v = subTrim[(colon + 1)..].Trim();
                        if (v.Length == 0)
                        {
                            map[k] = new Dictionary<string, object>(StringComparer.Ordinal);
                            nestedKey = k;
                            nestedIndent = subIndent;
                        }
                        else if (v.StartsWith('{') && v.EndsWith('}')) map[k] = ParseFlowMap(v);
                        else map[k] = Unquote(v);
                    }
                    i++;
                }
                var node = ClashMapToNode(map, subId);
                if (node != null) nodes.Add(node); else skipped++;
            }
        }
        return new ParseResult(FormatClash, nodes, skipped);
    }

    private static ProxyNode? ClashMapToNode(Dictionary<string, object> m, string subId)
    {
        var type = Str(m, "type").ToLowerInvariant();
        var server = Str(m, "server");
        var port = ProxyUriParser.ParseIntSafe(Str(m, "port"));
        var name = Str(m, "name");
        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(server) || port <= 0) return null;
        if (string.IsNullOrEmpty(name)) name = $"{server}:{port}";

        if (type is "http" or "socks5")
        {
            var scheme = type == "http" && Bool(m, "tls") ? "https" : type;
            var user = Str(m, "username");
            var pass = Str(m, "password");
            var auth = string.IsNullOrEmpty(user) ? "" : $"{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(pass)}@";
            var uri = $"{scheme}://{auth}{server}:{port}";
            return new ProxyNode(ProxyUriParser.StableId(subId, uri), subId, name, scheme, server, port, uri);
        }

        var outObj = new JsonObject { ["tag"] = "proxy", ["server"] = server, ["server_port"] = port };
        string normProtocol;
        switch (type)
        {
            case "vless":
                normProtocol = "vless";
                var vuuid = Str(m, "uuid");
                if (string.IsNullOrEmpty(vuuid)) return null;
                outObj["type"] = "vless";
                outObj["uuid"] = vuuid;
                outObj["packet_encoding"] = "xudp";
                if (!string.IsNullOrEmpty(Str(m, "flow"))) outObj["flow"] = Str(m, "flow");
                ApplyClashTlsAndTransport(m, outObj, defaultTls: false);
                break;
            case "trojan":
                normProtocol = "trojan";
                var tpw = Str(m, "password");
                if (string.IsNullOrEmpty(tpw)) return null;
                outObj["type"] = "trojan";
                outObj["password"] = tpw;
                ApplyClashTlsAndTransport(m, outObj, defaultTls: true);
                break;
            case "ss":
            case "shadowsocks":
                normProtocol = "shadowsocks";
                var cipher = Str(m, "cipher");
                var spw = Str(m, "password");
                if (string.IsNullOrEmpty(cipher) || string.IsNullOrEmpty(spw)) return null;
                outObj["type"] = "shadowsocks";
                outObj["method"] = cipher;
                outObj["password"] = spw;
                break;
            case "vmess":
                normProtocol = "vmess";
                var muuid = Str(m, "uuid");
                if (string.IsNullOrEmpty(muuid)) return null;
                outObj["type"] = "vmess";
                outObj["uuid"] = muuid;
                outObj["security"] = string.IsNullOrEmpty(Str(m, "cipher")) ? "auto" : Str(m, "cipher");
                ApplyClashTlsAndTransport(m, outObj, defaultTls: false);
                break;
            case "hysteria2":
                normProtocol = "hysteria2";
                outObj["type"] = "hysteria2";
                if (!string.IsNullOrEmpty(Str(m, "password"))) outObj["password"] = Str(m, "password");
                var obfs = Str(m, "obfs");
                if (!string.IsNullOrEmpty(obfs) && !obfs.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    var ob = new JsonObject { ["type"] = obfs };
                    if (!string.IsNullOrEmpty(Str(m, "obfs-password"))) ob["password"] = Str(m, "obfs-password");
                    outObj["obfs"] = ob;
                }
                ApplyClashTlsAndTransport(m, outObj, defaultTls: true);
                break;
            case "anytls":
                normProtocol = "anytls";
                var apw = Str(m, "password");
                if (string.IsNullOrEmpty(apw)) return null;
                outObj["type"] = "anytls";
                outObj["password"] = apw;
                ApplyClashTlsAndTransport(m, outObj, defaultTls: true);
                break;
            case "wireguard":
                normProtocol = "wireguard";
                var priv = Str(m, "private-key");
                var pub = Str(m, "public-key");
                if (string.IsNullOrEmpty(priv) || string.IsNullOrEmpty(pub)) return null;
                outObj["type"] = "wireguard";
                outObj["private_key"] = priv;
                var ip = Str(m, "ip");
                if (!string.IsNullOrEmpty(ip))
                    outObj["address"] = new JsonArray(ip.Contains('/') ? ip : ip + "/32");
                outObj["peers"] = new JsonArray(new JsonObject { ["address"] = server, ["port"] = port, ["public_key"] = pub });
                outObj.Remove("server");
                outObj.Remove("server_port");
                break;
            default:
                return null;
        }
        var rawUri = ProxyUriParser.EncodeSingBoxOutboundUri(outObj, name);
        return new ProxyNode(ProxyUriParser.StableId(subId, rawUri), subId, name, normProtocol, server, port, rawUri);
    }

    private static void ApplyClashTlsAndTransport(Dictionary<string, object> m, JsonObject outObj, bool defaultTls)
    {
        var realityOpts = m.TryGetValue("reality-opts", out var ro) ? ro as Dictionary<string, object> : null;
        var tlsEnabled = defaultTls || Bool(m, "tls") || (realityOpts != null && realityOpts.Count > 0);
        if (tlsEnabled)
        {
            var sni = Str(m, "servername");
            if (string.IsNullOrEmpty(sni)) sni = Str(m, "sni");
            if (string.IsNullOrEmpty(sni)) sni = Str(m, "server");
            var tls = new JsonObject { ["enabled"] = true };
            if (!string.IsNullOrEmpty(sni)) tls["server_name"] = sni;
            if (Bool(m, "skip-cert-verify")) tls["insecure"] = true;
            var fp = Str(m, "client-fingerprint");
            if (string.IsNullOrEmpty(fp) && realityOpts != null && realityOpts.Count > 0) fp = "chrome";
            if (!string.IsNullOrEmpty(fp))
                tls["utls"] = new JsonObject { ["enabled"] = true, ["fingerprint"] = fp };
            if (realityOpts != null && realityOpts.Count > 0)
            {
                var pbk = Str(realityOpts, "public-key");
                if (!string.IsNullOrEmpty(pbk))
                {
                    var r = new JsonObject { ["enabled"] = true, ["public_key"] = pbk };
                    var sid = Str(realityOpts, "short-id");
                    if (!string.IsNullOrEmpty(sid)) r["short_id"] = sid;
                    tls["reality"] = r;
                }
            }
            outObj["tls"] = tls;
        }

        var net = Str(m, "network").ToLowerInvariant();
        if (net == "ws")
        {
            var tr = new JsonObject { ["type"] = "ws" };
            if (m.TryGetValue("ws-opts", out var wo) && wo is Dictionary<string, object> wsOpts)
            {
                if (!string.IsNullOrEmpty(Str(wsOpts, "path"))) tr["path"] = Str(wsOpts, "path");
                if (wsOpts.TryGetValue("headers", out var ho) && ho is Dictionary<string, object> hdrs && hdrs.Count > 0)
                {
                    var hObj = new JsonObject();
                    foreach (var kv in hdrs) hObj[kv.Key] = kv.Value?.ToString() ?? "";
                    tr["headers"] = hObj;
                }
            }
            outObj["transport"] = tr;
        }
        else if (net == "grpc")
        {
            var tr = new JsonObject { ["type"] = "grpc" };
            if (m.TryGetValue("grpc-opts", out var go) && go is Dictionary<string, object> grpcOpts
                && !string.IsNullOrEmpty(Str(grpcOpts, "grpc-service-name")))
            {
                tr["service_name"] = Str(grpcOpts, "grpc-service-name");
            }
            outObj["transport"] = tr;
        }
    }

    private static ParseResult TryParseSurgeConf(string conf, string subId)
    {
        var lines = conf.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var inProxy = false;
        var nodes = new List<ProxyNode>();
        var skipped = 0;

        foreach (var raw in lines)
        {
            var l = StripInlineComment(raw).Trim();
            if (l.Length == 0 || l.StartsWith('#') || l.StartsWith(';')) continue;
            if (l.StartsWith('[') && l.EndsWith(']'))
            {
                inProxy = l.Equals("[Proxy]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inProxy) continue;
            var eq = l.IndexOf('=');
            if (eq <= 0) continue;
            var name = l[..eq].Trim();
            var parts = SplitTopLevel(l[(eq + 1)..].Trim(), ',');
            if (parts.Count == 0) continue;
            var type = parts[0].Trim().ToLowerInvariant();
            if (type is "direct" or "reject" or "reject-tinygif" or "reject-drop") continue;
            if (parts.Count < 3) { skipped++; continue; }
            var server = parts[1].Trim();
            var port = ProxyUriParser.ParseIntSafe(parts[2].Trim());
            if (string.IsNullOrEmpty(server) || port <= 0) { skipped++; continue; }

            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var j = 3; j < parts.Count; j++)
            {
                var p = parts[j].Trim();
                var peq = p.IndexOf('=');
                if (peq > 0) kv[p[..peq].Trim()] = Unquote(p[(peq + 1)..].Trim());
                else if (p.Length > 0 && j == 3) kv["_pos3"] = Unquote(p);
                else if (p.Length > 0 && j == 4) kv["_pos4"] = Unquote(p);
            }
            var node = BuildConfProxyNode(name, type, server, port, kv, subId);
            if (node != null) nodes.Add(node); else skipped++;
        }
        return new ParseResult(FormatSurge, nodes, skipped);
    }

    private static bool LooksLikeQuantumultX(string text)
    {
        var lower = text.ToLowerInvariant();
        return lower.Contains("[server_local]", StringComparison.Ordinal)
            || lower.Contains("shadowsocks=", StringComparison.Ordinal)
            || lower.Contains("trojan=", StringComparison.Ordinal)
            || lower.Contains("vmess=", StringComparison.Ordinal)
            || lower.Contains("vless=", StringComparison.Ordinal);
    }

    private static ParseResult TryParseQuantumultX(string text, string subId)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var hasSections = text.Contains("[server_local]", StringComparison.OrdinalIgnoreCase);
        var inSec = !hasSections;
        var nodes = new List<ProxyNode>();
        var skipped = 0;

        foreach (var raw in lines)
        {
            var l = StripInlineComment(raw).Trim();
            if (l.Length == 0 || l.StartsWith('#') || l.StartsWith(';')) continue;
            if (l.StartsWith('[') && l.EndsWith(']'))
            {
                inSec = l.Equals("[server_local]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSec) continue;
            var eq = l.IndexOf('=');
            if (eq <= 0) continue;
            var type = l[..eq].Trim().ToLowerInvariant();
            if (type is not ("shadowsocks" or "trojan" or "vmess" or "vless" or "http" or "socks5")) continue;
            var parts = SplitTopLevel(l[(eq + 1)..].Trim(), ',');
            if (parts.Count == 0) { skipped++; continue; }
            var hp = ProxyUriParser.ParseHostPort(parts[0].Trim());
            if (hp == null) { skipped++; continue; }

            var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var j = 1; j < parts.Count; j++)
            {
                var p = parts[j].Trim();
                var peq = p.IndexOf('=');
                if (peq > 0) kv[p[..peq].Trim()] = Unquote(p[(peq + 1)..].Trim());
            }
            var name = kv.TryGetValue("tag", out var t) && !string.IsNullOrEmpty(t) ? t : $"{hp.Value.Host}:{hp.Value.Port}";
            if (kv.TryGetValue("tls-host", out var th) && !kv.ContainsKey("sni")) kv["sni"] = th;
            if (kv.TryGetValue("obfs-host", out var oh) && !kv.ContainsKey("sni")) kv["sni"] = oh;
            if (kv.TryGetValue("over-tls", out var ot) && ot.Equals("true", StringComparison.OrdinalIgnoreCase)) kv["tls"] = "true";
            if (kv.TryGetValue("obfs", out var obfs))
            {
                if (obfs.Equals("wss", StringComparison.OrdinalIgnoreCase)) { kv["tls"] = "true"; kv["ws"] = "true"; }
                else if (obfs.Equals("ws", StringComparison.OrdinalIgnoreCase)) kv["ws"] = "true";
                if (kv.TryGetValue("obfs-uri", out var ou)) kv["ws-path"] = ou;
                if (kv.TryGetValue("obfs-host", out var oh2)) kv["ws-host"] = oh2;
            }
            if (kv.TryGetValue("tls-verification", out var tv) && tv.Equals("false", StringComparison.OrdinalIgnoreCase))
                kv["skip-cert-verify"] = "true";
            if (type is "vmess" or "vless" && kv.TryGetValue("password", out var pw) && !kv.ContainsKey("username"))
                kv["username"] = pw;

            var node = BuildConfProxyNode(name, type, hp.Value.Host, hp.Value.Port, kv, subId);
            if (node != null) nodes.Add(node); else skipped++;
        }
        return new ParseResult(FormatQuantumultX, nodes, skipped);
    }

    private static ProxyNode? BuildConfProxyNode(string name, string type, string server, int port,
        Dictionary<string, string> kv, string subId)
    {
        string Get(string k, string fb = "") => kv.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : fb;

        if (type is "http" or "https" or "socks5" or "socks5-tls")
        {
            var isTls = type is "https" or "socks5-tls" || Get("tls").Equals("true", StringComparison.OrdinalIgnoreCase);
            var scheme = type.StartsWith("socks5", StringComparison.Ordinal) ? "socks5" : (isTls ? "https" : "http");
            var user = Get("username", Get("_pos3"));
            var pass = Get("password", Get("_pos4"));
            var auth = string.IsNullOrEmpty(user) ? "" : $"{Uri.EscapeDataString(user)}:{Uri.EscapeDataString(pass)}@";
            var uri = $"{scheme}://{auth}{server}:{port}";
            return new ProxyNode(ProxyUriParser.StableId(subId, uri), subId, name, scheme, server, port, uri);
        }

        var outObj = new JsonObject { ["tag"] = "proxy", ["server"] = server, ["server_port"] = port };
        string normProtocol;
        switch (type)
        {
            case "ss":
            case "shadowsocks":
                normProtocol = "shadowsocks";
                var method = Get("encrypt-method", Get("method"));
                var spw = Get("password");
                if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(spw)) return null;
                outObj["type"] = "shadowsocks";
                outObj["method"] = method;
                outObj["password"] = spw;
                break;
            case "trojan":
                normProtocol = "trojan";
                var tpw = Get("password");
                if (string.IsNullOrEmpty(tpw)) return null;
                outObj["type"] = "trojan";
                outObj["password"] = tpw;
                ApplyConfTlsAndWs(kv, outObj, server, defaultTls: true);
                break;
            case "vmess":
                normProtocol = "vmess";
                var mu = Get("username", Get("uuid"));
                if (string.IsNullOrEmpty(mu)) return null;
                outObj["type"] = "vmess";
                outObj["uuid"] = mu;
                var sec = Get("method", "auto");
                outObj["security"] = sec.Equals("none", StringComparison.OrdinalIgnoreCase) ? "auto" : sec;
                ApplyConfTlsAndWs(kv, outObj, server, defaultTls: false);
                break;
            case "vless":
                normProtocol = "vless";
                var vu = Get("username", Get("uuid"));
                if (string.IsNullOrEmpty(vu)) return null;
                outObj["type"] = "vless";
                outObj["uuid"] = vu;
                outObj["packet_encoding"] = "xudp";
                ApplyConfTlsAndWs(kv, outObj, server, defaultTls: false);
                break;
            case "hysteria2":
                normProtocol = "hysteria2";
                outObj["type"] = "hysteria2";
                if (!string.IsNullOrEmpty(Get("password"))) outObj["password"] = Get("password");
                ApplyConfTlsAndWs(kv, outObj, server, defaultTls: true);
                break;
            default:
                return null;
        }
        var rawUri = ProxyUriParser.EncodeSingBoxOutboundUri(outObj, name);
        return new ProxyNode(ProxyUriParser.StableId(subId, rawUri), subId, name, normProtocol, server, port, rawUri);
    }

    private static void ApplyConfTlsAndWs(Dictionary<string, string> kv, JsonObject outObj, string server, bool defaultTls)
    {
        string Get(string k, string fb = "") => kv.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v) ? v : fb;
        if (defaultTls || Get("tls").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            var sni = Get("sni", Get("ws-host", server));
            var tls = new JsonObject { ["enabled"] = true };
            if (!string.IsNullOrEmpty(sni)) tls["server_name"] = sni;
            if (Get("skip-cert-verify").Equals("true", StringComparison.OrdinalIgnoreCase)) tls["insecure"] = true;
            outObj["tls"] = tls;
        }
        if (Get("ws").Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            var tr = new JsonObject { ["type"] = "ws", ["path"] = Get("ws-path", "/") };
            var wsHost = Get("ws-host");
            if (string.IsNullOrEmpty(wsHost))
            {
                var hdr = Get("ws-headers");
                var colon = hdr.IndexOf(':');
                if (colon > 0 && hdr[..colon].Trim().Equals("host", StringComparison.OrdinalIgnoreCase))
                    wsHost = hdr[(colon + 1)..].Trim();
            }
            if (!string.IsNullOrEmpty(wsHost))
                tr["headers"] = new JsonObject { ["Host"] = wsHost };
            outObj["transport"] = tr;
        }
    }

    private static string StripInlineComment(string line)
    {
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < line.Length) i++;
                else if (c == quote) quote = '\0';
            }
            else
            {
                if (c is '\'' or '"') quote = c;
                else if (c == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                    return line[..i];
            }
        }
        return line;
    }

    private static ParseResult ParseUriLines(string text, string subId)
    {
        var nodes = new List<ProxyNode>();
        var skipped = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l.StartsWith('#') || l.StartsWith("//", StringComparison.Ordinal)) continue;
            var node = ProxyUriParser.ParseNode(l, subId);
            if (node != null) nodes.Add(node); else skipped++;
        }
        return new ParseResult(FormatUriList, nodes, skipped);
    }

    private static bool ContainsKnownUriScheme(string s)
    {
        var lower = s.ToLowerInvariant();
        return lower.Contains("vless://", StringComparison.Ordinal)
            || lower.Contains("trojan://", StringComparison.Ordinal)
            || lower.Contains("ss://", StringComparison.Ordinal)
            || lower.Contains("hysteria2://", StringComparison.Ordinal)
            || lower.Contains("hy2://", StringComparison.Ordinal)
            || lower.Contains("vmess://", StringComparison.Ordinal)
            || lower.Contains("tuic://", StringComparison.Ordinal)
            || lower.Contains("anytls://", StringComparison.Ordinal)
            || lower.Contains("singbox://", StringComparison.Ordinal)
            || lower.Contains("socks5://", StringComparison.Ordinal)
            || lower.Contains("http://", StringComparison.Ordinal)
            || lower.Contains("https://", StringComparison.Ordinal);
    }

    private static Dictionary<string, object> ParseFlowMap(string s)
    {
        var map = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!s.StartsWith('{') || !s.EndsWith('}')) return map;
        var inner = s[1..^1].Trim();
        if (inner.Length == 0) return map;
        foreach (var entry in SplitTopLevel(inner, ','))
        {
            var colon = FindTopLevelColon(entry);
            if (colon <= 0) continue;
            var k = Unquote(entry[..colon].Trim());
            var v = entry[(colon + 1)..].Trim();
            map[k] = v.StartsWith('{') && v.EndsWith('}') ? ParseFlowMap(v) : Unquote(v);
        }
        return map;
    }

    private static List<string> SplitTopLevel(string s, char sep)
    {
        var outList = new List<string>();
        int brace = 0, bracket = 0, start = 0;
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < s.Length) i++;
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '\'' or '"') quote = c;
            else if (c == '{') brace++;
            else if (c == '}') brace--;
            else if (c == '[') bracket++;
            else if (c == ']') bracket--;
            else if (c == sep && brace == 0 && bracket == 0)
            {
                outList.Add(s[start..i]);
                start = i + 1;
            }
        }
        outList.Add(s[start..]);
        return outList;
    }

    private static int FindTopLevelColon(string s)
    {
        char quote = '\0';
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < s.Length) i++;
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '\'' or '"') quote = c;
            else if (c == ':') return i;
        }
        return -1;
    }

    private static void PutSimpleKv(Dictionary<string, object> map, string line)
    {
        var colon = FindTopLevelColon(line);
        if (colon <= 0) return;
        var k = Unquote(line[..colon].Trim());
        var v = line[(colon + 1)..].Trim();
        map[k] = v.StartsWith('{') && v.EndsWith('}') ? ParseFlowMap(v) : Unquote(v);
    }

    private static int LeadingSpaces(string s)
    {
        var n = 0;
        while (n < s.Length && s[n] is ' ' or '\t') n++;
        return n;
    }

    private static string Unquote(string s)
    {
        var t = s.Trim();
        return t.Length >= 2 && ((t[0] == '"' && t[^1] == '"') || (t[0] == '\'' && t[^1] == '\''))
            ? t[1..^1] : t;
    }

    private static string Str(Dictionary<string, object> m, string key) =>
        m.TryGetValue(key, out var v) ? (v?.ToString() ?? "").Trim() : "";

    private static bool Bool(Dictionary<string, object> m, string key) =>
        m.TryGetValue(key, out var v) && (v is true || string.Equals(v?.ToString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase));
}
