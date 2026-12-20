using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

public sealed record LocalBrowserInfo(
    string Kind,
    string Label,
    string ExecutablePath,
    string Source = "path",
    string Version = "");

public sealed record DiscoveredBrowserCandidate(
    string ExecutablePath,
    string? DisplayName = null,
    string Source = "registry");

public sealed record CdpBrowserEndpoint(
    int Port,
    string BrowserVersion,
    string UserAgent,
    string WebSocketDebuggerUrl);

public sealed record CdpTabTarget(
    string Id,
    string Type,
    string Title,
    string Url,
    string WebSocketDebuggerUrl);

public sealed class BrowserPortLease
{
    public long AccountId { get; set; }
    public string LeaseToken { get; set; } = "";
    public string ProfileDir { get; set; } = "";
    public string BrowserKind { get; set; } = "";
    public string RawProxy { get; set; } = "";
    public bool ForceProxy { get; set; }
    public int ProcessId { get; set; }
    public long ProcessStartTimeUtcTicks { get; set; }
    public bool IsShortcutLease { get; set; }
    public long UpdatedUtcTicks { get; set; }
}

public sealed class LocalBrowserConfig
{
    public string SelectedExecutablePath { get; set; } = "";
    public string CustomExecutablePath { get; set; } = "";
    public int DebugPort { get; set; } = LocalBrowserCatalog.DefaultDebugPort;
    /// <summary>用户自定义的稳定会话根目录（空值表示默认 %LOCALAPPDATA%\MuseLauncher\LocalBrowserProfiles）。</summary>
    public string StableProfileRoot { get; set; } = "";
    /// <summary>追加式持久化的历史自定义稳定根目录，确保切换或恢复默认后旧会话目录仍受 LocalFilesPolicy 保护。</summary>
    public List<string> ProtectedProfileRoots { get; set; } = new();
    /// <summary>持久化端口归属租约（跨重启 / 桌面快捷方式仍能识别原归属账号，阻断跨号 CDP 劫持）。</summary>
    public Dictionary<string, BrowserPortLease> PortOwnerLeases { get; set; } = new(StringComparer.Ordinal);
    /// <summary>按账号持久化的官方 chrome_extension 风格节点 ID（chrome-ext.&lt;guid&gt;），确保跨重启保持同一浏览器端点身份。</summary>
    public Dictionary<string, string> AccountExtensionClientIds { get; set; } = new(StringComparer.Ordinal);
    /// <summary>启动已有会话目录时自动带上 --restore-last-session 恢复上次标签页。</summary>
    public bool RestoreLastSession { get; set; } = true;
    /// <summary>退出 MuseLauncher 时保留无内置代理桥且非强制代理的外部浏览器运行（默认关闭，需用户显式开启）。</summary>
    public bool KeepBrowserRunningOnExit { get; set; } = false;
    /// <summary>允许 Muse 通过官方 browser.endpoint.v1 端点自主新开标签、导航与操作已连接本地浏览器（对标官方「Use this browser」，仍受 Esc 紧急接管、SSRF/黑名单与密码脱敏硬保护）。</summary>
    public bool EndpointFullControl { get; set; } = true;
}

public static class LocalBrowserConfigStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "local_browser_config.json");

    public static LocalBrowserConfig Load(string? configPath = null)
    {
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        lock (Gate)
        {
            var cfg = LoadCoreUnlocked(path, out var transientError);
            if (cfg != null) return cfg;
            if (transientError)
            {
                Thread.Sleep(50);
                cfg = LoadCoreUnlocked(path, out _);
                if (cfg != null) return cfg;
            }
            return new LocalBrowserConfig();
        }
    }

    private static LocalBrowserConfig? LoadCoreUnlocked(string path, out bool transientError)
    {
        transientError = false;
        try
        {
            if (!File.Exists(path))
                return new LocalBrowserConfig();
            var raw = File.ReadAllText(path, Encoding.UTF8);
            var cfg = JsonSerializer.Deserialize<LocalBrowserConfig>(raw);
            if (cfg != null)
            {
                cfg.SelectedExecutablePath ??= "";
                cfg.CustomExecutablePath ??= "";
                cfg.StableProfileRoot ??= "";
                cfg.ProtectedProfileRoots ??= new();
                cfg.PortOwnerLeases ??= new(StringComparer.Ordinal);
                cfg.AccountExtensionClientIds ??= new(StringComparer.Ordinal);
                if (cfg.DebugPort is <= 0 or > 65535)
                    cfg.DebugPort = LocalBrowserCatalog.DefaultDebugPort;
                return cfg;
            }
            return new LocalBrowserConfig();
        }
        catch (JsonException)
        {
            return new LocalBrowserConfig();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 遇杀软扫描锁等瞬时 I/O 异常时绝不回退空配置，防止写入方把全部租约与历史受保护目录清空覆盖
            transientError = true;
            return null;
        }
        catch
        {
            return new LocalBrowserConfig();
        }
    }

    public static void Save(LocalBrowserConfig config, string? configPath = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        if (config.DebugPort is <= 0 or > 65535)
            config.DebugPort = LocalBrowserCatalog.DefaultDebugPort;
        lock (Gate)
        {
            var existing = LoadCoreUnlocked(path, out var transientError);
            if (existing == null || transientError)
                throw new IOException("配置文件暂时被占用，已中止保存以防丢失端口租约与受保护目录。");

            config.ProtectedProfileRoots = MergeProtectedRoots(
                existing.ProtectedProfileRoots,
                config.ProtectedProfileRoots,
                existing.StableProfileRoot,
                config.StableProfileRoot);
            // 端口租约与扩展节点 ID 唯一权威来源是磁盘，绝不用旧 UI 内存快照覆写
            config.PortOwnerLeases = new Dictionary<string, BrowserPortLease>(existing.PortOwnerLeases, StringComparer.Ordinal);
            config.AccountExtensionClientIds = new Dictionary<string, string>(existing.AccountExtensionClientIds, StringComparer.Ordinal);

            WriteAtomicUnlocked(path, config);
        }
    }

    /// <summary>按账号获取或持久化生成 chrome-ext.&lt;guid&gt; 浏览器端点节点 ID。</summary>
    public static string GetOrCreateExtensionClientId(long accountId, string? configPath = null)
    {
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        var key = accountId.ToString(CultureInfo.InvariantCulture);
        lock (Gate)
        {
            var cfg = LoadCoreUnlocked(path, out var transientError);
            if (cfg == null || transientError)
                return $"chrome-ext.{Guid.NewGuid():D}";
            if (cfg.AccountExtensionClientIds.TryGetValue(key, out var existing)
                && !string.IsNullOrWhiteSpace(existing)
                && existing.StartsWith("chrome-ext.", StringComparison.Ordinal))
            {
                return existing;
            }
            var created = $"chrome-ext.{Guid.NewGuid():D}";
            cfg.AccountExtensionClientIds[key] = created;
            try { WriteAtomicUnlocked(path, cfg); } catch { }
            return created;
        }
    }

    public static List<string> CollectAllProtectedRoots(LocalBrowserConfig cfg)
    {
        if (cfg == null) return new List<string>();
        // 将当前尚未创建的 StableProfileRoot 传入 extra2（allowNonExistent = true），防止首次选定目录在创建前漏保护
        return MergeProtectedRoots(cfg.ProtectedProfileRoots, null, null, cfg.StableProfileRoot);
    }

    public static void RecordPortLease(int port, BrowserPortLease lease, string? configPath = null)
    {
        if (port is <= 0 or > 65535 || lease == null || lease.AccountId <= 0) return;
        if (string.IsNullOrWhiteSpace(lease.LeaseToken))
            lease.LeaseToken = Guid.NewGuid().ToString("N");
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        lock (Gate)
        {
            var cfg = LoadCoreUnlocked(path, out var transientError);
            if (cfg == null || transientError) return;
            cfg.PortOwnerLeases[port.ToString(CultureInfo.InvariantCulture)] = lease;
            WriteAtomicUnlocked(path, cfg);
        }
    }

    public static void ClearPortLease(
        int port,
        long? onlyIfAccountId = null,
        string? onlyIfLeaseToken = null,
        string? configPath = null)
    {
        if (port is <= 0 or > 65535) return;
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        lock (Gate)
        {
            var cfg = LoadCoreUnlocked(path, out var transientError);
            if (cfg == null || transientError) return;
            var key = port.ToString(CultureInfo.InvariantCulture);
            if (!cfg.PortOwnerLeases.TryGetValue(key, out var cur)) return;
            if (onlyIfAccountId.HasValue && cur.AccountId != onlyIfAccountId.Value) return;
            if (!string.IsNullOrEmpty(onlyIfLeaseToken)
                && !string.Equals(cur.LeaseToken, onlyIfLeaseToken, StringComparison.Ordinal))
                return;
            cfg.PortOwnerLeases.Remove(key);
            WriteAtomicUnlocked(path, cfg);
        }
    }

    public static BrowserPortLease? TryGetPortLease(int port, string? configPath = null)
    {
        if (port is <= 0 or > 65535) return null;
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        lock (Gate)
        {
            var cfg = LoadCoreUnlocked(path, out _);
            if (cfg == null) return null;
            return cfg.PortOwnerLeases.TryGetValue(port.ToString(CultureInfo.InvariantCulture), out var lease)
                ? lease
                : null;
        }
    }

    private static List<string> MergeProtectedRoots(
        IEnumerable<string>? a,
        IEnumerable<string>? b,
        string? extra1,
        string? extra2)
    {
        var defaultNorm = Path.GetFullPath(LocalBrowserCatalog.ProfilesRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        void TryAdd(string? raw, bool allowNonExistent)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var (ok, norm, _) = LocalBrowserCatalog.ValidateStableProfileRoot(raw);
            if (!ok || string.IsNullOrWhiteSpace(norm)) return;
            if (string.Equals(norm, defaultNorm, StringComparison.OrdinalIgnoreCase)) return;
            if (!allowNonExistent && !Directory.Exists(norm)) return;
            if (seen.Add(norm)) result.Add(norm);
        }

        if (a != null) foreach (var item in a) TryAdd(item, allowNonExistent: false);
        if (b != null) foreach (var item in b) TryAdd(item, allowNonExistent: false);
        TryAdd(extra1, allowNonExistent: false);
        TryAdd(extra2, allowNonExistent: true);
        return result;
    }

    private static void WriteAtomicUnlocked(string path, LocalBrowserConfig config)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var tmp = path + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOpts), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}

