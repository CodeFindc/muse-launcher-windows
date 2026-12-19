using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class FingerprintProfileTest
{
    private sealed class MemoryKv : IKeyValueStore
    {
        private readonly Dictionary<string, object?> map = new();
        public string? GetString(string key, string? defValue) => map.TryGetValue(key, out var v) && v is string s ? s : defValue;
        public long GetLong(string key, long defValue) => map.TryGetValue(key, out var v) && v is long l ? l : defValue;
        public bool GetBoolean(string key, bool defValue) => map.TryGetValue(key, out var v) && v is bool b ? b : defValue;
        public void PutAll(IReadOnlyDictionary<string, object?> values) { foreach (var (k, v) in values) map[k] = v; }
        public void PutString(string key, string? value) => map[key] = value;
        public void PutLong(string key, long value) => map[key] = value;
        public void PutBoolean(string key, bool value) => map[key] = value;
    }

    [Fact]
    public void GenerateSeed_Produces12LowercaseHexChars()
    {
        var seen = new HashSet<string>();
        for (var i = 0; i < 32; i++)
        {
            var s = FingerprintProfile.GenerateSeed();
            Assert.Equal(12, s.Length);
            Assert.All(s, c => Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));
            seen.Add(s);
        }
        Assert.True(seen.Count >= 30);
    }

    [Theory]
    [InlineData("America/Los_Angeles", "America/Los_Angeles")]
    [InlineData("  Asia/Tokyo  ", "Asia/Tokyo")]
    [InlineData("America/Argentina/Buenos_Aires", "America/Argentina/Buenos_Aires")]
    [InlineData("", "")]
    [InlineData("UTC", "")]
    [InlineData("Asia/Tokyo';alert(1)//", "")]
    [InlineData("not a timezone", "")]
    public void NormalizeTimezone_ValidatesStrictIanaFormat(string input, string expected)
    {
        Assert.Equal(expected, FingerprintProfile.NormalizeTimezone(input));
    }

    [Theory]
    [InlineData("en-us", "en-US")]
    [InlineData("zh_cn", "zh-CN")]
    [InlineData("ja-JP", "ja-JP")]
    [InlineData("zh-hant-tw", "zh-Hant-TW")]
    [InlineData("fr", "fr")]
    [InlineData("", "")]
    [InlineData("en-US;q=0.9", "")]
    [InlineData("en/US", "")]
    public void NormalizeLanguage_NormalizesBcp47CaseAndRejectsInvalid(string input, string expected)
    {
        Assert.Equal(expected, FingerprintProfile.NormalizeLanguage(input));
    }

    [Theory]
    [InlineData("128", "128.0.6613.120")]
    [InlineData("131", "131.0.6778.200")]
    [InlineData("134", "134.0.6998.88")]
    public void BuildChromiumBrands_ProducesThreeBrandsWithGrease(string major, string full)
    {
        var brands = FingerprintProfile.BuildChromiumBrands(major, full);
        Assert.Equal(3, brands.Count);
        Assert.Contains(brands, b => b.Brand == "Chromium" && b.MajorVersion == major && b.FullVersion == full);
        Assert.Contains(brands, b => b.Brand == "Google Chrome" && b.MajorVersion == major && b.FullVersion == full);
        Assert.Single(brands, b => b.Brand.StartsWith("Not", StringComparison.Ordinal) && b.Brand.EndsWith("Brand", StringComparison.Ordinal));
    }

    [Fact]
    public void Resolve_IsDeterministic_ConsistentForDesktopWindows_AndStripsEdgeToken()
    {
        var realEdgeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.6943.54 Safari/537.36 Edg/133.0.3065.59";
        var p1 = FingerprintProfile.Resolve(1, "abcdef012345", realEdgeUa, "Asia/Tokyo", "ja-JP", spoofDevice: true);
        var p2 = FingerprintProfile.Resolve(1, "abcdef012345", realEdgeUa, "Asia/Tokyo", "ja-JP", spoofDevice: true);
        var p3 = FingerprintProfile.Resolve(2, "998877665544", realEdgeUa, "America/New_York", "en-US", spoofDevice: true);

        Assert.Equal(p1.OsLabel, p2.OsLabel);
        Assert.Equal(p1.PlatformVersion, p2.PlatformVersion);
        Assert.Equal(p1.HardwareConcurrency, p2.HardwareConcurrency);
        Assert.Equal(p1.DeviceMemory, p2.DeviceMemory);
        Assert.Equal(p1.CanvasNoiseSeed, p2.CanvasNoiseSeed);
        Assert.Equal(p1.AudioNoiseBias, p2.AudioNoiseBias);
        Assert.Equal("133", p1.ChromeMajor);
        Assert.Equal("133.0.6943.54", p1.ChromeFull);
        Assert.Equal("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/133.0.0.0 Safari/537.36", p1.UserAgent);
        Assert.DoesNotContain("Edg/", p1.UserAgent);
        Assert.Contains(p1.HardwareConcurrency, new[] { 4, 8, 12, 16 });
        Assert.Contains(p1.DeviceMemory, new[] { 4, 8 });
        if (p1.HardwareConcurrency >= 12) Assert.Equal(8, p1.DeviceMemory);
        Assert.NotEqual(p1.CanvasNoiseSeed, p3.CanvasNoiseSeed);
    }

    [Fact]
    public void BuildCdpUserAgentOverrideParamsJson_ProducesValidDesktopMetadata()
    {
        var realUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.6834.110 Safari/537.36 Edg/132.0.0.0";
        var spoofed = FingerprintProfile.Resolve(5, "112233445566", realUa, "Europe/London", "en-GB", spoofDevice: true);
        var json = spoofed.BuildCdpUserAgentOverrideParamsJson(realUa);
        Assert.NotNull(json);
        using (var doc = JsonDocument.Parse(json!))
        {
            var root = doc.RootElement;
            Assert.Equal(spoofed.UserAgent, root.GetProperty("userAgent").GetString());
            Assert.Equal("en-GB,en;q=0.9", root.GetProperty("acceptLanguage").GetString());
            Assert.Equal("Win32", root.GetProperty("platform").GetString());
            var meta = root.GetProperty("userAgentMetadata");
            Assert.Equal("Windows", meta.GetProperty("platform").GetString());
            Assert.Equal("x86", meta.GetProperty("architecture").GetString());
            Assert.Equal("64", meta.GetProperty("bitness").GetString());
            Assert.False(meta.GetProperty("mobile").GetBoolean());
            Assert.False(meta.GetProperty("wow64").GetBoolean());
            Assert.Equal(3, meta.GetProperty("brands").GetArrayLength());
            Assert.Equal(3, meta.GetProperty("fullVersionList").GetArrayLength());
        }

        // 未开启指纹隔离、仅设账号语言时：保留真实 WebView2 UA，仅覆盖 acceptLanguage，不伪造 userAgentMetadata
        var langOnly = FingerprintProfile.Resolve(5, "112233445566", realUa, "", "ja-JP", spoofDevice: false);
        var langJson = langOnly.BuildCdpUserAgentOverrideParamsJson(realUa);
        Assert.NotNull(langJson);
        using (var doc2 = JsonDocument.Parse(langJson!))
        {
            Assert.Equal(realUa, doc2.RootElement.GetProperty("userAgent").GetString());
            Assert.Equal("ja-JP,ja;q=0.9", doc2.RootElement.GetProperty("acceptLanguage").GetString());
            Assert.False(doc2.RootElement.TryGetProperty("userAgentMetadata", out _));
        }

        // 全部关闭时返回 null
        var off = FingerprintProfile.Resolve(5, "112233445566", realUa, "", "", spoofDevice: false);
        Assert.Null(off.BuildCdpUserAgentOverrideParamsJson(realUa));
    }

    [Fact]
    public void BuildDocumentStartScript_HandlesDisabled_JsTzFallback_AndNativeCdpTz()
    {
        var off = FingerprintProfile.Resolve(1, "aa11bb22cc33", null, "", "", spoofDevice: false);
        Assert.Equal("", FingerprintProfile.BuildDocumentStartScript(off, blockWebRtcLeak: false));

        var full = FingerprintProfile.Resolve(1, "aa11bb22cc33", null, "America/Los_Angeles", "en-US", spoofDevice: true);
        var jsFallback = FingerprintProfile.BuildDocumentStartScript(full, blockWebRtcLeak: true, hasPlainHttpProxy: true, nativeCdpTzApplied: false);
        Assert.NotEmpty(jsFallback);
        Assert.Contains("platform:'Windows'", jsFallback);
        Assert.Contains("mobile:false", jsFallback);
        Assert.Contains("hardwareConcurrency", jsFallback);
        Assert.Contains("deviceMemory", jsFallback);
        Assert.Contains("OffscreenCanvas", jsFallback);
        Assert.Contains("AnalyserNode", jsFallback);
        Assert.Contains("BatteryManager", jsFallback);
        Assert.Contains("SpeechSynthesis", jsFallback);
        Assert.Contains("RTCPeerConnection", jsFallback);
        Assert.Contains("PatchedWorker", jsFallback);
        Assert.Contains("tz:'America/Los_Angeles'", jsFallback);
        Assert.Contains("lang:'en-US'", jsFallback);
        Assert.DoesNotContain("platform:'Android'", jsFallback);

        // 当 CDP 原生时区已生效时，CFG.tz 置空以跳过 JS Date Proxy
        var jsCdpTz = FingerprintProfile.BuildDocumentStartScript(full, blockWebRtcLeak: true, hasPlainHttpProxy: false, nativeCdpTzApplied: true);
        Assert.Contains("tz:''", jsCdpTz);
        Assert.Contains("lang:'en-US'", jsCdpTz);
    }

    [Fact]
    public void RegionHelpers_FormatAcceptLanguageAndGuessCountry()
    {
        Assert.Equal("en-US,en;q=0.9", FingerprintProfile.FormatAcceptLanguage("en-US"));
        Assert.Equal("zh-CN,zh;q=0.9", FingerprintProfile.ResolveEffectiveAcceptLanguage("zh_cn", "en"));
        Assert.Equal("en-US,en;q=0.9", FingerprintProfile.ResolveEffectiveAcceptLanguage("", "en"));

        var (jpTz, jpLang) = FingerprintProfile.GuessRegionFromCountryCode("JP");
        Assert.Equal("Asia/Tokyo", jpTz);
        Assert.Equal("ja-JP", jpLang);

        var (usTz, usLang) = FingerprintProfile.GuessRegionFromCountryCode("us");
        Assert.Equal("America/Los_Angeles", usTz);
        Assert.Equal("en-US", usLang);

        Assert.Equal("日本 (Tokyo)", FingerprintProfile.LabelForTimezone("Asia/Tokyo", isChinese: true));
        Assert.Equal("Japan (Tokyo)", FingerprintProfile.LabelForTimezone("Asia/Tokyo", isChinese: false));
    }

    [Fact]
    public void AccountJsonCodec_And_AccountsStore_PersistFingerprintFieldsAndToggle()
    {
        var kv = new MemoryKv();
        var store1 = new AccountsStore(kv);
        Assert.False(store1.IsFingerprintIsolationEnabled());
        store1.SetFingerprintIsolationEnabled(true);

        var created = store1.AddDefault("http://127.0.0.1:7890");
        Assert.Equal(12, created.FpSeed.Length);
        created.FpTimezone = "Asia/Singapore";
        created.FpLanguage = "en-US";
        store1.Update(created);

        var imported = store1.AppendImported(new[]
        {
            new Account(1, "导入号")
            {
                FpSeed = "deadbeef1234",
                FpTimezone = "Europe/Berlin",
                FpLanguage = "de-DE",
            },
        });
        Assert.Single(imported);

        var store2 = new AccountsStore(kv);
        Assert.True(store2.IsFingerprintIsolationEnabled());
        var a1 = store2.FindById(created.Id)!;
        Assert.Equal(created.FpSeed, a1.FpSeed);
        Assert.Equal("Asia/Singapore", a1.FpTimezone);
        Assert.Equal("en-US", a1.FpLanguage);

        var a2 = store2.FindById(imported[0].Id)!;
        Assert.Equal("deadbeef1234", a2.FpSeed);
        Assert.Equal("Europe/Berlin", a2.FpTimezone);
        Assert.Equal("de-DE", a2.FpLanguage);

        // 旧版 JSON 缺省 fp 字段必须兼容
        var legacy = AccountJsonCodec.FromJsonOrNull("[{\"id\":9,\"name\":\"legacy\"}]")!;
        Assert.Single(legacy);
        Assert.Equal("", legacy[0].FpSeed);
        Assert.Equal("", legacy[0].FpTimezone);
        Assert.Equal("", legacy[0].FpLanguage);
    }

    [Fact]
    public void CredentialArchive_RoundTripsFingerprintFields_AndKeepsLegacyV1Compatible()
    {
        var bundle = new CredentialBundle
        {
            Accounts =
            [
                new CredentialAccount
                {
                    Name = "FP号",
                    Avatar = "F",
                    Proxy = "",
                    FpSeed = "cafe1234babe",
                    FpTimezone = "Asia/Tokyo",
                    FpLanguage = "ja-JP",
                    CookiesCaptured = false,
                },
            ],
        };
        var enc = CredentialArchive.Encrypt(bundle, "test-passphrase-123");
        var dec = CredentialArchive.Decrypt(enc, "test-passphrase-123");
        var acct = Assert.Single(dec.Accounts);
        Assert.Equal("cafe1234babe", acct.FpSeed);
        Assert.Equal("Asia/Tokyo", acct.FpTimezone);
        Assert.Equal("ja-JP", acct.FpLanguage);
    }

    [Fact]
    public void EarlyNetworkSpyAndBlobHook_EnforceTopFrameAndMuseHostGuard()
    {
        var spy = MergedPoolBridgeHelper.BuildEarlyNetworkSpyScript();
        Assert.Contains("window!==window.top", spy);
        Assert.Contains("h!=='muse.ai'&&!h.endsWith('.muse.ai')", spy);

        var blob = MuseAvatarHelper.BuildEarlyBlobHookScript();
        Assert.Contains("window!==window.top", blob);
        Assert.Contains("h!=='muse.ai'&&!h.endsWith('.muse.ai')", blob);
    }

    [Fact]
    public async Task SingBoxInstallFromArchive_VerifiesSha256AndPeHeaderAtomically()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "MuseSbTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            byte[] MakeZip(byte[] exePayload, string entryName = "sing-box-1.14.9-windows-amd64/sing-box.exe")
            {
                using var ms = new MemoryStream();
                using (var za = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var e = za.CreateEntry(entryName);
                    using var es = e.Open();
                    es.Write(exePayload, 0, exePayload.Length);
                }
                return ms.ToArray();
            }

            var fakePe = new byte[128];
            fakePe[0] = (byte)'M';
            fakePe[1] = (byte)'Z';
            var goodZip = MakeZip(fakePe);
            var goodHash = Convert.ToHexString(SHA256.HashData(goodZip)).ToLowerInvariant();
            var dest = Path.Combine(tempRoot, "sing-box.exe");

            // 1. 错误 SHA-256 必须拒绝且不落盘
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                SingBoxProcessBridge.InstallFromArchiveAsync(
                    new MemoryStream(goodZip),
                    new string('0', 64),
                    dest));
            Assert.False(File.Exists(dest));

            // 2. 非 PE（无 MZ 头）即使 SHA-256 匹配也必须拒绝
            var badExeZip = MakeZip("not-a-pe-binary"u8.ToArray());
            var badExeHash = Convert.ToHexString(SHA256.HashData(badExeZip)).ToLowerInvariant();
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                SingBoxProcessBridge.InstallFromArchiveAsync(
                    new MemoryStream(badExeZip),
                    badExeHash,
                    dest));
            Assert.False(File.Exists(dest));

            // 3. 合法 SHA-256 + PE MZ 头成功原子落盘
            var installed = await SingBoxProcessBridge.InstallFromArchiveAsync(
                new MemoryStream(goodZip),
                goodHash,
                dest);
            Assert.Equal(Path.GetFullPath(dest), installed);
            Assert.True(File.Exists(dest));
            Assert.Equal(fakePe, await File.ReadAllBytesAsync(dest));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class FakeInProcessMuseBox : IMuseBoxNativeEngine
    {
        private readonly Dictionary<long, TcpListener> listeners = new();
        private long nextHandle = 1;
        public List<long> StoppedHandles { get; } = new();
        public int StopAllCalls { get; private set; }
        public bool IsAvailable => true;
        public string? LoadedPath => "C:\\synthetic\\muse_box.dll";
        public string? GetVersion() => "1.14.9-test";

        public long Start(string configJson)
        {
            using var doc = JsonDocument.Parse(configJson);
            var port = doc.RootElement.GetProperty("inbounds")[0].GetProperty("listen_port").GetInt32();
            var ln = new TcpListener(IPAddress.Loopback, port);
            ln.Start();
            var id = nextHandle++;
            listeners[id] = ln;
            return id;
        }

        public void Stop(long handle)
        {
            StoppedHandles.Add(handle);
            if (listeners.Remove(handle, out var ln)) ln.Stop();
        }

        public void StopAll()
        {
            StopAllCalls++;
            foreach (var ln in listeners.Values) ln.Stop();
            listeners.Clear();
        }
    }

    [Fact]
    public async Task SingBoxProcessBridge_UsesInProcessMuseBoxEngineWhenAvailable()
    {
        var fake = new FakeInProcessMuseBox();
        MuseBoxNativeBridge.SetEngineForTests(fake);
        try
        {
            Assert.True(SingBoxProcessBridge.IsKernelAvailable());
            Assert.Equal("1.14.9-test", MuseBoxNativeBridge.GetVersion());

            await using var bridge = await SingBoxProcessBridge.StartAsync(
                "trojan://secretpass@example.com:443?sni=example.com#NodeA");
            Assert.True(bridge.IsInProcess);
            Assert.True(bridge.Port > 0);
            Assert.Equal($"http://127.0.0.1:{bridge.Port}/", bridge.Address.ToString());

            await bridge.DisposeAsync();
            Assert.Contains(1L, fake.StoppedHandles);

            SingBoxProcessBridge.KillAllLiveProcesses();
            Assert.Equal(1, fake.StopAllCalls);
        }
        finally
        {
            MuseBoxNativeBridge.SetEngineForTests(null);
        }
    }
}
