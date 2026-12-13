using System.Text;
using System.Text.Json.Nodes;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class ProxySubscriptionAndAvatarTest
{
    private const string VlessRealityUri =
        "vless://11111111-1111-1111-1111-111111111111@us.example.com:443"
        + "?encryption=none&flow=xtls-rprx-vision&security=reality"
        + "&sni=www.microsoft.com&fp=chrome&pbk=PUBKEY123456&sid=01ab#US-Reality-01";

    private const string Hy2Uri =
        "hy2://hy2pass@kr.example.com:8443?sni=kr.example.com&obfs=salamander&obfs-password=obfspw#KR-Hy2";

    private sealed class FakeKv : IKeyValueStore
    {
        public readonly Dictionary<string, object?> M = new();
        public string? GetString(string key, string? defValue) => M.TryGetValue(key, out var v) && v is string s ? s : defValue;
        public long GetLong(string key, long defValue) => M.TryGetValue(key, out var v) && v is long l ? l : defValue;
        public bool GetBoolean(string key, bool defValue) => M.TryGetValue(key, out var v) && v is bool b ? b : defValue;
        public void PutAll(IReadOnlyDictionary<string, object?> values) { foreach (var (k, v) in values) M[k] = v; }
        public void PutString(string key, string? value) => M[key] = value;
        public void PutLong(string key, long value) => M[key] = value;
        public void PutBoolean(string key, bool value) => M[key] = value;
    }

    [Fact]
    public void ParseVlessReality_BuildsValidSingBoxConfigWithoutTun()
    {
        var node = ProxyUriParser.ParseNode(VlessRealityUri, "sub1");
        Assert.NotNull(node);
        Assert.Equal("vless", node!.Protocol);
        Assert.Equal("VLESS", node.ProtocolDisplayLabel);
        Assert.Equal("US-Reality-01", node.DisplayName);

        var json = SingBoxConfigBuilder.BuildJson(VlessRealityUri, 18080);
        Assert.DoesNotContain("\"type\":\"tun\"", json);
        var root = JsonNode.Parse(json)!.AsObject();
        var in0 = root["inbounds"]!.AsArray()[0]!.AsObject();
        Assert.Equal("mixed", in0["type"]!.GetValue<string>());
        Assert.Equal("127.0.0.1", in0["listen"]!.GetValue<string>());
        Assert.Equal(18080, in0["listen_port"]!.GetValue<int>());

        var out0 = root["outbounds"]!.AsArray()[0]!.AsObject();
        Assert.Equal("vless", out0["type"]!.GetValue<string>());
        Assert.Equal("PUBKEY123456", out0["tls"]!["reality"]!["public_key"]!.GetValue<string>());
    }

    [Fact]
    public void ParseNativeSingBoxJsonSubscription_PreservesAllFields()
    {
        var subJson = """
        {
          "outbounds": [
            {"type": "direct", "tag": "direct"},
            {"type": "selector", "tag": "auto", "outbounds": ["WG-Home"]},
            {"type": "wireguard", "tag": "WG-Home", "server": "5.6.7.8", "server_port": 51820, "private_key": "priv", "peer_public_key": "pub"}
          ]
        }
        """;
        var res = SubscriptionParser.Parse(subJson, "sub-sb");
        Assert.Equal(SubscriptionParser.FormatSingBox, res.Format);
        Assert.Single(res.Nodes);
        Assert.Equal("WG-Home", res.Nodes[0].DisplayName);
        Assert.Equal("WG", res.Nodes[0].ProtocolDisplayLabel);

        var restored = ProxyUriParser.ToSingBoxOutbound(res.Nodes[0].RawUri);
        Assert.Equal("wireguard", restored["type"]!.GetValue<string>());
        Assert.Equal("priv", restored["private_key"]!.GetValue<string>());
    }

    [Fact]
    public void ParseClashYamlAndBase64_MatchesAndSyncsAccounts()
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(VlessRealityUri + "\n" + Hy2Uri));
        var parsed = SubscriptionParser.Parse(b64, "subA");
        Assert.Equal(2, parsed.Nodes.Count);

        var subKv = new FakeKv();
        var acctKv = new FakeKv();
        var subStore = new ProxySubscriptionStore(subKv);
        var acctStore = new AccountsStore(acctKv);

        var sub = new ProxySubscription("subA", "主力订阅", "https://example.com/sub", 1000, parsed.Nodes.Count, parsed.Format, "");
        subStore.UpsertSubscription(sub, parsed.Nodes);

        var matched = subStore.SearchNodes("us vless", "subA");
        Assert.Single(matched);
        Assert.Equal("US-Reality-01", matched[0].DisplayName);

        var acct = acctStore.AddDefault();
        acct.Proxy = matched[0].RawUri;
        acct.ProxySubId = "subA";
        acct.ProxyNodeName = "US-Reality-01";
        acctStore.Update(acct);

        var updatedParsed = SubscriptionParser.Parse(VlessRealityUri.Replace(":443?", ":8443?"), "subA");
        subStore.UpsertSubscription(sub, updatedParsed.Nodes);
        var synced = subStore.SyncBoundAccounts(acctStore, "subA");
        Assert.Equal(1, synced);
        Assert.Contains(":8443?", acctStore.FindById(acct.Id)!.Proxy);
    }

    [Fact]
    public void MuseAvatarHelper_ParsesAndDecodesDataUrl()
    {
        var script = MuseAvatarHelper.BuildExtractScript();
        Assert.Contains("window.chrome.webview.postMessage", script);
        Assert.Contains("data-hatch-media-owner", script);
        Assert.Contains("data-hatch-avatar-slot", script);
        var sample = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A };
        var fakeMp4 = new byte[] { 0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p' };
        var json = "{\"__museAvatar\":true,\"sig\":\"VIDEO|blob:https://muse.ai/19c5768a|\","
            + "\"videoUrl\":\"\",\"videoDataUrl\":\"data:video/mp4;base64," + Convert.ToBase64String(fakeMp4) + "\","
            + "\"videoMime\":\"video/mp4\",\"currentTimeMs\":1240,\"transitionMs\":500,"
            + "\"dataUrl\":\"data:image/png;base64," + Convert.ToBase64String(sample) + "\","
            + "\"url\":\"https://muse.ai/a.png\"}";
        var payload = MuseAvatarHelper.ParsePayload(json);
        Assert.NotNull(payload);
        Assert.Equal(1240, payload!.CurrentTimeMs);
        Assert.Equal(500, payload.TransitionMs);
        var vidBytes = MuseAvatarHelper.DecodeDataUrlVideo(payload.VideoDataUrl);
        Assert.Equal(fakeMp4, vidBytes);
        var bytes = MuseAvatarHelper.DecodeDataUrlPng(payload.DataUrl);
        Assert.Equal(sample, bytes);
    }
}