/// <summary>
/// Windows 本地浏览器发现、CDP 调试端口探测与稳定会话目录启动器
/// （自动扫描 Chrome / Edge / Brave / Vivaldi / Opera / Chromium / Supermium / Thorium / Arc / 360 极速 / 注册表 Chromium 浏览器）。
/// 所有本地 CDP HTTP 请求严格强制 UseProxy = false（仅访问 127.0.0.1，绝不经过账号外部代理）。
/// </summary>
public static class LocalBrowserCatalog
{
    public const int DefaultDebugPort = 9222;
    public static readonly int[] CommonDebugPorts = { 9222, 9223, 9229, 9333 };
    private const string SessionMarkerFileName = ".muse_session_ready";

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly HashSet<string> UnsupportedBrowserExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "iexplore.exe",
        "firefox.exe",
        "waterfox.exe",
        "librewolf.exe",
        "zen.exe",
        "floorp.exe",
        "palemoon.exe",
        "seamonkey.exe",
        "tor.exe",
        "safari.exe",
        "msedgewebview2.exe",
        "chrome_proxy.exe",
        "edge_proxy.exe",
        "brave_proxy.exe",
        "elevation_service.exe",
        "notification_helper.exe",
        "setup.exe",
        "uninstall.exe",
        "unins000.exe",
        "updater.exe",
        "cmd.exe",
        "powershell.exe",
        "pwsh.exe",
        "wscript.exe",
        "cscript.exe",
        "mshta.exe",
        "rundll32.exe",
        "regsvr32.exe",
        "explorer.exe",
        "conhost.exe",
        "wt.exe",
    };

    private sealed class ManagedBrowserEntry
    {
        public int Port { get; }
        public Process Process { get; }
        public IAsyncDisposable? ProxyBridge { get; }
        public long AccountId { get; }
        public string RawProxy { get; }
        public bool ForceProxy { get; }
        public string ProfileDir { get; }
        public string BrowserKind { get; }
        public string LeaseToken { get; }
        public volatile bool KeepAliveOnAppExit;

        public ManagedBrowserEntry(
            int port,
            Process process,
            IAsyncDisposable? proxyBridge,
            long accountId,
            string rawProxy,
            bool forceProxy,
            string profileDir,
            string browserKind,
            string leaseToken,
            bool keepAliveOnAppExit)
        {
            Port = port;
            Process = process;
            ProxyBridge = proxyBridge;
            AccountId = accountId;
            RawProxy = rawProxy;
            ForceProxy = forceProxy;
            ProfileDir = profileDir;
            BrowserKind = browserKind;
            LeaseToken = leaseToken;
            KeepAliveOnAppExit = keepAliveOnAppExit;
        }
    }

    private static readonly ConcurrentDictionary<int, ManagedBrowserEntry> LaunchedBrowsers = new();
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> PortLaunchLocks = new();
    private static volatile string[] extraProtectedProfileRoots = Array.Empty<string>();

    static LocalBrowserCatalog()
    {
        // ProcessExit 预算严格限制在 2s 内，避免操作系统提前强杀截断清理
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CloseAllLaunchedBrowsers(respectKeepAlive: true, waitExitMs: 800, bridgeTimeoutMs: 600);
    }

    public static string ProfilesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "LocalBrowserProfiles");

    /// <summary>记录所有启用过及当前启用的自定义稳定会话根目录，供 LocalFilesPolicy 联动保护，防止 AI 文件工具读写外部浏览器会话数据。</summary>
    public static void SetExtraProtectedProfileRoots(IEnumerable<string>? customRoots)
    {
        if (customRoots == null)
        {
            extraProtectedProfileRoots = Array.Empty<string>();
            return;
        }
        var defaultNorm = NormalizeDirPath(ProfilesRoot);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in customRoots)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var (ok, normalized, _) = ValidateStableProfileRoot(raw);
            if (ok && !string.IsNullOrWhiteSpace(normalized)
                && !string.Equals(normalized, defaultNorm, StringComparison.OrdinalIgnoreCase)
                && set.Add(normalized))
            {
                list.Add(normalized);
            }
        }
        extraProtectedProfileRoots = list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }

    public static void SetExtraProtectedProfileRoot(string? customRoot)
        => SetExtraProtectedProfileRoots(string.IsNullOrWhiteSpace(customRoot) ? null : new[] { customRoot });

    public static string[] GetExtraProtectedProfileRoots() => extraProtectedProfileRoots;

    public static string GetExtraProtectedProfileRoot()
        => extraProtectedProfileRoots.Length > 0 ? extraProtectedProfileRoots[0] : "";

    /// <summary>校验稳定会话根目录：严格拦截混合斜杠 UNC、网络盘、相对路径、控制字符、NTFS ADS、8.3 短名/软链绕过、系统目录、%USERPROFILE% 及各浏览器默认 User Data 目录。</summary>
    public static (bool Ok, string NormalizedPath, string? Error) ValidateStableProfileRoot(string? customRoot)
    {
        if (string.IsNullOrWhiteSpace(customRoot))
            return (true, NormalizeDirPath(ProfilesRoot), null);
        if (customRoot.Any(char.IsControl))
            return (false, "", "目录路径包含非法控制字符");

        var raw = customRoot.Trim().Trim('"');
        if (raw.Length < 3)
            return (false, "", "稳定会话目录必须是完整的本地磁盘绝对路径（例如 D:\\MuseBrowserProfiles）");
        if (raw.IndexOfAny(new[] { '*', '?', '<', '>', '|', '"' }) >= 0)
            return (false, "", "目录路径包含非法字符");

        // 统一斜杠后再校验 UNC、盘符绝对路径与额外冒号（NTFS ADS），杜绝短字符串越界及 \/host\share、C:rel、\rel 绕过
        var slashNorm = raw.Replace('/', '\\');
        if (slashNorm.StartsWith("\\\\", StringComparison.Ordinal))
            return (false, "", "稳定会话目录必须是本地磁盘路径，不支持网络共享 UNC 路径");
        if (!Path.IsPathFullyQualified(slashNorm) || !IsDriveLetterAbsolutePath(slashNorm))
            return (false, "", "稳定会话目录必须是完整的本地磁盘绝对路径（例如 D:\\MuseBrowserProfiles）");
        if (slashNorm.IndexOf(':', 2) >= 0)
            return (false, "", "目录路径不允许包含额外冒号或 NTFS 备用数据流");

        string full;
        try
        {
            full = NormalizeDirPath(Path.GetFullPath(slashNorm));
        }
        catch (Exception ex)
        {
            return (false, "", "目录路径格式无效：" + ex.Message);
        }

        if (!IsDriveLetterAbsolutePath(full))
            return (false, "", "稳定会话目录必须是完整的本地磁盘绝对路径");

        try
        {
            var rootLetter = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(rootLetter) && new DriveInfo(rootLetter).DriveType == DriveType.Network)
                return (false, "", "稳定会话目录不支持映射网络驱动器，请选择本地磁盘目录");
        }
        catch { }

        if (HasReservedDeviceNameSegment(full))
            return (false, "", "目录路径包含 Windows 保留设备名");

        // 借助 Win32 GetFinalPathNameByHandleW 穿透所有祖先 NTFS Junction/Symlink 与 8.3 短路径（Fail-Closed）
        var (resolvedReal, _, resolveErr) = LocalFilesPolicy.ResolveRealFinalPathFailClosed(full);
        if (string.IsNullOrWhiteSpace(resolvedReal))
            return (false, "", resolveErr ?? "无法安全解析该目录的真实磁盘路径（可能包含受限或悬挂软链）");
        if (!IsDriveLetterAbsolutePath(resolvedReal))
            return (false, "", "解析后的真实路径不是本地磁盘路径，已拒绝");

        var toCheck = string.Equals(full, resolvedReal, StringComparison.OrdinalIgnoreCase)
            ? new[] { full }
            : new[] { full, resolvedReal };

        static void ExpandWithReal(List<string> target, string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                var n = NormalizeDirPath(p);
                target.Add(n);
                var (r, _, _) = LocalFilesPolicy.ResolveRealFinalPathFailClosed(n);
                if (!string.IsNullOrWhiteSpace(r) && !string.Equals(r, n, StringComparison.OrdinalIgnoreCase))
                    target.Add(r);
            }
            catch { }
        }

        var localAppDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingAppDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfileDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var defaultProfilesVariants = new List<string>();
        ExpandWithReal(defaultProfilesVariants, ProfilesRoot);

        var localMuseVariants = new List<string>();
        if (!string.IsNullOrWhiteSpace(localAppDir))
            ExpandWithReal(localMuseVariants, Path.Combine(localAppDir, "MuseLauncher"));

        var userProfileVariants = new List<string>();
        ExpandWithReal(userProfileVariants, userProfileDir);

        // 精确禁止将 Desktop / Documents / Downloads 等用户公共目录根目录直接设为会话目录（否则同步屏蔽整目录破坏本地文件功能）
        var exactProtectedUserDirs = new List<string>();
        ExpandWithReal(exactProtectedUserDirs, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        ExpandWithReal(exactProtectedUserDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        ExpandWithReal(exactProtectedUserDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        ExpandWithReal(exactProtectedUserDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        ExpandWithReal(exactProtectedUserDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        if (!string.IsNullOrWhiteSpace(userProfileDir))
            ExpandWithReal(exactProtectedUserDirs, Path.Combine(userProfileDir, "Downloads"));

        var blockedRoots = new List<string>();
        ExpandWithReal(blockedRoots, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        ExpandWithReal(blockedRoots, Environment.GetFolderPath(Environment.SpecialFolder.System));
        ExpandWithReal(blockedRoots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        ExpandWithReal(blockedRoots, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        if (!string.IsNullOrWhiteSpace(roamingAppDir))
            ExpandWithReal(blockedRoots, Path.Combine(roamingAppDir, "MuseLauncher"));

        var defaultUserDataDirs = BuildBrowserDefaultUserDataDirs();

        foreach (var cand in toCheck)
        {
            // 拒绝盘符根目录（如 C:\ / D:\）
            var root = Path.GetPathRoot(cand);
            if (!string.IsNullOrEmpty(root)
                && string.Equals(cand.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return (false, "", "不能直接使用磁盘根目录作为会话目录，请指定子文件夹（例如 D:\\MuseBrowserProfiles）");

            // 拒绝 %USERPROFILE% 及其任意祖先目录（如 C:\Users），防止封死整个用户主目录的本地文件功能
            foreach (var upVar in userProfileVariants)
            {
                if (IsSameOrChildPath(upVar, cand))
                    return (false, "", "不能将用户主目录或其上级目录（如 C:\\Users）设为会话目录，请指定专用子文件夹（例如 D:\\MuseBrowserProfiles）");
            }

            // 拒绝直接将 Desktop / Documents / Downloads 等常用目录根设为会话目录
            foreach (var uDir in exactProtectedUserDirs)
            {
                if (string.Equals(cand, uDir, StringComparison.OrdinalIgnoreCase))
                    return (false, "", $"不能直接将常用个人文件夹根设为浏览器会话目录，请在其下新建专用子文件夹：{uDir}");
            }

            // 拒绝 %LOCALAPPDATA%\MuseLauncher（仅放行专用 ProfilesRoot 及其子目录）
            var inLocalMuse = localMuseVariants.Any(m => IsSameOrChildPath(cand, m));
            var inDefaultProfiles = defaultProfilesVariants.Any(dp => IsSameOrChildPath(cand, dp));
            if (inLocalMuse && !inDefaultProfiles)
                return (false, "", "不能将 MuseLauncher 内部数据目录设为浏览器会话目录，请使用专用子目录");

            foreach (var normBlk in blockedRoots)
            {
                if (IsSameOrChildPath(cand, normBlk))
                    return (false, "", $"不能将系统目录或 Muse 账密目录设为浏览器会话目录：{normBlk}");
            }

            foreach (var normDef in defaultUserDataDirs)
            {
                if (IsSameOrChildPath(cand, normDef))
                    return (false, "", "Chrome/Edge 136+ 禁止在浏览器默认 User Data 目录启用调试端口，请使用独立的稳定目录。");
            }
        }

        return (true, resolvedReal, null);
    }

    private static List<string> BuildBrowserDefaultUserDataDirs()
    {
        var list = new List<string>();
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roamingApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        void Add(string? baseDir, params string[] parts)
        {
            if (string.IsNullOrWhiteSpace(baseDir)) return;
            var all = new string[parts.Length + 1];
            all[0] = baseDir;
            Array.Copy(parts, 0, all, 1, parts.Length);
            try
            {
                var n = NormalizeDirPath(Path.Combine(all));
                list.Add(n);
                var (r, _, _) = LocalFilesPolicy.ResolveRealFinalPathFailClosed(n);
                if (!string.IsNullOrWhiteSpace(r) && !string.Equals(r, n, StringComparison.OrdinalIgnoreCase))
                    list.Add(r);
            }
            catch { }
        }

        Add(localApp, "Google", "Chrome", "User Data");
        Add(localApp, "Google", "Chrome Beta", "User Data");
        Add(localApp, "Google", "Chrome Dev", "User Data");
        Add(localApp, "Google", "Chrome SxS", "User Data");
        Add(localApp, "Microsoft", "Edge", "User Data");
        Add(localApp, "Microsoft", "Edge Beta", "User Data");
        Add(localApp, "Microsoft", "Edge Dev", "User Data");
        Add(localApp, "Microsoft", "Edge SxS", "User Data");
        Add(localApp, "BraveSoftware", "Brave-Browser", "User Data");
        Add(localApp, "BraveSoftware", "Brave-Browser-Beta", "User Data");
        Add(localApp, "BraveSoftware", "Brave-Browser-Nightly", "User Data");
        Add(localApp, "Vivaldi", "User Data");
        Add(localApp, "Chromium", "User Data");
        Add(localApp, "Supermium", "User Data");
        Add(localApp, "Thorium", "User Data");
        Add(localApp, "CentBrowser", "User Data");
        Add(localApp, "Arc", "User Data");
        Add(localApp, "360Chrome", "Chrome", "User Data");
        Add(localApp, "360ChromeX", "Chrome", "User Data");
        Add(localApp, "Yandex", "YandexBrowser", "User Data");
        Add(localApp, "Quark", "User Data");
        Add(localApp, "Opera Software", "Opera Stable");
        Add(localApp, "Opera Software", "Opera GX Stable");
        Add(roamingApp, "Opera Software", "Opera Stable");
        Add(roamingApp, "Opera Software", "Opera GX Stable");
        return list;
    }

    private static bool IsDriveLetterAbsolutePath(string p)
        => p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';

    private static bool HasReservedDeviceNameSegment(string path)
    {
        foreach (var seg in path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg.Length >= 2 && seg[1] == ':') continue;
            var trimmed = seg.TrimEnd(' ', '.');
            var dot = trimmed.IndexOf('.');
            var stem = dot >= 0 ? trimmed[..dot] : trimmed;
            if (ReservedDeviceNames.Contains(stem)) return true;
        }
        return false;
    }

    /// <summary>
    /// 解析指定浏览器与账号对应的稳定会话目录（与端口号彻底解耦，更换 9222/9223 不会丢失 Cookie 与登录态）。
    /// 若此前存在旧版带端口后缀的会话目录且当前未锁定，可选自动无损迁移。
    /// </summary>
    public static string ResolveStableProfileDirectory(
        string? browserKind,
        long accountId,
        string? customProfileRoot = null,
        string? browserExePath = null,
        int? legacyPortHint = null,
        bool migrateLegacyIfSafe = false)
    {
        var (ok, baseRoot, _) = ValidateStableProfileRoot(customProfileRoot);
        if (!ok || string.IsNullOrWhiteSpace(baseRoot))
            baseRoot = NormalizeDirPath(ProfilesRoot);

        var safeKind = BuildStableBrowserKindKey(browserKind, browserExePath);
        var folderName = accountId > 0 ? $"{safeKind}_acct{accountId}" : $"{safeKind}_default";
        var stableDir = Path.Combine(baseRoot, folderName);

        if (migrateLegacyIfSafe
            && string.Equals(baseRoot, NormalizeDirPath(ProfilesRoot), StringComparison.OrdinalIgnoreCase)
            && !HasSavedSession(stableDir))
        {
            TryMigrateLegacyPortProfile(baseRoot, safeKind, accountId, legacyPortHint, stableDir);
        }

        return stableDir;
    }

    private static string BuildStableBrowserKindKey(string? browserKind, string? browserExePath)
    {
        var safeKind = new string((browserKind ?? "chrome")
            .Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray())
            .ToLowerInvariant();
        if (string.IsNullOrEmpty(safeKind)) safeKind = "browser";
        if (safeKind == "custom" && !string.IsNullOrWhiteSpace(browserExePath))
        {
            try
            {
                var norm = Path.GetFullPath(browserExePath.Trim()).ToLowerInvariant();
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..8].ToLowerInvariant();
                return $"custom_{hash}";
            }
            catch { }
        }
        return safeKind;
    }

    private static void TryMigrateLegacyPortProfile(
        string baseRoot,
        string safeKind,
        long accountId,
        int? legacyPortHint,
        string targetStableDir)
    {
        var legacyPorts = new List<int>();
        if (legacyPortHint is > 0 and <= 65535) legacyPorts.Add(legacyPortHint.Value);
        if (!legacyPorts.Contains(DefaultDebugPort)) legacyPorts.Add(DefaultDebugPort);
        foreach (var p in CommonDebugPorts)
            if (!legacyPorts.Contains(p)) legacyPorts.Add(p);

        foreach (var p in legacyPorts)
        {
            var legacyName = accountId > 0 ? $"{safeKind}_acct{accountId}_{p}" : $"{safeKind}_{p}";
            var legacyDir = Path.Combine(baseRoot, legacyName);
            if (!Directory.Exists(legacyDir) || !HasSavedSession(legacyDir)) continue;
            var deletedEmptyTarget = false;
            try
            {
                if (Directory.Exists(targetStableDir))
                {
                    if (Directory.EnumerateFileSystemEntries(targetStableDir).Any())
                        return;
                    Directory.Delete(targetStableDir, false);
                    deletedEmptyTarget = true;
                }
                Directory.Move(legacyDir, targetStableDir);
                return;
            }
            catch
            {
                // 若旧目录正被运行中浏览器占用导致迁移失败，恢复原先存在的空目标目录，绝不丢目录
                if (deletedEmptyTarget)
                {
                    try { Directory.CreateDirectory(targetStableDir); } catch { }
                }
            }
        }
    }

    /// <summary>检测指定稳定会话目录中是否已保存过会话（仅查自建哨兵文件或非敏感 Default\Preferences，绝不探测 Cookies/Local State 以规避 AV 启发式误报）。</summary>
    public static bool HasSavedSession(string? profileDir)
    {
        if (string.IsNullOrWhiteSpace(profileDir) || !Directory.Exists(profileDir))
            return false;
        try
        {
            return File.Exists(Path.Combine(profileDir, SessionMarkerFileName))
                || File.Exists(Path.Combine(profileDir, "Default", "Preferences"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>严格校验并规范化本地浏览器可执行文件路径（仅放行本地磁盘绝对 .exe，拒绝 UNC/网络盘/相对路径/控制字符/非 .exe）。</summary>
    public static bool TryNormalizeLocalExecutablePath(string? rawPath, out string normalizedPath)
    {
        normalizedPath = "";
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Any(char.IsControl)) return false;
        var raw = rawPath.Trim().Trim('"');
        if (raw.Length < 3) return false;
        if (raw.IndexOfAny(new[] { '*', '?', '<', '>', '|', '"' }) >= 0)
            return false;

        var slashNorm = raw.Replace('/', '\\');
        if (slashNorm.StartsWith("\\\\", StringComparison.Ordinal))
            return false;
        if (!Path.IsPathFullyQualified(slashNorm) || !IsDriveLetterAbsolutePath(slashNorm))
            return false;
        if (slashNorm.IndexOf(':', 2) >= 0)
            return false;
        if (!slashNorm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        string full;
        try
        {
            full = Path.GetFullPath(slashNorm);
        }
        catch
        {
            return false;
        }
        if (!IsDriveLetterAbsolutePath(full)) return false;

        try
        {
            var rootLetter = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(rootLetter) && new DriveInfo(rootLetter).DriveType == DriveType.Network)
                return false;
        }
        catch
        {
            return false;
        }

        if (!File.Exists(full)) return false;

        var (resolvedReal, _, _) = LocalFilesPolicy.ResolveRealFinalPathFailClosed(full);
        if (string.IsNullOrWhiteSpace(resolvedReal)
            || !IsDriveLetterAbsolutePath(resolvedReal)
            || !resolvedReal.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        normalizedPath = resolvedReal;
        return true;
    }

    /// <summary>从 Windows 注册表 shell\open\command 字符串中提取可执行文件路径（兼容带引号/不带引号/带参数/路径含空格）。</summary>
    public static string? TryExtractExecutableFromShellCommand(string? rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand)) return null;
        var s = rawCommand.Trim();
        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            if (end > 1)
            {
                var quoted = s[1..end].Trim();
                return quoted.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? quoted : null;
            }
            return null;
        }

        // 不带引号但可能带参数（如 C:\Users\x\AppData\Local\Programs\Quark\quark.exe --brand-clouddrive）
        var searchStart = 0;
        while (searchStart < s.Length)
        {
            var idx = s.IndexOf(".exe", searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;
            var endIdx = idx + 4;
            if (endIdx == s.Length || char.IsWhiteSpace(s[endIdx]))
            {
                var candidate = s[..endIdx].Trim();
                if (candidate.Length >= 5)
                    return candidate;
            }
            searchStart = endIdx;
        }
        return null;
    }

    public static bool IsUnsupportedNonChromiumExecutable(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return true;
        var file = Path.GetFileName(exePath.Trim());
        if (string.IsNullOrWhiteSpace(file) || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return true;
        if (UnsupportedBrowserExes.Contains(file)) return true;
        if (file.EndsWith("_proxy.exe", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool HasChromiumRuntimeMarkers(string exePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;

            // 显式排除 Electron 桌面应用（含 resources\app.asar / electron.asar），防止误识为浏览器
            if (File.Exists(Path.Combine(dir, "resources", "app.asar"))
                || File.Exists(Path.Combine(dir, "resources", "electron.asar")))
                return false;

            var stem = (Path.GetFileNameWithoutExtension(exePath) ?? "").ToLowerInvariant();
            if (FolderHasStrongChromiumMarkers(dir, stem))
                return true;

            // 兼容 Chrome/Edge/Supermium/Quark 等在版本号子目录（如 138.0.7204.300\）存放核心 DLL 的布局
            var checkedSubDirs = 0;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || !char.IsAsciiDigit(name[0]) || !name.Contains('.'))
                    continue;
                checkedSubDirs++;
                if (FolderHasStrongChromiumMarkers(sub, stem))
                    return true;
                if (checkedSubDirs >= 8) break;
            }
        }
        catch { }
        return false;
    }

    private static bool FolderHasStrongChromiumMarkers(string folder, string exeStemLower)
    {
        // 强标记 1：核心 Chromium 浏览器主 DLL
        if (File.Exists(Path.Combine(folder, "chrome.dll"))
            || File.Exists(Path.Combine(folder, "msedge.dll")))
            return true;

        var hasPakOrSnap = File.Exists(Path.Combine(folder, "resources.pak"))
            || File.Exists(Path.Combine(folder, "chrome_100_percent.pak"))
            || File.Exists(Path.Combine(folder, "v8_context_snapshot.bin"))
            || (!string.IsNullOrEmpty(exeStemLower) && File.Exists(Path.Combine(folder, exeStemLower + "_100_percent.pak")));

        // 强标记 2：浏览器 ELF 启动桩 + Chromium 资源包（排除单文件 icudtl.dat / CEF 误报）
        var hasElf = File.Exists(Path.Combine(folder, "chrome_elf.dll"))
            || File.Exists(Path.Combine(folder, "msedge_elf.dll"))
            || (!string.IsNullOrEmpty(exeStemLower) && File.Exists(Path.Combine(folder, exeStemLower + "_elf.dll")));
        if (hasElf && hasPakOrSnap)
            return true;

        // 强标记 3：同名的浏览器主 DLL + 资源包（如 Quark: quark.dll + resources.pak）
        if (!string.IsNullOrEmpty(exeStemLower)
            && File.Exists(Path.Combine(folder, exeStemLower + ".dll"))
            && hasPakOrSnap)
            return true;

        return false;
    }

    internal static (string Kind, string BaseLabel, int Priority)? ClassifyBrowserExecutable(
        string exePath,
        string? hintDisplayName = null,
        bool allowUnknownIfChromiumMarkersPresent = true)
    {
        if (IsUnsupportedNonChromiumExecutable(exePath)) return null;
        var file = Path.GetFileName(exePath).ToLowerInvariant();
        var fullLower = exePath.Replace('/', '\\').ToLowerInvariant();

        switch (file)
        {
            case "chrome.exe":
                if (fullLower.Contains("\\supermium\\")) return ("supermium", "Supermium", 55);
                if (fullLower.Contains("\\centbrowser\\")) return ("cent", "Cent Browser", 60);
                if (fullLower.Contains("\\chrome sxs\\")) return ("chrome_canary", "Google Chrome Canary", 13);
                if (fullLower.Contains("\\chrome beta\\")) return ("chrome_beta", "Google Chrome Beta", 11);
                if (fullLower.Contains("\\chrome dev\\")) return ("chrome_dev", "Google Chrome Dev", 12);
                if (fullLower.Contains("\\ungoogled")) return ("ungoogled_chromium", "Ungoogled Chromium", 52);
                if (fullLower.Contains("\\chromium\\")) return ("chromium", "Chromium", 50);
                return ("chrome", "Google Chrome", 10);

            case "msedge.exe":
                if (fullLower.Contains("\\edge beta\\")) return ("edge_beta", "Microsoft Edge Beta", 21);
                if (fullLower.Contains("\\edge dev\\")) return ("edge_dev", "Microsoft Edge Dev", 22);
                if (fullLower.Contains("\\edge sxs\\")) return ("edge_canary", "Microsoft Edge Canary", 23);
                return ("edge", "Microsoft Edge", 20);

            case "brave.exe":
                if (fullLower.Contains("nightly")) return ("brave_nightly", "Brave Nightly", 32);
                if (fullLower.Contains("beta")) return ("brave_beta", "Brave Beta", 31);
                return ("brave", "Brave Browser", 30);

            case "vivaldi.exe":
                return ("vivaldi", "Vivaldi", 40);

            case "opera.exe":
            case "launcher.exe" when fullLower.Contains("\\opera"):
                return fullLower.Contains("opera gx")
                    ? ("opera_gx", "Opera GX", 46)
                    : ("opera", "Opera", 45);

            case "chromium.exe":
                return ("chromium", "Chromium", 50);

            case "thorium.exe":
                return ("thorium", "Thorium", 54);

            case "arc.exe":
                return ("arc", "Arc Browser", 58);

            case "360chromex.exe":
                return ("360chromex", "360 极速浏览器 X", 64);

            case "360chrome.exe":
                return ("360chrome", "360 极速浏览器", 65);

            case "qqbrowser.exe":
                return ("qqbrowser", "QQ 浏览器", 66);

            case "browser.exe" when fullLower.Contains("\\yandex"):
                return ("yandex", "Yandex Browser", 67);

            case "comet.exe":
                return ("comet", "Comet", 68);

            case "quark.exe":
                return ("quark", "夸克浏览器 (Quark)", 72);
        }

        if (allowUnknownIfChromiumMarkersPresent && HasChromiumRuntimeMarkers(exePath))
        {
            var stem = Path.GetFileNameWithoutExtension(exePath);
            var safeKind = new string(stem.Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray()).ToLowerInvariant();
            if (string.IsNullOrEmpty(safeKind)) safeKind = "chromium_other";
            var label = !string.IsNullOrWhiteSpace(hintDisplayName)
                ? hintDisplayName.Trim()
                : stem;
            return (safeKind, label, 80);
        }

        return null;
    }

    public static IReadOnlyList<LocalBrowserInfo> DetectInstalledBrowsers(
        string? customExePath = null,
        IEnumerable<DiscoveredBrowserCandidate>? extraCandidates = null)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(int Priority, LocalBrowserInfo Info)>();

        void TryAddCandidate(string path, string? hintLabel, string source, bool isExplicitCustom = false, bool requireMarkersAlways = false)
        {
            if (!TryNormalizeLocalExecutablePath(path, out var full)) return;
            if (IsUnsupportedNonChromiumExecutable(full)) return;

            // Opera 同目录同时存在 opera.exe 与 launcher.exe 时自动替换为 opera.exe（既去重又避免仅注册 launcher.exe 时被丢弃）
            if (string.Equals(Path.GetFileName(full), "launcher.exe", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(full);
                var siblingOpera = !string.IsNullOrEmpty(dir) ? Path.Combine(dir, "opera.exe") : "";
                if (!string.IsNullOrEmpty(siblingOpera) && TryNormalizeLocalExecutablePath(siblingOpera, out var normOpera))
                    full = normOpera;
            }

            if (!seenPaths.Add(full)) return;

            var ver = ReadShortProductVersion(full);
            if (isExplicitCustom)
            {
                var classified = ClassifyBrowserExecutable(full, hintLabel, allowUnknownIfChromiumMarkersPresent: false);
                var kind = classified?.Kind ?? "custom";
                var baseName = classified?.BaseLabel ?? Path.GetFileName(full);
                var verSuffix = string.IsNullOrEmpty(ver) ? "" : $" · v{ver}";
                entries.Add((0, new LocalBrowserInfo(kind, $"[自定义] {baseName}{verSuffix}", full, "custom", ver)));
                return;
            }

            // 来自注册表或外部候选项必须强制通过 Chromium 运行时标记校验，防止 HKCU 伪造 chrome.exe 劫持
            if (requireMarkersAlways && !HasChromiumRuntimeMarkers(full))
                return;

            var match = ClassifyBrowserExecutable(full, hintLabel, allowUnknownIfChromiumMarkersPresent: true);
            if (match == null) return;
            var (matchedKind, baseLabel, prio) = match.Value;
            var labelWithVer = string.IsNullOrEmpty(ver) ? baseLabel : $"{baseLabel} (v{ver})";
            entries.Add((prio, new LocalBrowserInfo(matchedKind, labelWithVer, full, source, ver)));
        }

        if (!string.IsNullOrWhiteSpace(customExePath))
            TryAddCandidate(customExePath, null, "custom", isExplicitCustom: true);

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var knownPaths = new List<string>(48);
        void AddKnown(string baseDir, params string[] rel)
        {
            if (string.IsNullOrWhiteSpace(baseDir)) return;
            var parts = new string[rel.Length + 1];
            parts[0] = baseDir;
            Array.Copy(rel, 0, parts, 1, rel.Length);
            knownPaths.Add(Path.Combine(parts));
        }

        // Google Chrome (Stable / Beta / Dev / Canary)
        AddKnown(pf, "Google", "Chrome", "Application", "chrome.exe");
        AddKnown(pf86, "Google", "Chrome", "Application", "chrome.exe");
        AddKnown(local, "Google", "Chrome", "Application", "chrome.exe");
        AddKnown(pf, "Google", "Chrome Beta", "Application", "chrome.exe");
        AddKnown(local, "Google", "Chrome Beta", "Application", "chrome.exe");
        AddKnown(pf, "Google", "Chrome Dev", "Application", "chrome.exe");
        AddKnown(local, "Google", "Chrome SxS", "Application", "chrome.exe");

        // Microsoft Edge (Stable / Beta / Dev / Canary)
        AddKnown(pf86, "Microsoft", "Edge", "Application", "msedge.exe");
        AddKnown(pf, "Microsoft", "Edge", "Application", "msedge.exe");
        AddKnown(local, "Microsoft", "Edge", "Application", "msedge.exe");
        AddKnown(pf86, "Microsoft", "Edge Beta", "Application", "msedge.exe");
        AddKnown(pf, "Microsoft", "Edge Beta", "Application", "msedge.exe");
        AddKnown(pf86, "Microsoft", "Edge Dev", "Application", "msedge.exe");
        AddKnown(local, "Microsoft", "Edge SxS", "Application", "msedge.exe");

        // Brave
        AddKnown(pf, "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
        AddKnown(pf86, "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
        AddKnown(local, "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
        AddKnown(pf, "BraveSoftware", "Brave-Browser-Beta", "Application", "brave.exe");
        AddKnown(pf, "BraveSoftware", "Brave-Browser-Nightly", "Application", "brave.exe");

        // Vivaldi & Opera（优先 opera.exe）
        AddKnown(local, "Vivaldi", "Application", "vivaldi.exe");
        AddKnown(pf, "Vivaldi", "Application", "vivaldi.exe");
        AddKnown(local, "Programs", "Opera", "opera.exe");
        AddKnown(local, "Programs", "Opera", "launcher.exe");
        AddKnown(pf, "Opera", "opera.exe");
        AddKnown(local, "Programs", "Opera GX", "opera.exe");
        AddKnown(local, "Programs", "Opera GX", "launcher.exe");

        // Chromium / Supermium / Thorium / Cent / Arc / 360 / Yandex
        AddKnown(local, "Chromium", "Application", "chrome.exe");
        AddKnown(pf, "Chromium", "Application", "chrome.exe");
        AddKnown(pf, "Supermium", "chrome.exe");
        AddKnown(local, "Supermium", "Application", "chrome.exe");
        AddKnown(local, "Thorium", "Application", "thorium.exe");
        AddKnown(pf, "Thorium", "Application", "thorium.exe");
        AddKnown(local, "CentBrowser", "Application", "chrome.exe");
        AddKnown(pf, "CentBrowser", "Application", "chrome.exe");
        AddKnown(local, "Arc", "Application", "Arc.exe");
        AddKnown(local, "360ChromeX", "Chrome", "Application", "360chromex.exe");
        AddKnown(local, "360Chrome", "Chrome", "Application", "360chrome.exe");
        AddKnown(local, "Yandex", "YandexBrowser", "Application", "browser.exe");

        // Scoop 常见路径
        AddKnown(userProfile, "scoop", "apps", "googlechrome", "current", "chrome.exe");
        AddKnown(userProfile, "scoop", "apps", "chromium", "current", "chrome.exe");
        AddKnown(userProfile, "scoop", "apps", "ungoogled-chromium", "current", "chrome.exe");
        AddKnown(userProfile, "scoop", "apps", "brave", "current", "brave.exe");
        AddKnown(userProfile, "scoop", "apps", "vivaldi", "current", "vivaldi.exe");

        foreach (var path in knownPaths)
            TryAddCandidate(path, null, "path", requireMarkersAlways: false);

        if (extraCandidates != null)
        {
            foreach (var cand in extraCandidates)
            {
                if (cand == null || string.IsNullOrWhiteSpace(cand.ExecutablePath)) continue;
                TryAddCandidate(cand.ExecutablePath, cand.DisplayName, cand.Source, requireMarkersAlways: true);
            }
        }

        return entries
            .OrderBy(e => e.Priority)
            .ThenBy(e => e.Info.Label, StringComparer.OrdinalIgnoreCase)
            .Select(e => e.Info)
            .ToList();
    }

    private static string ReadShortProductVersion(string exePath)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(exePath);
            var raw = !string.IsNullOrWhiteSpace(fvi.ProductVersion) ? fvi.ProductVersion : fvi.FileVersion;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                var parts = raw.Trim().Split(new[] { '.', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2
                    && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) && major > 0
                    && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
                    return $"{major}.{minor}";
                if (parts.Length >= 1
                    && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var mOnly) && mOnly > 0)
                    return mOnly.ToString(CultureInfo.InvariantCulture);
            }
            if (fvi.ProductMajorPart > 0)
                return $"{fvi.ProductMajorPart}.{Math.Max(0, fvi.ProductMinorPart)}";
        }
        catch { }
        return "";
    }

    /// <summary>构造外部浏览器启动参数列表（统一用于进程启动、快捷方式创建与命令行预览）。</summary>
    public static IReadOnlyList<string> BuildLaunchArguments(
        int port,
        string profileDir,
        bool restoreLastSession,
        bool hasSavedSession,
        string? startUrl = null,
        string? proxyServerArg = null,
        bool forceProxy = false,
        bool blockWebRtc = false)
    {
        var args = new List<string>
        {
            $"--remote-debugging-port={port}",
            "--remote-debugging-address=127.0.0.1",
            $"--user-data-dir={profileDir}",
            "--no-first-run",
            "--no-default-browser-check",
        };
        if (restoreLastSession && hasSavedSession)
            args.Add("--restore-last-session");
        else
            args.Add("--new-window");

        if (!string.IsNullOrWhiteSpace(proxyServerArg))
            args.Add($"--proxy-server={proxyServerArg}");
        if (forceProxy)
            args.Add("--proxy-bypass-list=<-loopback>");
        if (!string.IsNullOrWhiteSpace(proxyServerArg) || blockWebRtc)
            args.Add("--force-webrtc-ip-handling-policy=disable_non_proxied_udp");

        var validUrl = LocalBrowserAgentProtocol.ValidateNavigationUrl(startUrl);
        if (!string.IsNullOrWhiteSpace(validUrl) && !(restoreLastSession && hasSavedSession))
            args.Add(validUrl);
        return args;
    }

    /// <summary>按 Win32 CommandLineToArgvW 与 cmd/PowerShell 规则安全转义参数，防止 &lt;-loopback&gt; 被解析为重定向或尾部反斜杠逃逸引号。</summary>
    public static string QuoteWindowsArgument(string token, bool quoteShellMetachars = true)
    {
        if (string.IsNullOrEmpty(token)) return "\"\"";
        var needsQuote = false;
        foreach (var ch in token)
        {
            if (char.IsWhiteSpace(ch) || ch == '"')
            {
                needsQuote = true;
                break;
            }
            if (quoteShellMetachars && ch is '<' or '>' or '&' or '|' or '^' or '%' or ';' or '(' or ')' or '!' or '\'' or '`' or '$')
            {
                needsQuote = true;
                break;
            }
        }
        if (!needsQuote) return token;

        var sb = new StringBuilder(token.Length + 8);
        sb.Append('"');
        var pendingBackslashes = 0;
        foreach (var ch in token)
        {
            if (ch == '\\')
            {
                pendingBackslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', pendingBackslashes * 2 + 1);
                sb.Append('"');
                pendingBackslashes = 0;
            }
            else
            {
                if (pendingBackslashes > 0)
                {
                    sb.Append('\\', pendingBackslashes);
                    pendingBackslashes = 0;
                }
                sb.Append(ch);
            }
        }
        if (pendingBackslashes > 0)
            sb.Append('\\', pendingBackslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>生成可直接粘贴到 cmd/PowerShell 或快捷方式目标的完整启动命令字符串。</summary>
    public static string FormatCommandLine(string executablePath, IEnumerable<string> arguments)
    {
        var parts = new List<string> { QuoteWindowsArgument(executablePath, quoteShellMetachars: true) };
        parts.AddRange(arguments.Select(a => QuoteWindowsArgument(a, quoteShellMetachars: true)));
        return string.Join(' ', parts);
    }

    private static string NormalizeDirPath(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        return full.Length > 3
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    private static bool IsSameOrChildPath(string candidate, string parent)
    {
        if (string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = parent.EndsWith('\\') ? parent : parent + "\\";
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static HttpClient CreateLoopbackHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            Proxy = null,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        return new HttpClient(handler) { Timeout = timeout };
    }

    /// <summary>探测本机指定端口是否运行着支持 CDP 的 Chromium 浏览器。</summary>
    public static async Task<CdpBrowserEndpoint?> ProbeEndpointAsync(int port, CancellationToken ct = default)
    {
        if (port is <= 0 or > 65535) return null;
        try
        {
            using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(2));
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/version", ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var browser = root.TryGetProperty("Browser", out var bEl) && bEl.ValueKind == JsonValueKind.String ? (bEl.GetString() ?? "") : "";
            var ua = root.TryGetProperty("User-Agent", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : "";
            var ws = root.TryGetProperty("webSocketDebuggerUrl", out var wEl) && wEl.ValueKind == JsonValueKind.String ? (wEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(ws)) return null;
            return new CdpBrowserEndpoint(port, browser, ua, ws);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>扫描常用本地 CDP 端口，跳过被 portFilter 排除的他号/不合规端口，返回首个允许连接的在线浏览器端点。</summary>
    public static async Task<CdpBrowserEndpoint?> AutoDiscoverEndpointAsync(
        int preferredPort = DefaultDebugPort,
        CancellationToken ct = default,
        Func<int, bool>? portFilter = null)
    {
        var ports = new List<int> { preferredPort };
        foreach (var p in CommonDebugPorts)
            if (!ports.Contains(p)) ports.Add(p);

        foreach (var p in ports)
        {
            ct.ThrowIfCancellationRequested();
            if (portFilter != null && !portFilter(p)) continue;
            var ep = await ProbeEndpointAsync(p, ct).ConfigureAwait(false);
            if (ep != null) return ep;
        }
        return null;
    }

    /// <summary>枚举已连接本地浏览器中的所有 page 标签页。</summary>
    public static async Task<IReadOnlyList<CdpTabTarget>> ListPageTabsAsync(int port, CancellationToken ct = default)
    {
        if (port is <= 0 or > 65535) return Array.Empty<CdpTabTarget>();
        using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(3));
        using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/list", ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<CdpTabTarget>();

        var tabs = new List<CdpTabTarget>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var type = item.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "") : "";
            if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase)) continue;
            var id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "";
            var title = item.TryGetProperty("title", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? (tiEl.GetString() ?? "") : "";
            var url = item.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : "";
            var ws = item.TryGetProperty("webSocketDebuggerUrl", out var wEl) && wEl.ValueKind == JsonValueKind.String ? (wEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(ws)) continue;
            tabs.Add(new CdpTabTarget(id, type, title, url, ws));
        }
        return tabs;
    }

    public static async Task<CdpTabTarget?> CreateTabAsync(int port, string? initialUrl = null, CancellationToken ct = default)
    {
        var raw = (initialUrl ?? "").Trim();
        string safeUrl;
        if (string.IsNullOrEmpty(raw) || string.Equals(raw, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            safeUrl = "about:blank";
        }
        else
        {
            safeUrl = LocalBrowserAgentProtocol.ValidateNavigationUrl(raw)
                ?? throw new ArgumentException("仅允许打开 http://、https:// 或 about:blank 网址", nameof(initialUrl));
        }
        if (safeUrl.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
            throw new ArgumentException("网址包含非法控制或空白字符", nameof(initialUrl));

        // Chromium DevTools /json/new?<url> 直接将查询串原样传入 GURL（不解码 %3A/%2F），必须传未转义 URL
        var endpoint = $"http://127.0.0.1:{port}/json/new?{safeUrl}";
        using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(5));
        HttpResponseMessage resp;
        try
        {
            using var putReq = new HttpRequestMessage(HttpMethod.Put, endpoint);
            resp = await http.SendAsync(putReq, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                resp = await http.GetAsync(endpoint, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            resp = await http.GetAsync(endpoint, ct).ConfigureAwait(false);
        }

        using (resp)
        {
            resp.EnsureSuccessStatusCode();
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? "") : "";
            var title = root.TryGetProperty("title", out var tiEl) && tiEl.ValueKind == JsonValueKind.String ? (tiEl.GetString() ?? "") : "";
            var url = root.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? (uEl.GetString() ?? "") : safeUrl;
            var ws = root.TryGetProperty("webSocketDebuggerUrl", out var wEl) && wEl.ValueKind == JsonValueKind.String ? (wEl.GetString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(ws)) return null;
            return new CdpTabTarget(id, "page", title, url, ws);
        }
    }

    public static async Task<bool> ActivateTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return false;
        try
        {
            using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(3));
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/activate/{Uri.EscapeDataString(tabId)}", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public static async Task<bool> CloseTabAsync(int port, string tabId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return false;
        try
        {
            using var http = CreateLoopbackHttpClient(TimeSpan.FromSeconds(3));
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/json/close/{Uri.EscapeDataString(tabId)}", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>校验当前账号是否允许生成脱离 MuseLauncher 的独立启动命令/桌面快捷方式（永不抛异常，严防泄露账密或绕过 ForceProxy/代理桥）。</summary>
    public static bool CanCreateStandaloneShortcut(
        string? accountProxy,
        bool forceProxy,
        out string? directProxyArg,
        out string? blockReason)
    {
        directProxyArg = null;
        blockReason = null;
        var rawProxy = (accountProxy ?? "").Trim();
        if (forceProxy && string.IsNullOrWhiteSpace(rawProxy))
        {
            blockReason = "当前账号已开启「强制代理」但未配置代理，禁止生成直连快捷方式。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(rawProxy))
            return true;

        if (ProxyUriParser.IsBridgeProtocol(rawProxy))
        {
            blockReason = "当前账号使用 sing-box 桥接代理（vless/vmess/trojan/ss/hy2），需在 MuseLauncher 内点「启动」托管代理桥，不能生成独立直连快捷方式。";
            return false;
        }
        if (!ProxyConfiguration.TryParse(rawProxy, out var parsed, out _) || parsed == null)
        {
            blockReason = "当前账号代理地址格式无效，禁止生成独立快捷方式。";
            return false;
        }
        if (parsed.HasCredentials || parsed.Protocol is ProxyProtocol.Https or ProxyProtocol.Socks5)
        {
            blockReason = "当前账号代理需要内置回环桥认证/转发（带账密或 SOCKS5/HTTPS），请直接点「启动」由启动器托管代理。";
            return false;
        }
        var hostPart = parsed.Host.Contains(':') && !parsed.Host.StartsWith('[')
            ? $"[{parsed.Host}]"
            : parsed.Host;
        directProxyArg = $"http://{hostPart}:{parsed.Port}";
        return true;
    }

    /// <summary>
    /// 严格校验当前账号是否允许附着指定调试端口：
    /// 1) 结合内存托管表与持久化端口租约阻断跨账号 CDP 劫持（覆盖退出保活与桌面快捷方式）；
    /// 2) 开启「强制代理」或配置了代理的账号严格 Fail-Closed：仅允许连接由本进程拉起的同账号同代理受控实例。
    /// </summary>
    public static bool CanAttachAccountToPort(
        int port,
        long accountId,
        string? accountProxy,
        bool forceProxy,
        out string? blockReason,
        string? leaseConfigPath = null)
    {
        blockReason = null;
        if (port is <= 0 or > 65535)
        {
            blockReason = "调试端口号无效。";
            return false;
        }
        if (accountId <= 0)
        {
            blockReason = "请先在主窗口选择一个账号。";
            return false;
        }

        var rawProxy = (accountProxy ?? "").Trim();
        if (TryGetPortOwnerAccountId(port, out var ownerId, out var isLiveManaged, leaseConfigPath)
            && ownerId > 0
            && ownerId != accountId)
        {
            blockReason = $"端口 {port} 归属其他账号的外部浏览器会话，为防跨号串用已拒绝连接。请更换端口后为当前账号独立启动。";
            return false;
        }

        if (forceProxy || !string.IsNullOrWhiteSpace(rawProxy))
        {
            if (isLiveManaged
                && LaunchedBrowsers.TryGetValue(port, out var managed)
                && !SafeHasExited(managed.Process)
                && managed.AccountId == accountId
                && string.Equals(managed.RawProxy, rawProxy, StringComparison.Ordinal)
                && managed.ForceProxy == forceProxy)
            {
                return true;
            }
            blockReason = $"当前账号已配置代理或开启「强制代理」，为防代理绕过仅允许连接由本启动器「启动 {port}」拉起的受控浏览器实例。";
            return false;
        }

        return true;
    }

    public static bool TryGetPortOwnerAccountId(
        int port,
        out long ownerAccountId,
        out bool isLiveManaged,
        string? leaseConfigPath = null)
    {
        if (LaunchedBrowsers.TryGetValue(port, out var entry) && !SafeHasExited(entry.Process))
        {
            ownerAccountId = entry.AccountId;
            isLiveManaged = true;
            return true;
        }

        var lease = LocalBrowserConfigStore.TryGetPortLease(port, leaseConfigPath);
        if (lease != null && lease.AccountId > 0)
        {
            // 若为进程租约且原 PID 已明确退出（或缺少启动时间戳校验），自动清理过期租约
            if (!lease.IsShortcutLease && !IsProcessStillMatching(lease.ProcessId, lease.ProcessStartTimeUtcTicks))
            {
                LocalBrowserConfigStore.ClearPortLease(port, lease.AccountId, lease.LeaseToken, leaseConfigPath);
            }
            else
            {
                ownerAccountId = lease.AccountId;
                isLiveManaged = false;
                return true;
            }
        }

        ownerAccountId = 0;
        isLiveManaged = false;
        return false;
    }

    private static bool IsProcessStillMatching(int pid, long expectedStartTicks)
    {
        if (pid <= 0 || expectedStartTicks <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            var actualTicks = p.StartTime.ToUniversalTime().Ticks;
            return Math.Abs(actualTicks - expectedStartTicks) <= TimeSpan.FromSeconds(5).Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // 仅在进程明确不存在或已退出时视为释放
            return false;
        }
        catch
        {
            // Win32Exception（例如无权访问提权进程）严格 Fail-Closed，视为仍存活防止跨号接管
            return true;
        }
    }

    /// <summary>同步更新指定账号当前在跑受控浏览器的退出保活标记（仅对无代理桥且非强制代理实例生效）。</summary>
    public static void UpdateKeepAliveForAccount(long accountId, bool keepAlive)
    {
        if (accountId <= 0) return;
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            var entry = kv.Value;
            if (entry.AccountId != accountId) continue;
            entry.KeepAliveOnAppExit = keepAlive && entry.ProxyBridge == null && !entry.ForceProxy;
        }
    }

    /// <summary>同步更新全部在跑受控浏览器的退出保活标记（仅对无代理桥且非强制代理实例生效）。</summary>
    public static void UpdateKeepAliveForAll(bool keepAlive)
    {
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            var entry = kv.Value;
            entry.KeepAliveOnAppExit = keepAlive && entry.ProxyBridge == null && !entry.ForceProxy;
        }
    }

    /// <summary>
    /// 使用按账号与浏览器稳定隔离的持久化独立用户数据目录启动本地浏览器（兼容 Chrome/Edge 136+ 强制要求非默认目录），
    /// 按端口串行化防并发竞态，自动透传账号代理与 WebRTC 防泄露参数（ForceProxy 严格 Fail-Closed），支持 --restore-last-session 稳定保留会话。
    /// </summary>
    public static async Task<CdpBrowserEndpoint> LaunchDebuggableBrowserAsync(
        LocalBrowserInfo browser,
        int port = DefaultDebugPort,
        string? initialUrl = null,
        CancellationToken ct = default,
        long accountId = 0,
        string? accountProxy = null,
        bool forceProxy = false,
        bool blockWebRtc = false,
        string? customProfileRoot = null,
        bool restoreLastSession = true,
        bool keepAliveOnExit = false)
    {
        ArgumentNullException.ThrowIfNull(browser);
        if (!TryNormalizeLocalExecutablePath(browser.ExecutablePath, out var normalizedExe)
            || IsUnsupportedNonChromiumExecutable(normalizedExe))
            throw new InvalidOperationException("所选浏览器可执行文件无效或不支持 CDP 调试：" + browser.ExecutablePath);
        if (port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        var rawProxy = (accountProxy ?? "").Trim();
        if (forceProxy && string.IsNullOrWhiteSpace(rawProxy))
            throw new InvalidOperationException("当前账号已开启「强制代理」但未配置代理，已阻止启动本地浏览器直连。");

        var (rootOk, validatedRoot, rootErr) = ValidateStableProfileRoot(customProfileRoot);
        if (!rootOk)
            throw new InvalidOperationException(rootErr ?? "稳定会话目录无效");

        var profileDir = ResolveStableProfileDirectory(
            browser.Kind,
            accountId,
            validatedRoot,
            normalizedExe,
            legacyPortHint: port,
            migrateLegacyIfSafe: true);

        var portGate = PortLaunchLocks.GetOrAdd(port, _ => new SemaphoreSlim(1, 1));
        await portGate.WaitAsync(ct).ConfigureAwait(false);
        IAsyncDisposable? proxyBridge = null;
        ManagedBrowserEntry? createdEntry = null;
        var launchToken = Guid.NewGuid().ToString("N");
        var recordedLaunchLease = false;
        try
        {
            // 仅当该端口由同一账号 + 同一代理 + 同一 ForceProxy + 同一会话目录启动且仍存活时才允许复用，绝不跨号/绕过代理复用端口
            var existing = await ProbeEndpointAsync(port, ct).ConfigureAwait(false);
            if (existing != null)
            {
                if (LaunchedBrowsers.TryGetValue(port, out var managed)
                    && !SafeHasExited(managed.Process)
                    && managed.AccountId == accountId
                    && string.Equals(managed.RawProxy, rawProxy, StringComparison.Ordinal)
                    && managed.ForceProxy == forceProxy
                    && string.Equals(managed.ProfileDir, profileDir, StringComparison.OrdinalIgnoreCase))
                {
                    managed.KeepAliveOnAppExit = keepAliveOnExit && managed.ProxyBridge == null && !managed.ForceProxy;
                    return existing;
                }
                var nextPort = Math.Min(65535, port + 1);
                if (LaunchedBrowsers.TryGetValue(port, out var other) && !SafeHasExited(other.Process))
                {
                    throw new InvalidOperationException(
                        $"端口 {port} 已被其他账号/代理或另一浏览器的托管实例占用。为防止串号与代理绕过，请更换空闲调试端口（如 {nextPort}）后重试。");
                }
                if (TryGetPortOwnerAccountId(port, out var leasedOwner, out _, null) && leasedOwner > 0 && leasedOwner != accountId)
                {
                    throw new InvalidOperationException(
                        $"端口 {port} 归属其他账号已保留运行的外部浏览器，请将端口改为 {nextPort} 后为当前账号单独启动。");
                }
                if (forceProxy || !string.IsNullOrWhiteSpace(rawProxy))
                {
                    throw new InvalidOperationException(
                        $"端口 {port} 已有外部浏览器在线（{existing.BrowserVersion}）。当前账号配置了代理/强制代理，为防绕过代理已阻止复用；请更换端口（如 {nextPort}）或关闭原窗口后重试。");
                }
                throw new InvalidOperationException(
                    $"端口 {port} 已有外部浏览器在线（{existing.BrowserVersion}）。如需直接接入该会话请点「连接已开」；如需独立启动 {browser.Label}，请将端口改为 {nextPort}。");
            }

            string? proxyServerArg = null;
            if (!string.IsNullOrWhiteSpace(rawProxy))
            {
                if (ProxyUriParser.IsBridgeProtocol(rawProxy))
                {
                    var sb = await SingBoxProcessBridge.StartAsync(rawProxy, ct).ConfigureAwait(false);
                    proxyBridge = sb;
                    proxyServerArg = sb.Address.GetLeftPart(UriPartial.Authority);
                }
                else
                {
                    if (!ProxyConfiguration.TryParse(rawProxy, out var parsed, out _) || parsed == null)
                        throw new FormatException("当前账号代理地址格式无效，已阻止启动本地浏览器直连。");
                    if (parsed.HasCredentials || parsed.Protocol is ProxyProtocol.Https or ProxyProtocol.Socks5)
                    {
                        var lb = await LoopbackProxyBridge.StartAsync(
                            parsed,
                            new ProxyBridgeOptions { RequireLocalAuth = false },
                            ct).ConfigureAwait(false);
                        proxyBridge = lb;
                        proxyServerArg = lb.Address.GetLeftPart(UriPartial.Authority);
                    }
                    else
                    {
                        var hostPart = parsed.Host.Contains(':') && !parsed.Host.StartsWith('[')
                            ? $"[{parsed.Host}]"
                            : parsed.Host;
                        proxyServerArg = $"http://{hostPart}:{parsed.Port}";
                    }
                }
            }

            var hadSavedSession = HasSavedSession(profileDir);
            Directory.CreateDirectory(profileDir);

            var launchArgs = BuildLaunchArguments(
                port,
                profileDir,
                restoreLastSession,
                hadSavedSession,
                startUrl: hadSavedSession && restoreLastSession ? null : initialUrl,
                proxyServerArg: proxyServerArg,
                forceProxy: forceProxy,
                blockWebRtc: blockWebRtc);

            var psi = new ProcessStartInfo
            {
                FileName = normalizedExe,
                UseShellExecute = false,
            };
            foreach (var arg in launchArgs)
                psi.ArgumentList.Add(arg);

            var proc = Process.Start(psi)
                ?? throw new InvalidOperationException($"无法启动 {browser.Label}");
            var effectiveKeepAlive = keepAliveOnExit && proxyBridge == null && !forceProxy;

            // 先于 TrackManagedBrowser（开启 EnableRaisingEvents）提取 PID/StartTime 并写租约，避免瞬时退出后 proc 已 Dispose 或 Exited 乱序删租约
            if (accountId > 0)
            {
                int pid = 0;
                long startTicks = 0;
                try
                {
                    if (!SafeHasExited(proc))
                    {
                        pid = proc.Id;
                        startTicks = proc.StartTime.ToUniversalTime().Ticks;
                    }
                }
                catch { }
                if (pid > 0 && startTicks > 0)
                {
                    LocalBrowserConfigStore.RecordPortLease(port, new BrowserPortLease
                    {
                        AccountId = accountId,
                        LeaseToken = launchToken,
                        ProfileDir = profileDir,
                        BrowserKind = browser.Kind ?? "",
                        RawProxy = rawProxy,
                        ForceProxy = forceProxy,
                        ProcessId = pid,
                        ProcessStartTimeUtcTicks = startTicks,
                        IsShortcutLease = false,
                        UpdatedUtcTicks = DateTimeOffset.UtcNow.Ticks,
                    });
                    recordedLaunchLease = true;
                }
            }

            createdEntry = new ManagedBrowserEntry(
                port, proc, proxyBridge, accountId, rawProxy, forceProxy, profileDir, browser.Kind ?? "", launchToken, effectiveKeepAlive);
            TrackManagedBrowser(port, createdEntry);
            proxyBridge = null; // 所有权已移交托管表

            var deadline = Environment.TickCount64 + 12_000;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var ep = await ProbeEndpointAsync(port, ct).ConfigureAwait(false);
                if (ep != null)
                {
                    try { File.WriteAllText(Path.Combine(profileDir, SessionMarkerFileName), DateTimeOffset.UtcNow.ToString("O"), Encoding.UTF8); } catch { }
                    return ep;
                }
                if (SafeHasExited(proc))
                {
                    // 仅无内置代理桥时兼容 launcher 包装器转交子进程后立即退出的场景，循环探测直至剩余 deadline
                    if (string.IsNullOrWhiteSpace(rawProxy) && !forceProxy)
                    {
                        while (Environment.TickCount64 < deadline)
                        {
                            ct.ThrowIfCancellationRequested();
                            await Task.Delay(200, ct).ConfigureAwait(false);
                            var epAfterExit = await ProbeEndpointAsync(port, ct).ConfigureAwait(false);
                            if (epAfterExit != null)
                            {
                                try { File.WriteAllText(Path.Combine(profileDir, SessionMarkerFileName), DateTimeOffset.UtcNow.ToString("O"), Encoding.UTF8); } catch { }
                                // 使用全新 LeaseToken 登记子进程持久租约：即便迟到的原 Exited 回调执行 ClearPortLease(launchToken) 也绝不会误删此租约
                                if (accountId > 0)
                                {
                                    LocalBrowserConfigStore.RecordPortLease(port, new BrowserPortLease
                                    {
                                        AccountId = accountId,
                                        LeaseToken = Guid.NewGuid().ToString("N"),
                                        ProfileDir = profileDir,
                                        BrowserKind = browser.Kind ?? "",
                                        RawProxy = "",
                                        ForceProxy = false,
                                        ProcessId = 0,
                                        ProcessStartTimeUtcTicks = 0,
                                        IsShortcutLease = true,
                                        UpdatedUtcTicks = DateTimeOffset.UtcNow.Ticks,
                                    });
                                }
                                return epAfterExit;
                            }
                        }
                    }
                    throw new InvalidOperationException(
                        $"{browser.Label} 启动后立即退出：可能是该稳定会话目录（{profileDir}）已被一个未开启 {port} 端口的浏览器窗口占用，请先关闭使用该目录的窗口后重试。");
                }
                await Task.Delay(200, ct).ConfigureAwait(false);
            }

            throw new TimeoutException($"{browser.Label} 启动后未能在端口 {port} 就绪（请确认端口未被占用）");
        }
        catch
        {
            if (createdEntry != null)
            {
                if (LaunchedBrowsers.TryRemove(new KeyValuePair<int, ManagedBrowserEntry>(port, createdEntry)))
                    DisposeManagedEntry(createdEntry, forceClose: true);
            }
            if (recordedLaunchLease && accountId > 0)
            {
                try { LocalBrowserConfigStore.ClearPortLease(port, accountId, launchToken); } catch { }
            }
            if (proxyBridge != null)
            {
                try { await proxyBridge.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            throw;
        }
        finally
        {
            portGate.Release();
        }
    }

    private static void TrackManagedBrowser(int port, ManagedBrowserEntry entry)
    {
        if (LaunchedBrowsers.TryRemove(port, out var old))
            DisposeManagedEntry(old, forceClose: true);
        LaunchedBrowsers[port] = entry;
        try
        {
            // 先订阅 Exited 事件再开启 EnableRaisingEvents，杜绝进程瞬时退出导致漏回调
            entry.Process.Exited += (_, _) =>
            {
                // 原子按键值对移除，防止新启动同端口浏览器被旧进程 Exited 回调误删
                if (LaunchedBrowsers.TryRemove(new KeyValuePair<int, ManagedBrowserEntry>(port, entry)))
                    DisposeManagedEntry(entry, forceClose: true);
            };
            entry.Process.EnableRaisingEvents = true;
            if (SafeHasExited(entry.Process))
            {
                if (LaunchedBrowsers.TryRemove(new KeyValuePair<int, ManagedBrowserEntry>(port, entry)))
                    DisposeManagedEntry(entry, forceClose: true);
            }
        }
        catch { }
    }

    public static bool TryGetManagedBrowserAccountId(int port, out long ownerAccountId)
    {
        if (LaunchedBrowsers.TryGetValue(port, out var entry) && !SafeHasExited(entry.Process))
        {
            ownerAccountId = entry.AccountId;
            return true;
        }
        ownerAccountId = 0;
        return false;
    }

    public static bool TryGetManagedBrowserPid(int port, out int pid)
    {
        if (LaunchedBrowsers.TryGetValue(port, out var entry) && !SafeHasExited(entry.Process))
        {
            try
            {
                pid = entry.Process.Id;
                return pid > 0;
            }
            catch { }
        }
        try
        {
            var cfg = LocalBrowserConfigStore.Load();
            if (cfg.PortOwnerLeases.TryGetValue(port.ToString(CultureInfo.InvariantCulture), out var lease) && lease.ProcessId > 0)
            {
                using var p = Process.GetProcessById(lease.ProcessId);
                if (!SafeHasExited(p))
                {
                    if (lease.ProcessStartTimeUtcTicks <= 0 || p.StartTime.ToUniversalTime().Ticks == lease.ProcessStartTimeUtcTicks)
                    {
                        pid = p.Id;
                        return pid > 0;
                    }
                }
            }
        }
        catch { }
        pid = 0;
        return false;
    }

    /// <summary>代理订阅更新后，自动关闭代理配置已发生漂移或已删除账号对应的托管本地浏览器，返回受影响账号列表。</summary>
    public static List<long> CloseLaunchedBrowsersWithStaleProxy(Func<long, (string RawProxy, bool ForceProxy)?> accountLookup)
    {
        var affected = new List<long>();
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            var entry = kv.Value;
            if (entry.AccountId <= 0) continue;
            var latest = accountLookup(entry.AccountId);
            var stale = latest == null
                || !string.Equals(latest.Value.RawProxy, entry.RawProxy, StringComparison.Ordinal)
                || latest.Value.ForceProxy != entry.ForceProxy;
            if (stale && LaunchedBrowsers.TryRemove(kv))
            {
                DisposeManagedEntry(entry, forceClose: true);
                affected.Add(entry.AccountId);
            }
        }
        return affected;
    }

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; }
        catch { return true; }
    }

    public static void CloseLaunchedBrowser(int port)
    {
        if (LaunchedBrowsers.TryRemove(port, out var entry))
            DisposeManagedEntry(entry, forceClose: true);
    }

    /// <summary>账号修改代理或删除时，立即关闭该账号已拉起的全部本地浏览器与代理桥。</summary>
    public static void CloseLaunchedBrowsersForAccount(long accountId)
    {
        if (accountId <= 0) return;
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            if (kv.Value.AccountId != accountId) continue;
            if (LaunchedBrowsers.TryRemove(kv))
                DisposeManagedEntry(kv.Value, forceClose: true);
        }
    }

    public static void CloseAllLaunchedBrowsers(bool respectKeepAlive = true, int waitExitMs = 1500, int bridgeTimeoutMs = 1500)
    {
        var entries = new List<ManagedBrowserEntry>();
        foreach (var kv in LaunchedBrowsers.ToArray())
        {
            if (LaunchedBrowsers.TryRemove(kv))
                entries.Add(kv.Value);
        }
        if (entries.Count == 0) return;
        if (entries.Count == 1)
        {
            DisposeManagedEntry(entries[0], forceClose: !respectKeepAlive, waitExitMs, bridgeTimeoutMs);
            return;
        }
        Parallel.ForEach(entries, e => DisposeManagedEntry(e, forceClose: !respectKeepAlive, waitExitMs, bridgeTimeoutMs));
    }

    private static void DisposeManagedEntry(ManagedBrowserEntry entry, bool forceClose, int waitExitMs = 1500, int bridgeTimeoutMs = 1500)
    {
        var shouldDetach = !forceClose
            && entry.KeepAliveOnAppExit
            && entry.ProxyBridge == null
            && !entry.ForceProxy;
        if (!shouldDetach)
        {
            try
            {
                if (!SafeHasExited(entry.Process))
                {
                    // 优先发送温和关闭信号让 Chromium 正常刷盘 Cookies / Sessions，避免强杀触发“未正确关闭”与数据库损坏
                    try { entry.Process.CloseMainWindow(); } catch { }
                    if (!entry.Process.WaitForExit(waitExitMs) && !SafeHasExited(entry.Process))
                        entry.Process.Kill(entireProcessTree: true);
                }
            }
            catch { }
            if (entry.AccountId > 0)
            {
                try { LocalBrowserConfigStore.ClearPortLease(entry.Port, entry.AccountId, entry.LeaseToken); } catch { }
            }
        }
        try { entry.Process.Dispose(); } catch { }
        if (entry.ProxyBridge != null)
        {
            try
            {
                // 有界同步等待释放代理桥，避免 AppDomain.ProcessExit 时 fire-and-forget 被截断遗留孤儿进程
                var disposeTask = entry.ProxyBridge.DisposeAsync().AsTask();
                disposeTask.Wait(bridgeTimeoutMs);
            }
            catch { }
        }
    }
}
