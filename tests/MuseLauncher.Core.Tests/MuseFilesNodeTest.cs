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

        // 严格白名单模式
        config.ScopeMode = LocalFilesScopeMode.AllowlistOnly;
        var allowedDir = Path.Combine(homeDir, "AllowedWork");
        Directory.CreateDirectory(allowedDir);
        config.AllowedFolders.Add(allowedDir);
        Assert.Null(policy.ValidatePath(Path.Combine(allowedDir, "ok.txt")).ErrorCode);
        Assert.Equal("permission_denied", policy.ValidatePath(Path.Combine(homeDir, "other.txt")).ErrorCode);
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
}
