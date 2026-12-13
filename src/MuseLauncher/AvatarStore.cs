using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 账号自定义图片头像存储与统一渲染器（PNG/JPG/WebP/BMP 自动居中裁方存为 128×128 PNG），
/// 同时支持双中文/组合 Emoji 自适应单行文字头像，不裁切不溢出。
/// </summary>
public static class AvatarStore
{
    private const int AvatarSizePx = 128;
    private static readonly ConcurrentDictionary<string, BitmapSource> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<long, string> ActiveVideoPathCache = new();
    private static readonly ConcurrentDictionary<long, WeakReference<MuseVideoAvatarControl>> LiveVideoTiles = new();

    public static string AvatarsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MuseLauncher", "avatars");

    public static string ResolvePath(string fileName) => Path.Combine(AvatarsRoot, Path.GetFileName(fileName));

    /// <summary>页面自动同步的 Muse 形象头像文件名（独立存储，不覆盖用户手动上传的 AvatarImage）。</summary>
    public static string MuseAvatarFileName(long accountId) => $"muse_{accountId}.png";

    public static string? ResolveEffectiveAvatarImage(Account? account)
    {
        if (account == null) return null;
        if (!string.IsNullOrWhiteSpace(account.AvatarImage)) return account.AvatarImage;
        var musePath = Path.Combine(AvatarsRoot, MuseAvatarFileName(account.Id));
        return File.Exists(musePath) ? musePath : null;
    }

    public static BitmapSource? LoadMuseAvatar(long accountId)
    {
        if (accountId <= 0) return null;
        return LoadImage(MuseAvatarFileName(accountId));
    }

