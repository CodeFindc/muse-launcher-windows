using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// WebView2 附件上传本地暂存层（与 Android 版及 Hatch 64 KiB 流式暂存对齐）：
/// - 64 KiB 异步流式拷贝至本地缓存 uploads/ 目录，绝不整文件读入内存；
/// - 文件主名按 [^a-zA-Z0-9._-] -> "_" 清洗并防路径穿越，附带递增序号与随机后缀避免并发重名；
/// - 内置空文件拦截与体积上限闸门（默认 250 MiB），每个分块响应取消，失败或取消必删残片；
/// - 以 FileShare.ReadWrite | FileShare.Delete 打开源文件，兼容被 Office/网盘占用的本地文件。
/// </summary>
public static class AttachmentStagingHelper
{
    public const int CopyBufferBytes = 64 * 1024;
    public const string UploadDirName = "uploads";
    public const long DefaultMaxFileBytes = 250L * 1024L * 1024L;
    public static readonly TimeSpan DefaultStaleTtl = TimeSpan.FromHours(6);

    private const int MaxBaseLen = 64;
    private const int MaxExtLen = 16;
    private static readonly Regex UnsafeBaseChars = new("[^a-zA-Z0-9._-]", RegexOptions.Compiled);
    private static readonly Regex UnsafeExtChars = new("[^a-zA-Z0-9.]", RegexOptions.Compiled);
    private static long uploadSeq;

    public sealed class AttachmentTooLargeException : IOException
    {
        public long MaxBytes { get; }
        public AttachmentTooLargeException(long maxBytes)
            : base($"Attachment exceeds max size: {maxBytes} bytes")
        {
            MaxBytes = maxBytes;
        }
    }

    public sealed class EmptyAttachmentException : IOException
    {
        public EmptyAttachmentException() : base("Empty or missing file") { }
    }

    public static string DefaultStagingDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "cache", UploadDirName);

    public static string SanitizeUploadFilename(string? rawName)
    {
        var name = LastPathComponent(rawName);
        if (string.IsNullOrEmpty(name)) return "upload";

        var dot = name.LastIndexOf('.');
        var rawBase = dot > 0 ? name[..dot] : name;
        var rawExt = dot > 0 ? name[dot..] : "";

        var cleanBase = UnsafeBaseChars.Replace(rawBase, "_").Trim('.');
        if (string.IsNullOrEmpty(cleanBase) || cleanBase.Replace("_", "").Length == 0)
            cleanBase = "upload";
        if (cleanBase.Length > MaxBaseLen)
            cleanBase = cleanBase[..MaxBaseLen];

        var cleanExt = "";
        if (!string.IsNullOrEmpty(rawExt))
        {
            var filtered = UnsafeExtChars.Replace(rawExt, "");
            if (filtered.StartsWith('.') && filtered.Length > 1 && !filtered.Contains("..", StringComparison.Ordinal))
            {
                cleanExt = filtered.Length > MaxExtLen ? filtered[..MaxExtLen] : filtered;
            }
        }
        return cleanBase + cleanExt;
    }

    public static string MakeStagedFileName(string? displayName)
    {
        var sanitized = SanitizeUploadFilename(displayName);
        var dot = sanitized.LastIndexOf('.');
        var baseName = dot > 0 ? sanitized[..dot] : sanitized;
        var ext = dot > 0 ? sanitized[dot..] : "";
        var seq = Interlocked.Increment(ref uploadSeq) - 1;
        var seq36 = ToBase36(seq);
        if (seq36.Length > 4) seq36 = seq36[^4..];
        var randHex = RandomNumberGenerator.GetInt32(256).ToString("x2");
        return $"{baseName}_{seq36}_{randHex}{ext}";
    }

    public static async Task<string> StageStreamAsync(
        Stream source,
        string stagingDir,
        string? displayName,
        long maxSizeBytes = DefaultMaxFileBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (string.IsNullOrWhiteSpace(stagingDir))
            throw new IOException("Upload staging directory is empty");

        Directory.CreateDirectory(stagingDir);
        var limit = maxSizeBytes > 0 ? maxSizeBytes : DefaultMaxFileBytes;
        var destPath = Path.Combine(stagingDir, MakeStagedFileName(displayName));
        var buffer = new byte[CopyBufferBytes];
        long total = 0;

        try
        {
            await using (var dest = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, CopyBufferBytes, useAsync: true))
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var n = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                    if (n <= 0) break;
                    if (total + n > limit)
                        throw new AttachmentTooLargeException(limit);
                    await dest.WriteAsync(buffer.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                    total += n;
                }
                await dest.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            if (total <= 0)
                throw new EmptyAttachmentException();
            return destPath;
        }
        catch
        {
            TryDeleteQuietly(destPath);
            throw;
        }
    }

    public static async Task<string> StageFileAsync(
        string sourcePath,
        string stagingDir,
        long maxSizeBytes = DefaultMaxFileBytes,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("Source file not found", sourcePath);

        var limit = maxSizeBytes > 0 ? maxSizeBytes : DefaultMaxFileBytes;
        var info = new FileInfo(sourcePath);
        if (info.Length == 0)
            throw new EmptyAttachmentException();
        if (info.Length > limit)
            throw new AttachmentTooLargeException(limit);

        await using var src = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            CopyBufferBytes,
            useAsync: true);
        return await StageStreamAsync(src, stagingDir, info.Name, limit, cancellationToken).ConfigureAwait(false);
    }

    public static int WipeStaleStagingFiles(string stagingDir, TimeSpan maxAge)
    {
        if (string.IsNullOrWhiteSpace(stagingDir) || !Directory.Exists(stagingDir))
            return 0;
        var cutoffUtc = maxAge > TimeSpan.Zero ? DateTime.UtcNow - maxAge : DateTime.MaxValue;
        var deleted = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(stagingDir))
            {
                try
                {
                    if (maxAge <= TimeSpan.Zero || File.GetLastWriteTimeUtc(file) < cutoffUtc)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch { }
            }
        }
        catch { }
        return deleted;
    }

    public static int WipeAllStagingFiles(string stagingDir) =>
        WipeStaleStagingFiles(stagingDir, TimeSpan.Zero);

    private static string LastPathComponent(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var s = path.Trim();
        var slash = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        return slash >= 0 ? s[(slash + 1)..].Trim() : s;
    }

    private static string ToBase36(long value)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value <= 0) return "0";
        var chars = new Stack<char>();
        var n = value;
        while (n > 0)
        {
            chars.Push(alphabet[(int)(n % 36)]);
            n /= 36;
        }
        return new string(chars.ToArray());
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
