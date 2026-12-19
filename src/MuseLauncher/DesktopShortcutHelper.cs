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

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim().TrimEnd('.');
        return string.IsNullOrEmpty(result) ? "Muse" : result;
    }
}
