using Microsoft.Win32;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// Windows 注册表浏览器扫描器：优先扫描 HKLM 再扫描 HKCU（64位与32位视图）中的
/// Clients\StartMenuInternet 与 App Paths；所有提取路径均在触盘前经 TryNormalizeLocalExecutablePath
/// 严格拦截 UNC / 网络盘 / 相对路径 / 非 .exe，杜绝 SMB Net-NTLMv2 泄露与低权限 HKCU 劫持。
/// </summary>
internal static class WindowsBrowserScanner
{
    private static readonly string[] KnownAppPathExes =
    {
        "chrome.exe",
        "msedge.exe",
        "brave.exe",
        "vivaldi.exe",
        "opera.exe",
        "chromium.exe",
        "thorium.exe",
        "arc.exe",
        "360chromex.exe",
        "360chrome.exe",
        "qqbrowser.exe",
        "comet.exe",
        "quark.exe",
        "browser.exe",
    };

    public static IReadOnlyList<LocalBrowserInfo> DetectAllSupportedBrowsers(string? customExePath = null)
        => LocalBrowserCatalog.DetectInstalledBrowsers(customExePath, ScanRegistryCandidates());

    public static IReadOnlyList<DiscoveredBrowserCandidate> ScanRegistryCandidates()
    {
        var list = new List<DiscoveredBrowserCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? rawCmdOrPath, string? displayName, string source)
        {
            var exe = LocalBrowserCatalog.TryExtractExecutableFromShellCommand(rawCmdOrPath)
                ?? (rawCmdOrPath ?? "").Trim().Trim('"');
            // 触盘前先剔除非 Chromium 黑名单（iexplore/firefox/cmd 等），避免无意义磁盘访问
            if (LocalBrowserCatalog.IsUnsupportedNonChromiumExecutable(exe))
                return;
            if (!LocalBrowserCatalog.TryNormalizeLocalExecutablePath(exe, out var full))
                return;
            if (!seen.Add(full)) return;
            list.Add(new DiscoveredBrowserCandidate(full, displayName, source));
        }

        // HKLM 严格优先于可由低权限篡改的 HKCU
        var hives = new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser };
        var views = new[] { RegistryView.Registry64, RegistryView.Registry32 };

        foreach (var hive in hives)
        {
            foreach (var view in views)
            {
                ScanStartMenuInternet(hive, view, AddCandidate);
                ScanAppPaths(hive, view, AddCandidate);
            }
        }

        return list;
    }

    private static void ScanStartMenuInternet(
        RegistryHive hive,
        RegistryView view,
        Action<string?, string?, string> add)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var root = baseKey.OpenSubKey(@"SOFTWARE\Clients\StartMenuInternet");
            if (root == null) return;
            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var sub = root.OpenSubKey(subName);
                    if (sub == null) continue;
                    var displayName = sub.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(displayName))
                        displayName = subName;
                    using var cmdKey = sub.OpenSubKey(@"shell\open\command");
                    var cmd = cmdKey?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(cmd))
                        add(cmd, displayName, "registry");
                }
                catch { }
            }
        }
        catch { }
    }

    private static void ScanAppPaths(
        RegistryHive hive,
        RegistryView view,
        Action<string?, string?, string> add)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var root = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
            if (root == null) return;
            foreach (var exeName in KnownAppPathExes)
            {
                try
                {
                    using var sub = root.OpenSubKey(exeName);
                    var rawPath = sub?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(rawPath))
                        add(rawPath, null, "registry");
                }
                catch { }
            }
        }
        catch { }
    }
}