    /// <summary>将从 muse.ai 页面抓取的原始图片字节居中裁方为 128×128 PNG 并原子保存为 muse_&lt;id&gt;.png。</summary>
    public static bool SaveMuseAvatarBytes(long accountId, byte[] rawBytes)
    {
        if (accountId <= 0 || rawBytes == null || rawBytes.Length == 0) return false;
        try
        {
            using var ms = new MemoryStream(rawBytes);
            var source = new BitmapImage();
            source.BeginInit();
            source.CacheOption = BitmapCacheOption.OnLoad;
            source.StreamSource = ms;
            source.EndInit();
            source.Freeze();

            var width = source.PixelWidth;
            var height = source.PixelHeight;
            if (width <= 0 || height <= 0) return false;

            var side = Math.Min(width, height);
            var x = (width - side) / 2;
            var y = (height - side) / 2;
            BitmapSource cropped = new CroppedBitmap(source, new Int32Rect(x, y, side, side));
            var scale = (double)AvatarSizePx / side;
            BitmapSource resized = new TransformedBitmap(cropped, new ScaleTransform(scale, scale));
            resized.Freeze();

            Directory.CreateDirectory(AvatarsRoot);
            var targetPath = Path.Combine(AvatarsRoot, MuseAvatarFileName(accountId));
            var tempPath = targetPath + ".tmp";

            using var outMs = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(resized));
            encoder.Save(outMs);
            var pngBytes = outMs.ToArray();

            if (File.Exists(targetPath))
            {
                try
                {
                    if (File.ReadAllBytes(targetPath).SequenceEqual(pngBytes)) return false;
                }
                catch { }
            }

            File.WriteAllBytes(tempPath, pngBytes);
            File.Move(tempPath, targetPath, overwrite: true);
            Cache[targetPath] = resized;
            return true;
        }
        catch (Exception ex)
        {
            Log.I("Avatar", "save muse avatar failed: " + ex.GetType().Name);
            return false;
        }
    }

    public static void DeleteMuseAvatar(long accountId)
    {
        if (accountId <= 0) return;
        DeleteImage(MuseAvatarFileName(accountId));
        ActiveVideoPathCache.TryRemove(accountId, out _);
        LiveVideoTiles.TryRemove(accountId, out _);
        try
        {
            var ptr = MuseActiveVideoPointerPath(accountId);
            if (File.Exists(ptr)) File.Delete(ptr);
        }
        catch { }
    }

    private static string MuseActiveVideoPointerPath(long accountId) =>
        Path.Combine(AvatarsRoot, $"muse_vid_active_{accountId}.txt");

    public static string? LoadMuseVideoPath(long accountId)
    {
        if (accountId <= 0) return null;
        if (ActiveVideoPathCache.TryGetValue(accountId, out var cached))
        {
            if (!string.IsNullOrEmpty(cached) && File.Exists(cached)) return cached;
            if (cached.Length == 0) return null;
        }
        try
        {
            var ptr = MuseActiveVideoPointerPath(accountId);
            if (File.Exists(ptr))
            {
                var path = File.ReadAllText(ptr, Encoding.UTF8).Trim();
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    ActiveVideoPathCache[accountId] = path;
                    return path;
                }
            }
        }
        catch { }
        ActiveVideoPathCache[accountId] = "";
        return null;
    }

    public static string? ActivateCachedMuseVideoIfExists(long accountId, string videoUrl)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(videoUrl)) return null;
        var target = MuseVideoUrlCachePath(videoUrl);
        if (!File.Exists(target) || new FileInfo(target).Length <= 0) return null;
        SetActiveMuseVideoPath(accountId, target);
        return target;
    }

    public static string? SaveMuseVideoByUrl(long accountId, string videoUrl, byte[] videoBytes)
    {
        if (accountId <= 0 || string.IsNullOrWhiteSpace(videoUrl)
            || videoBytes == null || videoBytes.Length < 256 || videoBytes.Length > MuseAvatarHelper.MaxVideoBytes)
            return null;
        return WriteAndActivateMuseVideo(accountId, MuseVideoUrlCachePath(videoUrl), videoBytes);
    }

    public static string? SaveMuseVideoByBytes(long accountId, string? mimeHint, byte[] videoBytes)
    {
        if (accountId <= 0 || videoBytes == null || videoBytes.Length < 256
            || videoBytes.Length > MuseAvatarHelper.MaxVideoBytes)
            return null;
        var hash = Convert.ToHexString(SHA256.HashData(videoBytes))[..16].ToLowerInvariant();
        var isWebm = (!string.IsNullOrEmpty(mimeHint) && mimeHint.Contains("webm", StringComparison.OrdinalIgnoreCase))
            || (videoBytes.Length >= 4 && videoBytes[0] == 0x1A && videoBytes[1] == 0x45
                && videoBytes[2] == 0xDF && videoBytes[3] == 0xA3);
        var target = Path.Combine(AvatarsRoot, $"muse_vid_{hash}{(isWebm ? ".webm" : ".mp4")}");
        if (File.Exists(target) && new FileInfo(target).Length == videoBytes.Length)
        {
            SetActiveMuseVideoPath(accountId, target);
            return target;
        }
        return WriteAndActivateMuseVideo(accountId, target, videoBytes);
    }

    public static bool UpdateLiveVideoTile(long accountId, string videoPath, int startPosMs, int transitionMs)
    {
        if (!LiveVideoTiles.TryGetValue(accountId, out var wr) || !wr.TryGetTarget(out var ctrl))
            return false;
        if (!ctrl.IsLoaded) return false;
        ctrl.SwitchVideo(videoPath, LoadMuseAvatar(accountId), startPosMs, transitionMs);
        return true;
    }

    private static string MuseVideoUrlCachePath(string videoUrl)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(videoUrl)))[..16].ToLowerInvariant();
        var isWebm = videoUrl.Contains(".webm", StringComparison.OrdinalIgnoreCase);
        return Path.Combine(AvatarsRoot, $"muse_vid_{hash}{(isWebm ? ".webm" : ".mp4")}");
    }

    private static string? WriteAndActivateMuseVideo(long accountId, string targetPath, byte[] videoBytes)
    {
        try
        {
            Directory.CreateDirectory(AvatarsRoot);
            var tempPath = targetPath + ".tmp";
            File.WriteAllBytes(tempPath, videoBytes);
            File.Move(tempPath, targetPath, overwrite: true);
            SetActiveMuseVideoPath(accountId, targetPath);
            PruneOldVideoCache();
            return targetPath;
        }
        catch (Exception ex)
        {
            Log.I("Avatar", "save muse video failed: " + ex.GetType().Name);
            return null;
        }
    }

    private static void SetActiveMuseVideoPath(long accountId, string absPath)
    {
        ActiveVideoPathCache[accountId] = absPath;
        try
        {
            Directory.CreateDirectory(AvatarsRoot);
            var ptr = MuseActiveVideoPointerPath(accountId);
            var tmp = ptr + ".tmp";
            File.WriteAllText(tmp, absPath, Encoding.UTF8);
            File.Move(tmp, ptr, overwrite: true);
        }
        catch { }
    }

    private static void PruneOldVideoCache()
    {
        try
        {
            if (!Directory.Exists(AvatarsRoot)) return;
            var files = Directory.GetFiles(AvatarsRoot, "muse_vid_*.*")
                .Where(f => f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .Skip(16)
                .ToList();
            foreach (var fi in files)
            {
                try { fi.Delete(); } catch { }
            }
        }
        catch { }
    }

    /// <summary>读取用户选择的图片，居中裁成正方形并缩放到 128×128 PNG 原子保存，返回文件名。</summary>
    public static string ImportImage(long accountId, string sourceFilePath)
    {
        if (!File.Exists(sourceFilePath))
            throw new FileNotFoundException("找不到所选图片文件", sourceFilePath);

        var source = new BitmapImage();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;
        source.UriSource = new Uri(sourceFilePath, UriKind.Absolute);
        source.EndInit();
        source.Freeze();

        var width = source.PixelWidth;
        var height = source.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("无法解码该图片文件");

        var side = Math.Min(width, height);
        var x = (width - side) / 2;
        var y = (height - side) / 2;
        BitmapSource cropped = new CroppedBitmap(source, new Int32Rect(x, y, side, side));
        var scale = (double)AvatarSizePx / side;
        BitmapSource resized = new TransformedBitmap(cropped, new ScaleTransform(scale, scale));
        resized.Freeze();

        Directory.CreateDirectory(AvatarsRoot);
        var fileName = $"acct_{accountId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.png";
        var targetPath = Path.Combine(AvatarsRoot, fileName);
        var tempPath = targetPath + ".tmp";

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(resized));
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            encoder.Save(fs);
        }
        File.Move(tempPath, targetPath, overwrite: true);
        Cache[targetPath] = resized;
        return fileName;
    }

    public static BitmapSource? LoadImage(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return null;
        var trimmed = pathOrFileName.Trim();
        var fullPath = Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(AvatarsRoot, Path.GetFileName(trimmed));
        if (string.IsNullOrEmpty(fullPath)) return null;
        if (Cache.TryGetValue(fullPath, out var cached)) return cached;
        if (!File.Exists(fullPath)) return null;
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            Cache[fullPath] = bmp;
            return bmp;
        }
        catch (Exception ex)
        {
            Log.I("Avatar", "load failed: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>仅删除由 AvatarStore 托管在 avatars 目录内的文件，绝不删除用户外部路径文件。</summary>
    public static void DeleteImage(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return;
        var trimmed = pathOrFileName.Trim();
        if (Path.IsPathRooted(trimmed)) return;
        var safeName = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(safeName)) return;
        var fullPath = Path.Combine(AvatarsRoot, safeName);
        Cache.TryRemove(fullPath, out _);
        Cache.TryRemove(safeName, out _);
        try
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
        catch (Exception ex)
        {
            Log.I("Avatar", "delete failed: " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// 创建圆角头像块：优先显示用户自定义图片，左侧栏（allowVideo=true）优先 24fps 硬件解码 Muse 动态视频，
    /// 否则回退静态 Muse 图或自适应单行文字头像。
    /// </summary>
    public static Border MakeAvatarTile(double size, string? text, string? avatarImage, ThemePalette palette,
        long accountId = 0, bool allowVideo = false)
    {
        var corner = size * 0.28;
        if (allowVideo && accountId > 0)
        {
            var vidPath = LoadMuseVideoPath(accountId);
            if (!string.IsNullOrEmpty(vidPath))
            {
                var ctrl = new MuseVideoAvatarControl(size, vidPath, LoadMuseAvatar(accountId));
                LiveVideoTiles[accountId] = new WeakReference<MuseVideoAvatarControl>(ctrl);
                return new Border
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(corner),
                    Background = Brushes.White,
                    Child = ctrl,
                };
            }
        }
        var bitmap = LoadImage(avatarImage);
        if (bitmap != null)
        {
            var imageBrush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(imageBrush, BitmapScalingMode.HighQuality);
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(corner),
                Background = imageBrush,
            };
        }

        var display = string.IsNullOrWhiteSpace(text) ? "m" : text.Trim();
        var (fontSize, isDefaultM, isWideOrMulti) = ComputeAdaptiveTypography(size, display);
        var textBlock = new TextBlock
        {
            Text = display,
            FontFamily = isDefaultM ? new FontFamily("Georgia") : new FontFamily("Segoe UI Emoji, Microsoft YaHei UI, Segoe UI"),
            FontWeight = FontWeights.Bold,
            FontStyle = isDefaultM ? FontStyles.Italic : FontStyles.Normal,
            FontSize = fontSize,
            Foreground = palette.Accent,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = isDefaultM ? new Thickness(0, 0, 0, size * 0.1) : new Thickness(0),
        };
        if (isWideOrMulti)
        {
            // Viewbox 兜底：极端宽组合 Emoji 也绝不截断
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(corner),
                Background = palette.TileBg,
                Padding = new Thickness(size * 0.08),
                Child = new Viewbox
                {
                    StretchDirection = StretchDirection.DownOnly,
                    Stretch = Stretch.Uniform,
                    Child = textBlock,
                },
            };
        }

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(corner),
            Background = palette.TileBg,
            Child = textBlock,
        };
    }

    private static (double FontSize, bool IsDefaultM, bool NeedsViewbox) ComputeAdaptiveTypography(double size, string text)
    {
        if (text == "m") return (size * 0.54, true, false);
        var count = new StringInfo(text).LengthInTextElements;
        var hasWide = text.Any(ch => ch > 0x2E7F || char.IsSurrogate(ch));
        if (count <= 1)
            return (size * (hasWide ? 0.46 : 0.50), false, hasWide);
        return (size * (hasWide ? 0.34 : 0.40), false, true);
    }
}
