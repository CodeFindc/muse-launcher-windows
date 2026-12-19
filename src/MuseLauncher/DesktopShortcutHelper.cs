using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 为指定账号创建独立的 Windows 桌面快捷方式（.lnk + 自动生成的账号头像 .ico）。
/// 双击直达该账号并全屏，仅使用 Release 允许的安全导航参数 --start_account 与 --fullscreen。
/// </summary>
public static class DesktopShortcutHelper
{
    public static string IconsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MuseLauncher", "icons");

    public static string CreateAccountShortcut(Account account, ThemePalette palette)
    {
        var iconPath = BuildIcon($"acct_{account.Id}.ico", account.Avatar, account.AvatarImage, palette);
        var displayName = string.IsNullOrWhiteSpace(account.Name) ? $"Muse {account.Id}" : account.Name;
        return WriteShortcut(displayName, $"--start_account={account.Id} --fullscreen=true", iconPath);
    }

    public static string CreatePoolShortcut(MergedAccountPool pool, Account? fallbackMember, ThemePalette palette)
    {
        var safeId = new string((pool.Id ?? "pool").Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
        if (safeId.Length == 0) safeId = "pool";
        var avatar = !string.IsNullOrWhiteSpace(pool.Avatar) ? pool.Avatar : (fallbackMember?.Avatar ?? "m");
        var avatarImg = !string.IsNullOrWhiteSpace(pool.AvatarImage) ? pool.AvatarImage : (fallbackMember?.AvatarImage ?? "");
        var iconPath = BuildIcon($"pool_{safeId}.ico", avatar, avatarImg, palette);
        var displayName = string.IsNullOrWhiteSpace(pool.Name) ? "Muse Pool" : pool.Name;
        return WriteShortcut(displayName, $"--start_pool={safeId} --fullscreen=true", iconPath);
    }

    /// <summary>
    /// 为外部 Chromium 浏览器创建带固定调试端口（如 9222）与稳定会话目录（--user-data-dir）的桌面快捷方式，
    /// 双击即可直接以稳定独立会话启动外部浏览器，MuseLauncher 可随时一键接入。
    /// </summary>
    public static string CreateExternalBrowserShortcut(
        LocalBrowserInfo browser,
        int port,
        string profileDir,
        long accountId,
        string? accountName,
        bool restoreLastSession,
        string? directProxyArg = null,
        bool forceProxy = false,
        bool blockWebRtc = true)
    {
        ArgumentNullException.ThrowIfNull(browser);
        if (port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "调试端口必须在 1 到 65535 之间");
        if (!LocalBrowserCatalog.TryNormalizeLocalExecutablePath(browser.ExecutablePath, out var normalizedExe)
            || LocalBrowserCatalog.IsUnsupportedNonChromiumExecutable(normalizedExe))
            throw new InvalidOperationException("外部浏览器可执行文件无效或不支持 CDP 调试");

        if (string.IsNullOrWhiteSpace(profileDir))
            throw new ArgumentException("外部浏览器稳定会话目录不能为空", nameof(profileDir));
        var (dirOk, normalizedProfileDir, dirErr) = LocalBrowserCatalog.ValidateStableProfileRoot(profileDir);
        if (!dirOk || string.IsNullOrWhiteSpace(normalizedProfileDir))
            throw new InvalidOperationException(dirErr ?? "外部浏览器稳定会话目录无效");

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            throw new DirectoryNotFoundException("无法访问当前用户的桌面目录");

        Directory.CreateDirectory(normalizedProfileDir);
        var args = LocalBrowserCatalog.BuildLaunchArguments(
            port,
            normalizedProfileDir,
            restoreLastSession,
            hasSavedSession: true,
            startUrl: null,
            proxyServerArg: directProxyArg,
            forceProxy: forceProxy,
            blockWebRtc: blockWebRtc);
        var argLine = string.Join(' ', args.Select(a => LocalBrowserCatalog.QuoteWindowsArgument(a, quoteShellMetachars: true)));

        var cleanBrowserName = browser.Label.Split('(')[0].Replace("[自定义]", "").Trim();
        if (string.IsNullOrWhiteSpace(cleanBrowserName)) cleanBrowserName = "Browser";
        var acctSuffix = string.IsNullOrWhiteSpace(accountName) ? "" : ("-" + accountName.Trim());
        var fixedTail = (accountId > 0 ? $" [acct{accountId}]" : "") + $" ({port})";
        // 先截断前缀再拼接固定后缀 [acct{id}] ({port})，并保证整条桌面路径 <= 240 字符，绝不裁掉账号区分标识
        var maxPathFileNameLen = Math.Max(20, Math.Min(80, 240 - desktop.Length - 5));
        var maxPrefixLen = Math.Max(8, maxPathFileNameLen - fixedTail.Length);
        var prefix = SanitizeFileName($"Muse {cleanBrowserName}{acctSuffix}", maxPrefixLen);
        var safeName = SanitizeFileName(prefix + fixedTail, maxPathFileNameLen);
        var shortcutPath = Path.Combine(desktop, safeName + ".lnk");
        var desc = $"Muse 外部浏览器 ({cleanBrowserName} · 端口 {port} · 稳定会话目录)";
        WriteShellLink(
            shortcutPath,
            normalizedExe,
            argLine,
            Path.GetDirectoryName(normalizedExe) ?? "",
            desc,
            normalizedExe);
        return shortcutPath;
    }

    private static string WriteShortcut(string displayName, string arguments, string iconPath)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            throw new InvalidOperationException("无法定位当前启动器可执行文件");

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            throw new DirectoryNotFoundException("无法访问当前用户的桌面目录");

        var safeName = SanitizeFileName(displayName);
        var shortcutPath = Path.Combine(desktop, safeName + ".lnk");
        var desc = Strings.F(nameof(Strings.ShortcutDescFmt), displayName);
        WriteShellLink(
            shortcutPath,
            exePath,
            arguments,
            Path.GetDirectoryName(exePath) ?? "",
            desc,
            File.Exists(iconPath) ? iconPath : null);
        return shortcutPath;
    }

