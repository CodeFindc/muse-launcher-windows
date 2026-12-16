using System.Text;
using MuseLauncher.Core;
using Xunit;

namespace MuseLauncher.Core.Tests;

public sealed class AttachmentStagingHelperTest : IDisposable
{
    private readonly string root;

    public AttachmentStagingHelperTest()
    {
        root = Path.Combine(Path.GetTempPath(), "muse_stage_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
    }

    [Fact]
    public void SanitizeUploadFilename_BlocksTraversalAndSpecialCharsWhilePreservingExt()
    {
        Assert.Equal("IMG_2026_01.jpg", AttachmentStagingHelper.SanitizeUploadFilename("../../etc/IMG 2026:01.jpg"));
        Assert.Equal("upload.pdf", AttachmentStagingHelper.SanitizeUploadFilename("中文报告.pdf"));
        Assert.Equal("report_2026_.docx", AttachmentStagingHelper.SanitizeUploadFilename(@"C:\Users\a\report(2026).docx"));
        Assert.Equal("upload", AttachmentStagingHelper.SanitizeUploadFilename("..."));
        Assert.Equal("upload", AttachmentStagingHelper.SanitizeUploadFilename(""));

        var s1 = AttachmentStagingHelper.MakeStagedFileName("photo 1.png");
        var s2 = AttachmentStagingHelper.MakeStagedFileName("photo 1.png");
        Assert.EndsWith(".png", s1);
        Assert.StartsWith("photo_1_", s1);
        Assert.NotEqual(s1, s2);
    }

    [Fact]
    public async Task StageStreamAndFile_CopiesMultiChunkAndCleansUpOnErrorsAndStaleSweep()
    {
        var stagingDir = Path.Combine(root, "uploads");
        var payload = new byte[150 * 1024];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);

        // 1. 跨 64 KiB 分块流式拷贝
        var stagedPath = await AttachmentStagingHelper.StageStreamAsync(
            new MemoryStream(payload), stagingDir, "测试 视频 (1).mp4", 200 * 1024);
        Assert.True(File.Exists(stagedPath));
        Assert.EndsWith(".mp4", stagedPath);
        Assert.Equal(payload, await File.ReadAllBytesAsync(stagedPath));

        // 2. 超体积上限 -> 抛 AttachmentTooLargeException 且绝不留残片
        var countBefore = Directory.GetFiles(stagingDir).Length;
        await Assert.ThrowsAsync<AttachmentStagingHelper.AttachmentTooLargeException>(() =>
            AttachmentStagingHelper.StageStreamAsync(new MemoryStream(payload), stagingDir, "huge.bin", 64 * 1024));
        Assert.Equal(countBefore, Directory.GetFiles(stagingDir).Length);

        // 3. 空文件 -> 抛 EmptyAttachmentException 且不留残片
        await Assert.ThrowsAsync<AttachmentStagingHelper.EmptyAttachmentException>(() =>
            AttachmentStagingHelper.StageStreamAsync(new MemoryStream(Array.Empty<byte>()), stagingDir, "empty.txt", 1024));
        Assert.Equal(countBefore, Directory.GetFiles(stagingDir).Length);

        // 4. 取消 -> 抛 OperationCanceledException 且不留残片
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AttachmentStagingHelper.StageStreamAsync(new MemoryStream(Encoding.UTF8.GetBytes("abc")), stagingDir, "c.txt", 1024, cts.Token));
        Assert.Equal(countBefore, Directory.GetFiles(stagingDir).Length);

        // 5. StageFileAsync 兼容被其他进程持有的源文件
        var srcFile = Path.Combine(root, "中文 文档.txt");
        await File.WriteAllTextAsync(srcFile, "hello muse");
        using (var holder = new FileStream(srcFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var stagedFromLocked = await AttachmentStagingHelper.StageFileAsync(srcFile, stagingDir, 1024);
            Assert.Equal("hello muse", await File.ReadAllTextAsync(stagedFromLocked));
            Assert.EndsWith(".txt", stagedFromLocked);
        }

        // 6. 过期清理与全量清理
        File.SetLastWriteTimeUtc(stagedPath, DateTime.UtcNow - TimeSpan.FromHours(10));
        Assert.Equal(1, AttachmentStagingHelper.WipeStaleStagingFiles(stagingDir, AttachmentStagingHelper.DefaultStaleTtl));
        Assert.False(File.Exists(stagedPath));
        Assert.Equal(1, AttachmentStagingHelper.WipeAllStagingFiles(stagingDir));
        Assert.Empty(Directory.GetFiles(stagingDir));
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}
