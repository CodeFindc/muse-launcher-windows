using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public class MuseFilesNodeTest : IDisposable
{
    private readonly string tempRoot;
    private readonly string homeDir;
    private readonly string trashDir;
    private readonly string museDataDir;
    private readonly LocalFilesNodeConfig config = new();
    private readonly LocalFilesPolicy policy;
    private readonly LocalFilesCommandEngine engine;

    public MuseFilesNodeTest()
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "muse_files_test_" + Guid.NewGuid().ToString("N"));
        homeDir = Path.Combine(tempRoot, "UserHome");
        trashDir = Path.Combine(tempRoot, "Trash");
        museDataDir = Path.Combine(tempRoot, "MuseData");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(trashDir);
        Directory.CreateDirectory(museDataDir);

        policy = new LocalFilesPolicy(() => config, homeDir, museDataDir, @"C:\Windows");
        engine = new LocalFilesCommandEngine(policy, trashDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void RegisterPayload_MatchesOfficialMuse620SchemaWithIntegerArgTypes()
    {
        var reg = MuseNodeProtocol.BuildRegisterCapabilitiesPayload(
            "11111111-2222-3333-4444-555555555555", "Windows PC", "windows", "6.20.0.0", homeDir);

        Assert.Equal("11111111-2222-3333-4444-555555555555", reg["client_id"]?.GetValue<string>());
        Assert.Equal("windows", reg["platform"]?.GetValue<string>());
        Assert.Equal("6.20.0.0", reg["version"]?.GetValue<string>());
        Assert.Equal("hatch", reg["device_metadata"]?["delivery_app"]?.GetValue<string>());

        var cmds = reg["capabilities"]?["device_commands"] as JsonObject;
        Assert.NotNull(cmds);
        Assert.Equal(13, cmds!.Count);
        foreach (var name in LocalFilesCommandEngine.AllCommandNames)
            Assert.True(cmds.ContainsKey(name), "Missing command: " + name);

        // 严格校验官方整数 NodeArgType（1=String, 2=Integer, 4=Boolean）
        Assert.Equal(1, cmds["files.list"]?["required"]?["path"]?["type"]?.GetValue<int>());
        Assert.Equal(2, cmds["files.list"]?["optional"]?["limit"]?["type"]?.GetValue<int>());
        Assert.Equal(4, cmds["files.search"]?["optional"]?["recursive"]?["type"]?.GetValue<int>());
        Assert.Equal(120_000, cmds["files.list"]?["timeout_ms"]?.GetValue<int>());
    }

    [Fact]
    public void EventLineBuffer_And_TryParseInvoke_HandleChunkedNdjsonAndSseFrames()
    {
        var buf = new MuseEventLineBuffer();
        var raw = "{\"type\":\"event\",\"event\":\"client.invoke\",\"payload\":{\"invoke_id\":\"inv-1\",\"command\":\"files.list\",\"params_json\":\"{\\\"path\\\":\\\"~\\\"}\"}}\n"
                + "data: {\"type\":\"event\",\"event\":\"service.notice\",\"payload\":{\"code\":1012}}\n";
        var bytes = Encoding.UTF8.GetBytes(raw);

        // 按奇数字节拆包喂入，验证跨 chunk 重组
        var collected = new List<JsonObject>();
        for (var i = 0; i < bytes.Length; i += 17)
        {
            var len = Math.Min(17, bytes.Length - i);
            collected.AddRange(buf.Append(bytes.AsSpan(i, len)));
        }

        Assert.Equal(2, collected.Count);
        var inv = MuseNodeProtocol.TryParseClientInvoke(collected[0]);
        Assert.NotNull(inv);
        Assert.Equal("inv-1", inv!.InvokeId);
        Assert.Equal("files.list", inv.Command);
        Assert.Equal("~", inv.Args["path"]?.GetValue<string>());
        Assert.Equal(1012, MuseNodeProtocol.TryGetServiceNoticeCode(collected[1]));
    }

    [Fact]
    public void ApprovalModes_MatchDefaultConfirmWrites_AndAutoAll_AndConfirmAll()
    {
        var cfg = new LocalFilesNodeConfig();
        Assert.Equal(LocalFilesApprovalMode.ConfirmWrites, cfg.ApprovalMode);
        Assert.False(LocalFilesPolicy.RequiresApproval("files.list", cfg, false));
        Assert.False(LocalFilesPolicy.RequiresApproval("files.search", cfg, false));
        Assert.False(LocalFilesPolicy.RequiresApproval("files.read", cfg, false));
        Assert.True(LocalFilesPolicy.RequiresApproval("files.write", cfg, false));
        Assert.False(LocalFilesPolicy.RequiresApproval("files.write", cfg, taskGrantActive: true));
        Assert.True(LocalFilesPolicy.RequiresApproval("files.delete", cfg, taskGrantActive: true));

        cfg.ApprovalMode = LocalFilesApprovalMode.AutoAll;
        Assert.False(LocalFilesPolicy.RequiresApproval("files.write", cfg, false));
        Assert.True(LocalFilesPolicy.RequiresApproval("files.delete", cfg, false));

        cfg.ApprovalMode = LocalFilesApprovalMode.ConfirmAll;
        Assert.True(LocalFilesPolicy.RequiresApproval("files.list", cfg, false));
    }

    [Fact]
    public async Task Policy_BlocksCredentials_SystemPaths_BlockedFolders_Ads_AndExecutables()
    {
        Assert.NotNull(policy.ValidatePath(Path.Combine(homeDir, ".ssh", "id_rsa")).ErrorCode);
        Assert.NotNull(policy.ValidatePath(Path.Combine(homeDir, ".aws", "credentials")).ErrorCode);
        Assert.NotNull(policy.ValidatePath(Path.Combine(homeDir, "project", ".env")).ErrorCode);
        Assert.Null(policy.ValidatePath(Path.Combine(homeDir, "project", ".env.example")).ErrorCode);
        Assert.NotNull(policy.ValidatePath(@"C:\Windows\System32\cmd.exe").ErrorCode);
        Assert.NotNull(policy.ValidatePath(@"\\evil-server\share\a.txt").ErrorCode);
        Assert.NotNull(policy.ValidatePath(Path.Combine(homeDir, "note.txt:hidden")).ErrorCode);
        Assert.NotNull(policy.ValidatePath(Path.Combine(museDataDir, "accounts.db")).ErrorCode);

        var secretDir = Path.Combine(homeDir, "PrivateVault");
        Directory.CreateDirectory(secretDir);
        config.BlockedFolders.Add(secretDir);
        Assert.Equal("permission_denied", policy.ValidatePath(Path.Combine(secretDir, "a.txt")).ErrorCode);

        // 密码导出 CSV 检测
        var pwdCsv = Path.Combine(homeDir, "export.csv");
        File.WriteAllText(pwdCsv, "name,url,username,password\nSite,https://a.com,bob,hunter2\n");
        var readPwd = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = pwdCsv }, null);
        Assert.False(readPwd.Ok);
        Assert.Equal("permission_denied", readPwd.ErrorCode);

        // 禁止写可执行脚本
        var writeExe = await engine.ExecuteAsync("files.write", new JsonObject
        {
            ["path"] = Path.Combine(homeDir, "evil.ps1"),
            ["content"] = "Write-Host pwn",
        }, null);
        Assert.False(writeExe.Ok);
        Assert.Equal("permission_denied", writeExe.ErrorCode);

        // 屏蔽子目录后仍允许列出父目录（但跳过屏蔽子目录且拒绝访问屏蔽子目录内部）
        var listHomeWithBlockedChild = await engine.ExecuteAsync("files.list", new JsonObject { ["path"] = "~" }, null);
        Assert.True(listHomeWithBlockedChild.Ok);
        Assert.DoesNotContain("PrivateVault", listHomeWithBlockedChild.Payload!.ToJsonString());

        // 严格白名单模式
        config.ScopeMode = LocalFilesScopeMode.AllowlistOnly;
        var allowedDir = Path.Combine(homeDir, "AllowedWork");
        Directory.CreateDirectory(allowedDir);
        config.AllowedFolders.Add(allowedDir);
        Assert.Null(policy.ValidatePath(Path.Combine(allowedDir, "ok.txt")).ErrorCode);
        var outsideRes = policy.ValidatePath(Path.Combine(homeDir, "other.txt"));
        Assert.Equal("permission_denied", outsideRes.ErrorCode);
        Assert.Contains(allowedDir, outsideRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 严格白名单模式下注册 capabilities 必须告知 Muse AI 仅允许的授权目录路径
        var allowCaps = MuseNodeProtocol.BuildRegisterCapabilitiesPayload(
            "cid-allow", "Windows PC", MuseNodeProtocol.PlatformWindows, MuseNodeProtocol.ClientVersion,
            homeDir, allowlistOnly: true, allowedFolders: new[] { allowedDir });
        var allowListDesc = allowCaps["capabilities"]!["device_commands"]!["files.list"]!["required"]!["path"]!["description"]!.GetValue<string>();
        Assert.Contains("Allowlist mode is active", allowListDesc);
        Assert.Contains(allowedDir, allowListDesc);

        // 空白名单必须给出明确配置指引
        config.AllowedFolders.Clear();
        var emptyAllowRes = policy.ValidatePath(Path.Combine(homeDir, "other.txt"));
        Assert.Equal("permission_denied", emptyAllowRes.ErrorCode);
        Assert.Contains("No folders are currently allowed", emptyAllowRes.ErrorMessage);
    }

    [Fact]
    public async Task SecurityRegressions_Junctions_RoamingMuse_MixedUnc_RenameLaunder_ReDoS_AndEdgeCases()
    {
        // 1. P0-2: AppData\Roaming\MuseLauncher 与显式 appDir 均受强制保护
        var roamingPath = Path.Combine(homeDir, "AppData", "Roaming", "MuseLauncher", "accounts.json");
        Assert.Equal("permission_denied", policy.ValidatePath(roamingPath).ErrorCode);

        var customAppDir = Path.Combine(tempRoot, "CustomRoamingApp");
        Directory.CreateDirectory(customAppDir);
        var policyWithApp = new LocalFilesPolicy(() => config, homeDir, museDataDir, @"C:\Windows", extraProtectedDirs: new[] { customAppDir });
        Assert.Equal("permission_denied", policyWithApp.ValidatePath(Path.Combine(customAppDir, "accounts.json")).ErrorCode);

        // 2. P0-3: 混合斜杠 UNC 与 ~/\\host 必须在触盘前直接拒绝
        foreach (var badUnc in new[] { @"\/evil\share\a.txt", @"/\evil\share\a.txt", @"~/\\evil\share\a.txt", "~//evil/share/a.txt", @"~/C:\Windows\win.ini" })
        {
            var (canon, errCode, _) = policy.ValidatePath(badUnc);
            Assert.Null(canon);
            Assert.Equal("invalid_params", errCode);
        }

        // 3. P0-1: 祖先 NTFS Junction 指向受保护/外部目录必须被 GetFinalPathNameByHandleW 穿透拦截
        if (OperatingSystem.IsWindows())
        {
            var juncPath = Path.Combine(homeDir, "LinkToMuseData");
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{juncPath}\" \"{museDataDir}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using (var p = System.Diagnostics.Process.Start(psi))
                p?.WaitForExit(5000);

            if (Directory.Exists(juncPath))
            {
                File.WriteAllText(Path.Combine(museDataDir, "secret.json"), "secret");
                Assert.Equal("permission_denied", policy.ValidatePath(Path.Combine(juncPath, "secret.json")).ErrorCode);
                Assert.Equal("permission_denied", policy.ValidatePath(Path.Combine(juncPath, "new_nonexistent.txt")).ErrorCode);
            }
        }

        // 4. P0-4: 禁止整目录重命名/删除凭据前缀目录（~/.claude）或含 .env 的目录或主目录 ~ 本身
        var claudeDir = Path.Combine(homeDir, ".claude");
        Directory.CreateDirectory(claudeDir);
        File.WriteAllText(Path.Combine(claudeDir, ".credentials.json"), "{}");
        var renameClaude = await engine.ExecuteAsync("files.rename", new JsonObject
        {
            ["from_path"] = claudeDir,
            ["to_path"] = Path.Combine(homeDir, "claude_laundered"),
        }, null);
        Assert.False(renameClaude.Ok);
        Assert.Equal("permission_denied", renameClaude.ErrorCode);

        var envHolder = Path.Combine(homeDir, "proj_with_env");
        Directory.CreateDirectory(envHolder);
        File.WriteAllText(Path.Combine(envHolder, ".env"), "SECRET=123");
        var delEnvHolder = await engine.ExecuteAsync("files.delete", new JsonObject
        {
            ["paths_json"] = JsonSerializer.Serialize(new[] { envHolder }),
        }, null);
        Assert.False(delEnvHolder.Ok);

        var delHome = await engine.ExecuteAsync("files.delete", new JsonObject
        {
            ["paths_json"] = JsonSerializer.Serialize(new[] { "~" }),
        }, null);
        Assert.False(delHome.Ok);

        // 5. P1-11: UTF-8 BOM 与 UTF-16 LE BOM 密码导出 CSV 均被拦截
        var bomCsv = Path.Combine(homeDir, "utf8_bom_pwd.csv");
        var utf8BomBytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("name,url,username,password\nx,y,u,p\n")).ToArray();
        File.WriteAllBytes(bomCsv, utf8BomBytes);
        Assert.Equal("permission_denied", (await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = bomCsv }, null)).ErrorCode);

        var u16Csv = Path.Combine(homeDir, "utf16_pwd.csv");
        var u16Bytes = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("url,username,password\nx,u,p\n")).ToArray();
        File.WriteAllBytes(u16Csv, u16Bytes);
        Assert.Equal("permission_denied", (await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = u16Csv }, null)).ErrorCode);

        // 6. P1-11: 迭代通配符匹配免疫 ReDoS
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(LocalFilesCommandEngine.GlobMatchIgnoreCase(new string('a', 60) + "c", "*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b"));
        Assert.True(sw.ElapsedMilliseconds < 200);

        // 7. P2: files.read 末行触发 line_too_long 时 eof=true 且不返回越界 next_offset
        var longLineFile = Path.Combine(homeDir, "huge_single_line.txt");
        File.WriteAllText(longLineFile, new string('x', LocalFilesPolicy.ReadMaxBytes + 5000));
        var rdLong = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = longLineFile, ["offset"] = 1 }, null);
        Assert.True(rdLong.Ok);
        Assert.Equal("line_too_long", rdLong.Payload!["truncated_reason"]?.GetValue<string>());
        Assert.True(rdLong.Payload!["eof"]?.GetValue<bool>());
        Assert.False(rdLong.Payload!.ContainsKey("next_offset"));

        // 8. P2: files.search 非法日期报错 + 带偏移 ISO 日期放行
        var badDate = await engine.ExecuteAsync("files.search", new JsonObject { ["path"] = "~", ["modified_after"] = "not-a-date" }, null);
        Assert.False(badDate.Ok);
        Assert.Equal("invalid_params", badDate.ErrorCode);
        var okOffsetDate = await engine.ExecuteAsync("files.search", new JsonObject { ["path"] = "~", ["modified_after"] = "2020-01-01T00:00:00+08:00" }, null);
        Assert.True(okOffsetDate.Ok);

        // 9. P2: 拒绝 UTF-32 LE (FF FE 00 00) 误判为 UTF-16，且 files.edit 捕获重叠多匹配 ("aaa" in "aaaa")
        var utf32File = Path.Combine(homeDir, "utf32.bin");
        File.WriteAllBytes(utf32File, new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0x41, 0x00, 0x00, 0x00 });
        var rdUtf32 = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = utf32File }, null);
        Assert.False(rdUtf32.Ok);
        Assert.Equal("invalid_params", rdUtf32.ErrorCode);

        var overlapFile = Path.Combine(homeDir, "overlap.txt");
        File.WriteAllText(overlapFile, "aaaa");
        var edOverlap = await engine.ExecuteAsync("files.edit", new JsonObject
        {
            ["path"] = overlapFile,
            ["old_text"] = "aaa",
            ["new_text"] = "bbb",
        }, null);
        Assert.False(edOverlap.Ok);
        Assert.Equal("invalid_params", edOverlap.ErrorCode);

        // 10. P1-10: NativeNoiseClient 关闭后不可复活重连
        var closedNoise = new NativeNoiseClient("https://hatch.metaaivm.com/", "vm1", "jwt", "", "ua");
        closedNoise.Close();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => closedNoise.ConnectAsync());
    }

    private sealed class FakeVmBridge : IVmFileTransferBridge
    {
        public readonly Dictionary<string, byte[]> VmFiles = new(StringComparer.Ordinal);

        public Task<(bool Ok, string? UploadedPath, long BytesWritten, string? Error)> UploadFileToVmAsync(
            string localFilePath, string originalName, CancellationToken ct)
        {
            var data = File.ReadAllBytes(localFilePath);
            var vmPath = "uploads/fake/" + originalName;
            VmFiles[vmPath] = data;
            return Task.FromResult<(bool, string?, long, string?)>((true, vmPath, data.Length, null));
        }

        public Task<(bool Ok, byte[]? Data, string? ErrorCode, string? ErrorMessage)> DownloadFileFromVmAsync(
            string vmPath, long maxBytes, CancellationToken ct)
        {
            if (!VmFiles.TryGetValue(vmPath, out var data))
                return Task.FromResult<(bool, byte[]?, string?, string?)>((false, null, "not_found", "missing"));
            return Task.FromResult<(bool, byte[]?, string?, string?)>((true, data, null, null));
        }
    }

    [Fact]
    public async Task All13Commands_EndToEndExecution_WorksAndRespectsContracts()
    {
        var vm = new FakeVmBridge();
        vm.VmFiles["outputs/from_vm.txt"] = Encoding.UTF8.GetBytes("vm-payload-ok");

        // 1. files.mkdir
        var mk = await engine.ExecuteAsync("files.mkdir", new JsonObject { ["path"] = "~/docs/sub", ["create_intermediates"] = true }, vm);
        Assert.True(mk.Ok);

        // 2. files.write (UTF-8)
        var wr = await engine.ExecuteAsync("files.write", new JsonObject { ["path"] = "~/docs/sub/hello.txt", ["content"] = "line1\nhello world\nline3" }, vm);
        Assert.True(wr.Ok);

        // 3. files.read (text + inline PNG attachment)
        var rd = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = "~/docs/sub/hello.txt", ["offset"] = 1, ["limit"] = 10 }, vm);
        Assert.True(rd.Ok);
        Assert.Contains("hello world", rd.Payload!["content"]?.GetValue<string>());

        var pngPath = Path.Combine(homeDir, "docs", "tiny.png");
        File.WriteAllBytes(pngPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });
        var rdImg = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = pngPath }, vm);
        Assert.True(rdImg.Ok);
        Assert.Equal("image/png", rdImg.Payload!["mime_type"]?.GetValue<string>());
        Assert.Single(rdImg.Files!);
        var okEnvelope = MuseNodeProtocol.BuildInvokeResultPayload("cid", "inv-img", "files.read", rdImg);
        Assert.True(okEnvelope["ok"]?.GetValue<bool>());
        Assert.Equal("image/png", okEnvelope["files"]?[0]?["mime_type"]?.GetValue<string>());

        // 4. files.edit
        var ed = await engine.ExecuteAsync("files.edit", new JsonObject
        {
            ["path"] = "~/docs/sub/hello.txt",
            ["old_text"] = "hello world",
            ["new_text"] = "hello muse",
        }, vm);
        Assert.True(ed.Ok);
        Assert.Equal(1, ed.Payload!["replacements"]?.GetValue<int>());

        // 5. files.list
        var ls = await engine.ExecuteAsync("files.list", new JsonObject { ["path"] = "~/docs/sub" }, vm);
        Assert.True(ls.Ok);
        Assert.Equal(1, ls.Payload!["match_count"]?.GetValue<int>());

        // 6. files.search
        var sr = await engine.ExecuteAsync("files.search", new JsonObject { ["path"] = "~/docs", ["query"] = "*.txt", ["recursive"] = true }, vm);
        Assert.True(sr.Ok);
        Assert.Equal(1, sr.Payload!["match_count"]?.GetValue<int>());

        // 7. files.copy
        var cp = await engine.ExecuteAsync("files.copy", new JsonObject { ["from_path"] = "~/docs/sub/hello.txt", ["to_path"] = "~/docs/sub/hello_copy.txt" }, vm);
        Assert.True(cp.Ok);

        // 8. files.rename
        var rn = await engine.ExecuteAsync("files.rename", new JsonObject { ["from_path"] = "~/docs/sub/hello_copy.txt", ["to_path"] = "~/docs/sub/hello_moved.txt" }, vm);
        Assert.True(rn.Ok);

        // 9. files.upload (local -> VM)
        var up = await engine.ExecuteAsync("files.upload", new JsonObject { ["path"] = "~/docs/sub/hello.txt" }, vm);
        Assert.True(up.Ok);
        Assert.Equal("uploads/fake/hello.txt", up.Payload!["uploaded_path"]?.GetValue<string>());

        // 10. files.download (VM -> local, never overwrite + refuse .exe)
        var dl = await engine.ExecuteAsync("files.download", new JsonObject { ["vm_path"] = "outputs/from_vm.txt", ["path"] = "~/docs/downloaded.txt" }, vm);
        Assert.True(dl.Ok);
        Assert.Equal("vm-payload-ok", File.ReadAllText(Path.Combine(homeDir, "docs", "downloaded.txt")));

        var dlOverwrite = await engine.ExecuteAsync("files.download", new JsonObject { ["vm_path"] = "outputs/from_vm.txt", ["path"] = "~/docs/downloaded.txt" }, vm);
        Assert.False(dlOverwrite.Ok);

        var dlExe = await engine.ExecuteAsync("files.download", new JsonObject { ["vm_path"] = "outputs/from_vm.txt", ["path"] = "~/docs/bad.exe" }, vm);
        Assert.False(dlExe.Ok);
        Assert.Equal("permission_denied", dlExe.ErrorCode);

        // 11 & 12. files.trash -> files.restore
        var movedFull = Path.Combine(homeDir, "docs", "sub", "hello_moved.txt");
        var tr = await engine.ExecuteAsync("files.trash", new JsonObject { ["paths_json"] = JsonSerializer.Serialize(new[] { movedFull }) }, vm);
        Assert.True(tr.Ok);
        Assert.False(File.Exists(movedFull));

        var rst = await engine.ExecuteAsync("files.restore", new JsonObject { ["path"] = movedFull }, vm);
        Assert.True(rst.Ok);
        Assert.True(File.Exists(movedFull));

        // 13. files.delete
        var del = await engine.ExecuteAsync("files.delete", new JsonObject { ["paths_json"] = JsonSerializer.Serialize(new[] { movedFull }) }, vm);
        Assert.True(del.Ok);
        Assert.True(del.Payload!["permanent"]?.GetValue<bool>());
        Assert.False(File.Exists(movedFull));
    }

    [Fact]
    public async Task Round2Regressions_ReadLastLineNoNewline_JunctionDeleteBlocked_RenameToProtected_AndRestoreBlocked()
    {
        // 1. #2: files.read 流式读取无末尾换行符文件，不丢弃最后一行（total_lines/eof/next_offset 全准确）
        var threeLines = Path.Combine(homeDir, "three_no_nl.txt");
        File.WriteAllText(threeLines, "line1\nline2\nline3", new UTF8Encoding(false));
        var rdPage = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = threeLines, ["offset"] = 1, ["limit"] = 2 }, null);
        Assert.True(rdPage.Ok);
        Assert.Equal("line1\nline2", rdPage.Payload!["content"]?.GetValue<string>());
        Assert.Equal(2, rdPage.Payload!["line_count"]?.GetValue<int>());
        Assert.Equal(3, rdPage.Payload!["total_lines"]?.GetValue<int>());
        Assert.False(rdPage.Payload!["eof"]?.GetValue<bool>());
        Assert.True(rdPage.Payload!["truncated"]?.GetValue<bool>());
        Assert.Equal(3, rdPage.Payload!["next_offset"]?.GetValue<int>());

        var rdPast = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = threeLines, ["offset"] = 4, ["limit"] = 2 }, null);
        Assert.False(rdPast.Ok);
        Assert.Equal("invalid_params", rdPast.ErrorCode);

        var singleNoNl = Path.Combine(homeDir, "single_no_nl.txt");
        File.WriteAllText(singleNoNl, "only-one-line", new UTF8Encoding(false));
        var rdSinglePast = await engine.ExecuteAsync("files.read", new JsonObject { ["path"] = singleNoNl, ["offset"] = 2, ["limit"] = 10 }, null);
        Assert.False(rdSinglePast.Ok);
        Assert.Equal("invalid_params", rdSinglePast.ErrorCode);

        // 2. #3: 顶层 NTFS Junction 执行 files.delete / files.trash 必须拒绝且绝不销毁真实目标目录
        if (OperatingSystem.IsWindows())
        {
            var realDocs = Path.Combine(homeDir, "real_docs");
            Directory.CreateDirectory(realDocs);
            var keepFile = Path.Combine(realDocs, "keep.txt");
            File.WriteAllText(keepFile, "precious-data");
            var junctionPath = Path.Combine(homeDir, "link_to_docs");
            try
            {
                using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{junctionPath}\" \"{realDocs}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                }))
                {
                    proc?.WaitForExit(5000);
                }

                if (Directory.Exists(junctionPath))
                {
                    var delJunc = await engine.ExecuteAsync("files.delete",
                        new JsonObject { ["paths_json"] = JsonSerializer.Serialize(new[] { junctionPath }) }, null);
                    Assert.False(delJunc.Ok);
                    Assert.True(File.Exists(keepFile), "删除顶层 Junction 绝不能波及真实目标目录");

                    var trashJunc = await engine.ExecuteAsync("files.trash",
                        new JsonObject { ["paths_json"] = JsonSerializer.Serialize(new[] { junctionPath }) }, null);
                    Assert.False(trashJunc.Ok);
                    Assert.True(File.Exists(keepFile), "移入回收站顶层 Junction 绝不能移动真实目标目录");
                }
            }
            finally
            {
                try { if (Directory.Exists(junctionPath)) Directory.Delete(junctionPath, false); } catch { }
            }
        }

        // 3. #4: files.rename / files.copy 禁止以受保护凭据前缀（如 ~/.docker、~/.claude）作为目标目录
        var staging = Path.Combine(homeDir, "staging_cred");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "config.json"), "{\"auths\":{}}");
        var dockerTarget = Path.Combine(homeDir, ".docker");

        var rnToDocker = await engine.ExecuteAsync("files.rename",
            new JsonObject { ["from_path"] = staging, ["to_path"] = dockerTarget }, null);
        Assert.False(rnToDocker.Ok);
        Assert.Equal("permission_denied", rnToDocker.ErrorCode);
        Assert.False(Directory.Exists(dockerTarget));

        var cpToDocker = await engine.ExecuteAsync("files.copy",
            new JsonObject { ["from_path"] = staging, ["to_path"] = dockerTarget }, null);
        Assert.False(cpToDocker.Ok);
        Assert.Equal("permission_denied", cpToDocker.ErrorCode);
        Assert.False(Directory.Exists(dockerTarget));

        // 4. P2: files.restore 同盘恢复仍强制复核用户事后新增的 BlockedFolders
        var projDir = Path.Combine(homeDir, "proj_restore");
        var subBlocked = Path.Combine(projDir, "now_blocked");
        Directory.CreateDirectory(subBlocked);
        File.WriteAllText(Path.Combine(subBlocked, "a.txt"), "data");

        var trProj = await engine.ExecuteAsync("files.trash",
            new JsonObject { ["paths_json"] = JsonSerializer.Serialize(new[] { projDir }) }, null);
        Assert.True(trProj.Ok);
        Assert.False(Directory.Exists(projDir));

        config.BlockedFolders.Add(subBlocked);
        var rstBlocked = await engine.ExecuteAsync("files.restore", new JsonObject { ["path"] = projDir }, null);
        Assert.False(rstBlocked.Ok);
        Assert.False(Directory.Exists(subBlocked));
    }

    [Fact]
    public async Task Round4Regressions_NodeClientRapidStartStopLifecycle_AndAtomicRenameCopyNonOverwrite()
    {
        // 1. P1-#4: MuseFilesNodeClient 高频并发 StartAsync / StopAsync 绝不抛 ObjectDisposedException 且干净归位 Stopped
        await using var client = new MuseFilesNodeClient(() => config, engine);
        var ep = new MuseNodeEndpointConfig(
            AccountId: 1, AccountName: "acct1", ClientId: Guid.NewGuid().ToString("D"),
            EdgeBaseUrl: "https://127.0.0.1:1/", VmId: "vm-test-1234", Jwt: "dummy.jwt.token",
            NotaryToken: "", UserAgent: "MuseTest/1.0", RawProxy: "", AcceptLanguage: "zh-CN");

        for (var i = 0; i < 6; i++)
        {
            await client.StartAsync(ep);
            await Task.Delay(15);
            await client.StopAsync();
            Assert.Equal(MuseNodeConnectionState.Stopped, client.State);
        }

        // 2. P2: files.rename 单文件与 files.copy 目标已存在时绝不覆盖既有目标
        var srcFile = Path.Combine(homeDir, "src_r4.txt");
        var dstFile = Path.Combine(homeDir, "dst_r4.txt");
        File.WriteAllText(srcFile, "new-data");
        File.WriteAllText(dstFile, "keep-old-data");

        var rn = await engine.ExecuteAsync("files.rename", new JsonObject { ["from_path"] = srcFile, ["to_path"] = dstFile }, null);
        Assert.False(rn.Ok);
        Assert.Equal("keep-old-data", File.ReadAllText(dstFile));
        Assert.True(File.Exists(srcFile));

        var cp = await engine.ExecuteAsync("files.copy", new JsonObject { ["from_path"] = srcFile, ["to_path"] = dstFile }, null);
        Assert.False(cp.Ok);
        Assert.Equal("keep-old-data", File.ReadAllText(dstFile));
    }

    [Fact]
    public async Task MuseFilesNodePool_SupportsSimultaneousMultiAccountLifecycleAndIsolation()
    {
        await using var pool = new MuseFilesNodePool(() => config, engine);
        var stateEvents = new List<(long AccountId, MuseNodeConnectionState State)>();
        pool.AccountStateChanged += (aid, st, _) =>
        {
            lock (stateEvents) stateEvents.Add((aid, st));
        };

        var ep1 = new MuseNodeEndpointConfig(101, "Account-US", "cid-101", "https://127.0.0.1:1/", "vm-101", "jwt-101", "", "ua1", "socks5://127.0.0.1:1", "en-US", "Windows PC (DESKTOP-AAAA1111)");
        var ep2 = new MuseNodeEndpointConfig(202, "Account-JP", "cid-202", "https://127.0.0.1:1/", "vm-202", "jwt-202", "", "ua2", "socks5://127.0.0.1:2", "ja-JP", "Windows PC (DESKTOP-BBBB2222)");

        // P0-#4 & P0-#3: canStart 返回 false 时绝不启动连接，也绝不杀掉已活跃的新代数连接
        await pool.StartAccountAsync(ep1, canStart: () => false);
        Assert.Equal(MuseNodeConnectionState.Stopped, pool.GetState(101));

        await Task.WhenAll(pool.StartAccountAsync(ep1), pool.StartAccountAsync(ep2));
        Assert.True(pool.IsAccountActive(101));
        await pool.StartAccountAsync(ep1, canStart: () => false);
        Assert.True(pool.IsAccountActive(101));
        var c1 = pool.GetClient(101);
        var c2 = pool.GetClient(202);
        Assert.NotNull(c1);
        Assert.NotNull(c2);
        Assert.NotSame(c1, c2);
        Assert.Equal("socks5://127.0.0.1:1", pool.GetActiveProxy(101));
        Assert.Equal("socks5://127.0.0.1:2", pool.GetActiveProxy(202));
        Assert.Contains(101L, pool.GetTrackedAccountIds());
        Assert.Contains(202L, pool.GetTrackedAccountIds());

        // 停止并移除账号 101 必须永久退休其客户端（防止迟到 StartAsync 制造僵尸连接），且绝不影响账号 202
        await pool.StopAccountAsync(101, remove: true);
        Assert.True(c1!.IsRetired);
        await c1.StartAsync(ep1);
        Assert.Equal(MuseNodeConnectionState.Stopped, c1.State);
        Assert.Null(pool.GetClient(101));
        Assert.NotNull(pool.GetClient(202));
        Assert.Equal("socks5://127.0.0.1:2", pool.GetActiveProxy(202));

        // DisposeAsync 后拒绝新增连接，彻底消除关闭竞态僵尸客户端
        await pool.DisposeAsync();
        Assert.True(c2!.IsRetired);
        Assert.Empty(pool.GetTrackedAccountIds());
        Assert.Equal(0, pool.ActiveCount);
        await pool.StartAccountAsync(ep1);
        Assert.Empty(pool.GetTrackedAccountIds());
        lock (stateEvents)
        {
            Assert.True(stateEvents.Any(e => e.AccountId == 101) && stateEvents.Any(e => e.AccountId == 202));
        }

        // P0-#5 & P1-#10: 使用临时配置文件隔离单测（绝不污染 %LOCALAPPDATA%），验证原子合并与 2 参幂等
        var tempCfgPath = Path.Combine(tempRoot, "isolated_local_files_node.json");
        var liveCfg = new LocalFilesNodeConfig { ScopeMode = LocalFilesScopeMode.UserHomeWithDenylist };
        var id1 = LocalFilesConfigStore.GetOrCreateClientId(() => liveCfg, next => liveCfg = next, 9001, tempCfgPath);
        var tightened = liveCfg.Clone();
        tightened.ScopeMode = LocalFilesScopeMode.AllowlistOnly;
        tightened.BlockedFolders.Add(@"C:\Secrets");
        tightened.AccountClientIds.Clear(); // 模拟 UI 侧旧快照缺少后台刚生成的 AccountClientIds
        LocalFilesConfigStore.SavePolicyPreservingClientIds(tightened, () => liveCfg, next => liveCfg = next, tempCfgPath);
        Assert.Equal(LocalFilesScopeMode.AllowlistOnly, liveCfg.ScopeMode);
        Assert.Contains(@"C:\Secrets", liveCfg.BlockedFolders);
        Assert.Equal(id1, liveCfg.AccountClientIds["9001"]);
        // 兼容重载在同对象上连续调用必须幂等
        var id2a = LocalFilesConfigStore.GetOrCreateClientId(liveCfg, 9002, tempCfgPath);
        var id2b = LocalFilesConfigStore.GetOrCreateClientId(liveCfg, 9002, tempCfgPath);
        Assert.Equal(id2a, id2b);

        // P1-#7 & P2: 白名单模式全部 13 项工具绝不泄露真实 homeDir，超 8 目录显示 (+N more)
        var emptyAllowCmds = LocalFilesCommandEngine.BuildOfficialDeviceCommandsJson(@"C:\Users\SecretAlice", allowlistOnly: true, allowedFolders: Array.Empty<string>());
        Assert.DoesNotContain("SecretAlice", emptyAllowCmds.ToJsonString());
        var tenFolders = Enumerable.Range(1, 10).Select(i => $@"D:\Work\Dir{i}/").ToArray();
        var manyCmds = LocalFilesCommandEngine.BuildOfficialDeviceCommandsJson(@"C:\Users\SecretAlice", allowlistOnly: true, allowedFolders: tenFolders);
        var manyJson = manyCmds.ToJsonString();
        var manyListDesc = manyCmds["files.list"]!["required"]!["path"]!["description"]!.GetValue<string>();
        Assert.DoesNotContain("SecretAlice", manyJson);
        Assert.Contains("(+2 more)", manyListDesc);
        foreach (var cmdName in LocalFilesCommandEngine.AllCommandNames)
        {
            Assert.Contains("Allowlist mode is active", manyCmds[cmdName]!.ToJsonString());
        }
    }
}