    /// <summary>使用标准 Win32 COM IShellLinkW + IPersistFile 写入桌面 .lnk 快捷方式。</summary>
    internal static void WriteShellLink(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDirectory,
        string description,
        string? iconPath)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(targetPath);
            if (!string.IsNullOrEmpty(arguments)) link.SetArguments(arguments);
            if (!string.IsNullOrEmpty(workingDirectory)) link.SetWorkingDirectory(workingDirectory);
            if (!string.IsNullOrEmpty(description))
                link.SetDescription(description.Length > 260 ? description[..260] : description);
            if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
                link.SetIconLocation(iconPath, 0);

            var persistFile = (IPersistFile)link;
            persistFile.Save(shortcutPath, true);
        }
        finally
        {
            if (Marshal.IsComObject(link))
                Marshal.ReleaseComObject(link);
        }
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    private static string BuildIcon(string fileName, string? avatar, string? avatarImage, ThemePalette palette)
    {
        Directory.CreateDirectory(IconsRoot);
        var iconPath = Path.Combine(IconsRoot, fileName);
        const int size = 64;

        var tile = AvatarStore.MakeAvatarTile(size, avatar, avatarImage, palette);
        tile.Measure(new Size(size, size));
        tile.Arrange(new Rect(0, 0, size, size));
        tile.UpdateLayout();

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(tile);

        using var pngStream = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        encoder.Save(pngStream);
        var pngBytes = pngStream.ToArray();

        // 构造标准单帧 PNG-in-ICO（Windows Vista+ 原生支持）
        var icoBytes = new byte[22 + pngBytes.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(icoBytes.AsSpan(0, 2), 0); // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(icoBytes.AsSpan(2, 2), 1); // Type = ICO
        BinaryPrimitives.WriteUInt16LittleEndian(icoBytes.AsSpan(4, 2), 1); // Count = 1
        icoBytes[6] = size;                                                  // Width
        icoBytes[7] = size;                                                  // Height
        icoBytes[8] = 0;                                                     // Colors
        icoBytes[9] = 0;                                                     // Reserved
        BinaryPrimitives.WriteUInt16LittleEndian(icoBytes.AsSpan(10, 2), 1); // Planes
        BinaryPrimitives.WriteUInt16LittleEndian(icoBytes.AsSpan(12, 2), 32);// BitCount
        BinaryPrimitives.WriteUInt32LittleEndian(icoBytes.AsSpan(14, 4), (uint)pngBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(icoBytes.AsSpan(18, 4), 22);// Offset
        Buffer.BlockCopy(pngBytes, 0, icoBytes, 22, pngBytes.Length);

        var tempPath = iconPath + ".tmp";
        File.WriteAllBytes(tempPath, icoBytes);
        File.Move(tempPath, iconPath, overwrite: true);
        return iconPath;
    }

    private static readonly HashSet<string> ReservedWinFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static string SanitizeFileName(string name, int maxLength = 80)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim().TrimEnd(' ', '.');
        if (result.Length > maxLength)
            result = result[..maxLength].TrimEnd(' ', '.');
        var dot = result.IndexOf('.');
        var stem = (dot >= 0 ? result[..dot] : result).TrimEnd(' ', '.');
        if (string.IsNullOrEmpty(result) || ReservedWinFileNames.Contains(stem))
            return "Muse_" + (string.IsNullOrEmpty(result) ? "Shortcut" : result);
        return result;
    }
}
