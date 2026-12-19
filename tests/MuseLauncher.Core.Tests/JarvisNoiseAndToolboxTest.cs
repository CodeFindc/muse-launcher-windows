using System.Security.Cryptography;
using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class JarvisNoiseAndToolboxTest : IDisposable
{
    private readonly string tempDir;

    public JarvisNoiseAndToolboxTest()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "MuseWinSyncTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        HatchNativeChannel.EvictIdleConnections(forceAll: true);
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private sealed class MemoryProtector : ISecretProtector
    {
        public bool FailProtect { get; set; }
        public bool FailUnprotect { get; set; }

        public string? Protect(string plainText)
        {
            if (FailProtect) return null;
            return "MEMENC:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText));
        }

        public string? Unprotect(string protectedText)
        {
            if (FailUnprotect || !protectedText.StartsWith("MEMENC:", StringComparison.Ordinal)) return null;
            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedText["MEMENC:".Length..]));
        }
    }

    [Fact]
    public void X25519_MatchesOfficialRfc7748Section61TestVectors()
    {
        // RFC 7748 Section 6.1 Alice & Bob key exchange vector
        var alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        var alicePubExpected = "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a";
        var bobPriv = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
        var bobPubExpected = "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f";
        var sharedExpected = "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742";

        var alicePub = NoiseXX.X25519.ScalarMultBase(alicePriv);
        var bobPub = NoiseXX.X25519.ScalarMultBase(bobPriv);
        Assert.Equal(alicePubExpected, Convert.ToHexString(alicePub).ToLowerInvariant());
        Assert.Equal(bobPubExpected, Convert.ToHexString(bobPub).ToLowerInvariant());

        var shared1 = NoiseXX.X25519.ScalarMult(alicePriv, bobPub);
        var shared2 = NoiseXX.X25519.ScalarMult(bobPriv, alicePub);
        Assert.Equal(sharedExpected, Convert.ToHexString(shared1).ToLowerInvariant());
        Assert.Equal(sharedExpected, Convert.ToHexString(shared2).ToLowerInvariant());
    }

    [Fact]
    public void NoiseXX_FullInitiatorResponderHandshakeAndCipherNonceSafety()
    {
        var initiator = new NoiseXX();
        var responder = new NoiseXX();

        var msg1Payload = new byte[34];
        msg1Payload[0] = 0x0a;
        msg1Payload[1] = 0x20;
        Array.Copy(NoiseXX.RandomBytes(32), 0, msg1Payload, 2, 32);

        var m1 = initiator.WriteMessage1(msg1Payload);
        Assert.Equal(66, m1.Length);
        var r1 = responder.ReadMessage1(m1);
        Assert.Equal(msg1Payload, r1);

        var attest = Encoding.UTF8.GetBytes("server-attestation-payload");
        var m2 = responder.WriteMessage2(attest);
        var r2 = initiator.ReadMessage2(m2);
        Assert.Equal(attest, r2);

        var m3 = initiator.WriteMessage3(Array.Empty<byte>());
        Assert.Equal(64, m3.Length);
        var r3 = responder.ReadMessage3(m3);
        Assert.Empty(r3);

        var (iSend, iRecv) = initiator.Split();
        var (rRecv, rSend) = responder.Split();

        for (var i = 0; i < 32; i++)
        {
            var plain = Encoding.UTF8.GetBytes($"chunk-{i}-" + new string('x', i * 19));
            var ct = iSend.EncryptWithAd(Array.Empty<byte>(), plain);
            var dec = rRecv.DecryptWithAd(Array.Empty<byte>(), ct);
            Assert.Equal(plain, dec);
        }

        // 篡改密文认证失败时绝不能推进接收端 nonce
        var validPlain = Encoding.UTF8.GetBytes("after-tamper-ok");
        var validCt = rSend.EncryptWithAd(Array.Empty<byte>(), validPlain);
        var tampered = (byte[])validCt.Clone();
        tampered[0] ^= 0x5A;
        Assert.ThrowsAny<CryptographicException>(() => iRecv.DecryptWithAd(Array.Empty<byte>(), tampered));
        Assert.Equal(0L, iRecv.Nonce);

        var recovered = iRecv.DecryptWithAd(Array.Empty<byte>(), validCt);
        Assert.Equal(validPlain, recovered);
        Assert.Equal(1L, iRecv.Nonce);

        iSend.Dispose();
        iRecv.Dispose();
        rSend.Dispose();
        rRecv.Dispose();
    }

    [Fact]
    public void NativeNoiseProto_RoundTripsHeadersContentLengthAndScalesTimeout()
    {
        var raw = NativeNoiseClient.Proto.WriteApplicationResponse(
            200,
            [("Content-Length", "104857600"), ("Content-Type", "application/octet-stream")],
            Encoding.UTF8.GetBytes("hello"),
            endBody: false);
        var parsed = NativeNoiseClient.Proto.ReadApplicationResponse(raw);
        Assert.Equal(200, parsed.Status);
        Assert.Equal(104857600L, parsed.ContentLength);
        Assert.Equal("hello", Encoding.UTF8.GetString(parsed.Body));
        Assert.False(parsed.EndBody);

        Assert.True(NativeNoiseClient.ComputeStreamTotalTimeoutMs(250L * 1024 * 1024) > 120_000L);
        Assert.Equal(30L * 60 * 1000, NativeNoiseClient.ComputeStreamTotalTimeoutMs(10L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void HatchPool_BusyExpiredConnDoesNotSpinAndRetiredOrphanCloses()
    {
        var ch = new HatchNativeChannel(
            "https://hatch.metaaivm.com/", "41ad16c5.metaaivm.com",
            "eyJtesttoken1234567890", "UA", "41ad16c5-7041-489f-b852-862d2ccf2e1d", "notary1");

        var pcA = ch.AcquirePooled();
        Assert.Equal(1, Volatile.Read(ref pcA.InUse));
        Volatile.Write(ref pcA.LastUsedAt, Environment.TickCount64 - HatchNativeChannel.PoolIdleTtlMs - 30_000L);

        var pcB = ch.AcquirePooled();
        Assert.Same(pcA, pcB);
        Assert.Equal(2, Volatile.Read(ref pcA.InUse));

        ch.ReleasePooled(pcA, drop: true);
        Assert.True(pcA.Retired);
        Assert.Equal(1, Volatile.Read(ref pcA.InUse));
        Assert.Equal(0, Volatile.Read(ref pcA.Client.CloseCount));
        Assert.Empty(HatchNativeChannel.ConnPool);

        ch.ReleasePooled(pcB, drop: false);
        Assert.Equal(0, Volatile.Read(ref pcA.InUse));
        Assert.Equal(1, Volatile.Read(ref pcA.Client.CloseCount));
    }

    [Fact]
    public void JarvisFsClient_ValidatesUrlsFilenamesAndSocks5hProxy()
    {
        Assert.Equal("https://vm-1.ecto1usercontent.com/abc/",
            JarvisFsClient.JarvisHttpBaseUrl("wss://vm-1.ecto1usercontent.com/gateway/abc/ws"));
        Assert.Equal("https://hatch.metaaivm.com/",
            JarvisFsClient.JarvisHttpBaseUrl("wss://hatch.metaaivm.com/v1/noise?vm_id=41ad16c5-7041-489f-b852-862d2ccf2e1d"));
        Assert.Null(JarvisFsClient.JarvisHttpBaseUrl("http://vm-1.ecto1usercontent.com/"));
        Assert.Null(JarvisFsClient.JarvisHttpBaseUrl("ws://vm-1.ecto1usercontent.com/gateway/ws"));
        Assert.False(JarvisFsClient.IsValidFsBaseUrl("https://muse.ai/"));
        Assert.True(JarvisFsClient.IsValidFsBaseUrl("https://hatch.metaaivm.com/"));

        Assert.Equal("工作报告 2026.pdf", JarvisFsClient.SanitizeRenameFilename("  工作报告 2026.pdf  "));
        Assert.Equal("", JarvisFsClient.SanitizeRenameFilename("../evil.txt"));
        Assert.Equal("", JarvisFsClient.SanitizeRenameFilename("a/b.txt"));
        Assert.Equal("", JarvisFsClient.SanitizeRenameFilename("a\\b.txt"));
        Assert.Equal("", JarvisFsClient.SanitizeRenameFilename(".."));

        Assert.DoesNotContain("..", JarvisFsClient.SanitizeFilename("a.txt/../../evil"));

        var socks5h = ProxyConfiguration.Parse("socks5h://u1:p1@127.0.0.1:1080");
        Assert.NotNull(socks5h);
        Assert.Equal(ProxyProtocol.Socks5, socks5h!.Protocol);
    }

    [Fact]
    public void JarvisSessionStore_EncryptsSecretsEnforcesAllowlistsAndGeneratesSafeScript()
    {
        var prot = new MemoryProtector();
        var store = new JarvisSessionStore(Path.Combine(tempDir, "jarvis"), prot);
        var fakeJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2bV9pZCI6IjEyMyJ9.sig";

        // 第三方域名与预览沙箱域绝不能写入 VM 身份
        Assert.False(JarvisSessionStore.IsAllowedAutoCaptureHost("attacker.com"));
        Assert.False(JarvisSessionStore.IsAllowedVmIdentityHost("vm-1.ecto1usercontent.com"));
        Assert.False(JarvisSessionStore.IsAllowedVmIdentityHost("preview.metaaiusercontent.com"));
        Assert.True(JarvisSessionStore.IsAllowedVmIdentityHost("hatch.metaaivm.com"));
        Assert.False(JarvisSessionStore.IsValidVmId("../evil-1234"));
        Assert.True(JarvisSessionStore.IsValidVmId("41ad16c5-7041-489f-b852-862d2ccf2e1d"));

        store.CaptureFromJsHook(1, "wss://attacker.com/v1/noise?vm_id=41ad16c5-7041-489f-b852-862d2ccf2e1d&auth_token=" + fakeJwt, fakeJwt, "");
        Assert.Equal("", store.Load(1).BaseUrl);
        Assert.Equal("", store.Load(1).VmId);

        store.CaptureFromNativeRequest(1,
            "wss://hatch.metaaivm.com/v1/noise?vm_id=41ad16c5-7041-489f-b852-862d2ccf2e1d&auth_token=" + fakeJwt + "&notary_token=notary_secret_val",
            null);
        var c = store.Load(1);
        Assert.Equal("https://hatch.metaaivm.com/", c.BaseUrl);
        Assert.Equal("41ad16c5-7041-489f-b852-862d2ccf2e1d", c.VmId);
        Assert.Equal(fakeJwt, c.NoiseToken);
        Assert.Equal("notary_secret_val", c.NotaryToken);

        // 磁盘文件绝不能含明文 JWT 或 notary_token
        var rawDisk = File.ReadAllText(Path.Combine(tempDir, "jarvis", "jarvis_acct_1.json"));
        Assert.DoesNotContain(fakeJwt, rawDisk);
        Assert.DoesNotContain("notary_secret_val", rawDisk);
        Assert.Contains("MEMENC:", rawDisk);

        var js = JarvisSessionStore.BuildAutoCaptureScript();
        Assert.Contains("if(h!=='muse.ai'&&!h.endsWith('.muse.ai'))return;", js);
        Assert.Contains("window.self!==window.top", js);
        Assert.Contains("event-stream", js);
        Assert.Contains("metaaivm", js);
        Assert.DoesNotContain("meta aivm", js);
        Assert.Contains("addEventListener('message'", js);
        Assert.Contains("jarvis_state:", js);
        Assert.Contains("absorbVmList", js);
        Assert.Contains("vm_auth_token", js);
        Assert.Contains("/hatch/fetch_vms?notary_token=true", js);
        Assert.DoesNotContain("window.__museJarvisApplySavedState", js);
        // 悬浮上传条默认隐藏，仅按需或存在待发附件时展示
        Assert.Contains("barOpen:false", js);
        Assert.Contains("window.__museJarvisToggleUploadBar", js);
        Assert.Contains("window.__museJarvisSetUploadBarOpen", js);
        Assert.DoesNotContain("hiddenChatUi:false", js);
    }

    [Fact]
    public void ToolboxStore_EscapesCurlPosixSafelyAndProtectsEncryptedNotes()
    {
        Assert.Equal("'https://a.com/?q='\\''x'\\'''", ToolboxStore.ShellSingleQuote("https://a.com/?q='x'"));
        var curl = ToolboxStore.BuildCurlCommand("POST", "https://a.com/x?p='1'",
            new Dictionary<string, string> { ["Cookie"] = "s='abc'" });
        Assert.Contains("curl -X POST 'https://a.com/x?p='\\''1'\\'''", curl);
        Assert.Contains("-H 'Cookie: s='\\''abc'\\'''", curl);

        var prot = new MemoryProtector();
        var tb = new ToolboxStore(Path.Combine(tempDir, "tb"), prot);
        Assert.True(tb.TrySaveNotes([new ToolboxStore.NoteItem { Title = "秘钥备忘", Content = "hello-secret" }]));
        var encFile = File.ReadAllText(Path.Combine(tempDir, "tb", "shared_notes.enc"));
        Assert.DoesNotContain("hello-secret", encFile);

        var loaded = tb.LoadNotes();
        Assert.False(loaded.DecryptFailed);
        Assert.Single(loaded.Notes);
        Assert.Equal("hello-secret", loaded.Notes[0].Content);

        // 加密器失败时必须返回 false 且不破坏原密文文件
        prot.FailProtect = true;
        Assert.False(tb.TrySaveNotes([]));
        prot.FailProtect = false;
        Assert.Equal("hello-secret", tb.LoadNotes().Notes[0].Content);

        // 解密失败必须报告 DecryptFailed = true
        prot.FailUnprotect = true;
        Assert.True(tb.LoadNotes().DecryptFailed);
    }
}
