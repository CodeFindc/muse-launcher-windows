using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace MuseLauncher.Core;

public enum LocalFilesScopeMode
{
    /// <summary>默认：开放用户目录 ~，自动套用官方黑名单拦截凭证/浏览器数据/系统目录/启动项/屏蔽目录。</summary>
    UserHomeWithDenylist = 0,
    /// <summary>严格白名单：仅允许用户明确添加的目录（依然叠加官方黑名单保护）。</summary>
    AllowlistOnly = 1,
}

public enum LocalFilesApprovalMode
{
    /// <summary>默认：读/列/搜索自动放行，写/改/移动/删除/传输弹窗确认。</summary>
    ConfirmWrites = 0,
    /// <summary>授权范围内全自动执行（永久删除 files.delete 仍确认，除非勾选连永久删除也自动）。</summary>
    AutoAll = 1,
    /// <summary>每次文件操作（含列表与读取）均弹窗人工确认。</summary>
    ConfirmAll = 2,
}

public enum LocalFileApprovalDecision
{
    AllowOnce = 0,
    AllowForTask = 1,
    Deny = 2,
}

public sealed record LocalFileApprovalRequest(
    string InvokeId,
    string Command,
    string ActionSummary,
    string Detail,
    bool IsDestructive,
    long AccountId = 0,
    string AccountName = "");

public sealed record LocalFileAuditEntry(
    DateTimeOffset TimestampUtc,
    string Command,
    string TargetPath,
    bool Ok,
    string Summary,
    long DurationMs,
    long AccountId = 0,
    string AccountName = "");

public sealed class LocalFilesNodeConfig
{
    public bool AutoConnect { get; set; }
    public LocalFilesScopeMode ScopeMode { get; set; } = LocalFilesScopeMode.UserHomeWithDenylist;
    public LocalFilesApprovalMode ApprovalMode { get; set; } = LocalFilesApprovalMode.ConfirmWrites;
    public bool ConfirmPermanentDeleteEvenInAuto { get; set; } = true;
    public List<string> AllowedFolders { get; set; } = new();
    public List<string> BlockedFolders { get; set; } = new();
    public Dictionary<string, string> AccountClientIds { get; set; } = new(StringComparer.Ordinal);

    /// <summary>生成线程安全深拷贝快照，防止 UI 线程修改目录列表时后台工作线程抛并发修改异常。</summary>
    public LocalFilesNodeConfig Clone() => new()
    {
        AutoConnect = AutoConnect,
        ScopeMode = ScopeMode,
        ApprovalMode = ApprovalMode,
        ConfirmPermanentDeleteEvenInAuto = ConfirmPermanentDeleteEvenInAuto,
        AllowedFolders = AllowedFolders != null ? new List<string>(AllowedFolders) : new List<string>(),
        BlockedFolders = BlockedFolders != null ? new List<string>(BlockedFolders) : new List<string>(),
        AccountClientIds = AccountClientIds != null
            ? new Dictionary<string, string>(AccountClientIds, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal),
    };
}

public static class LocalFilesConfigStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "local_files_node.json");

    public static LocalFilesNodeConfig Load(string? configPath = null)
    {
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        lock (Gate)
        {
            try
            {
                if (File.Exists(path))
                {
                    var raw = File.ReadAllText(path, Encoding.UTF8);
                    var cfg = JsonSerializer.Deserialize<LocalFilesNodeConfig>(raw);
                    if (cfg != null)
                    {
                        cfg.AllowedFolders ??= new();
                        cfg.BlockedFolders ??= new();
                        cfg.AccountClientIds ??= new(StringComparer.Ordinal);
                        return cfg;
                    }
                }
            }
            catch { }
            return new LocalFilesNodeConfig();
        }
    }

    public static void Save(LocalFilesNodeConfig config, string? configPath = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var path = string.IsNullOrWhiteSpace(configPath) ? ConfigPath : configPath;
        lock (Gate)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOpts), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
    }

    public static string GetOrCreateClientId(LocalFilesNodeConfig config, long accountId, string? configPath = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return GetOrCreateClientId(
            () => config,
            next => config.AccountClientIds = next.AccountClientIds,
            accountId,
            configPath);
    }

    /// <summary>
    /// 原子读改写生成/读取账号 ClientId：锁内始终基于 currentProvider() 获取最新配置再落盘，
    /// 彻底杜绝后台建连线程拿旧 config 引用写盘回滚 UI 刚收紧的白名单/屏蔽目录安全策略。
    /// </summary>
    public static string GetOrCreateClientId(
        Func<LocalFilesNodeConfig> currentProvider,
        Action<LocalFilesNodeConfig> commit,
        long accountId,
        string? configPath = null)
    {
        ArgumentNullException.ThrowIfNull(currentProvider);
        ArgumentNullException.ThrowIfNull(commit);
        var key = accountId.ToString();
        lock (Gate)
        {
            var latest = currentProvider();
            var curIds = latest.AccountClientIds;
            if (curIds != null && curIds.TryGetValue(key, out var existing) && Guid.TryParse(existing, out var g))
                return g.ToString("D");
            var created = Guid.NewGuid().ToString("D");
            var next = latest.Clone();
            next.AccountClientIds[key] = created;
            commit(next);
            try { Save(next, configPath); } catch { }
            return created;
        }
    }

    /// <summary>
    /// 原子保存策略配置：在 Gate 锁内合并当前最新的 AccountClientIds，防止 UI 保存策略冲掉后台刚生成的账号 UUID。
    /// </summary>
    public static LocalFilesNodeConfig SavePolicyPreservingClientIds(
        LocalFilesNodeConfig updated,
        Func<LocalFilesNodeConfig> currentProvider,
        Action<LocalFilesNodeConfig> commit,
        string? configPath = null)
    {
        ArgumentNullException.ThrowIfNull(updated);
        ArgumentNullException.ThrowIfNull(currentProvider);
        ArgumentNullException.ThrowIfNull(commit);
        lock (Gate)
        {
            var merged = updated.Clone();
            var latest = currentProvider();
            if (latest.AccountClientIds != null)
            {
                foreach (var kv in latest.AccountClientIds)
                {
                    if (!merged.AccountClientIds.ContainsKey(kv.Key))
                        merged.AccountClientIds[kv.Key] = kv.Value;
                }
            }
            commit(merged);
            try { Save(merged, configPath); } catch { }
            return merged;
        }
    }
}

/// <summary>
/// 复刻 Muse_6.20.0.0-Windows (Muse.Core.Files.FileDenylist / ExecutableFiles / FileLimits / WindowsPath)
/// 的路径规范化、敏感凭证/系统目录拦截与可执行文件防护引擎。
/// </summary>
public sealed class LocalFilesPolicy
{
    public const int MaxScanned = 100_000;
    public const int MaxMatches = 1_000;
    public const int ScanBudgetSeconds = 6;
    public const int ListDefault = 20;
    public const int SearchDefault = 50;
    public const int PageMax = 200;
    public const int MaxOffset = 999;
    public const int ReadDefaultLines = 2_000;
    public const int ReadMaxBytes = 131_072;
    public const int ImageMaxBytes = 3 * 1024 * 1024;
    public const long MaxFileBytes = 50L * 1024 * 1024;
    public const long WriteMaxBytes = 10L * 1024 * 1024;
    public const long CopyMaxBytes = 2L * 1024 * 1024 * 1024;
    public const int CopyMaxItems = 50_000;
    public const int PathsJsonMaxBytes = 4096;

    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        "files.list",
        "files.search",
        "files.read",
    };

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly HashSet<string> DeniedComponents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".aws", ".gnupg", ".password-store", ".ssh", "keychains", "sessionstore-backups",
        "$recycle.bin", "recycler",
    };

    private static readonly HashSet<string> DeniedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git-credentials", ".netrc", ".npmrc", ".pypirc", ".vault-token", "_netrc",
        "confcons.xml", "cookies", "cookies.sqlite", "credentials.tfrc.json", "credentials.toml",
        "extension cookies", "key3.db", "key4.db", "local state", "login data",
        "login data for account", "logins-backup.json", "logins.csv", "logins.json",
        "passwords.csv", "pgpass.conf", "rclone.conf", "sessionstore.jsonlz4",
        "signons.sqlite", "terraform.rc", "web data", "webappsstore.sqlite",
        ".yarnrc", ".yarnrc.yml", "application_default_credentials.json",
        "kubeconfig", "kubeconfig.yaml", "kubeconfig.yml",
    };

    private static readonly string[] DeniedFileSuffixes =
    {
        ".1pif", ".1pux", ".kdbx", ".keychain", ".keychain-db", ".opvault", ".ppk",
        " passwords.csv", ".kubeconfig", ".ost", ".pst",
    };

    private static readonly string[] DeniedFilePrefixes =
    {
        "1passwordexport-", "bitwarden_export_", "dashlane-export", "lastpass_export",
    };

    private static readonly string[] EnvTemplateSuffixes =
    {
        ".dist", ".example", ".sample", ".template",
    };

    private static readonly string[][] DeniedPathRuns =
    {
        new[] { ".azure" },
        new[] { ".kube" },
        new[] { ".docker", "config.json" },
        new[] { ".docker", "contexts" },
        new[] { ".docker", "machine" },
        new[] { ".cargo", "credentials" },
        new[] { ".claude", ".credentials.json" },
        new[] { ".codex", "auth.json" },
        new[] { ".gemini", "oauth_creds.json" },
        new[] { ".gemini", "mcp-oauth-tokens.json" },
        new[] { ".gemini", "mcp-oauth-tokens-v2.json" },
        new[] { ".config", "gh" },
        new[] { ".config", "git", "credentials" },
        new[] { ".config", "containers", "auth.json" },
        new[] { "PowerShell", "PSReadLine" },
        new[] { "FileZilla", "sitemanager.xml" },
        new[] { "FileZilla", "recentservers.xml" },
        new[] { "AppData", "Local", "Google", "Chrome", "User Data" },
        new[] { "AppData", "Local", "Microsoft", "Edge", "User Data" },
        new[] { "AppData", "Local", "BraveSoftware", "Brave-Browser", "User Data" },
        new[] { "AppData", "Local", "Vivaldi", "User Data" },
        new[] { "AppData", "Local", "Chromium", "User Data" },
        new[] { "AppData", "Roaming", "Mozilla", "Firefox", "Profiles" },
        new[] { "AppData", "Roaming", "Telegram Desktop", "tdata" },
        new[] { "AppData", "Local", "Microsoft", "Credentials" },
        new[] { "AppData", "Roaming", "Microsoft", "Credentials" },
        new[] { "AppData", "Roaming", "Microsoft", "Protect" },
        new[] { "AppData", "Roaming", "Microsoft", "Crypto" },
        new[] { "AppData", "Local", "Microsoft", "Vault" },
        new[] { "AppData", "Local", "Microsoft", "TokenBroker" },
        new[] { "AppData", "Local", "Microsoft", "IdentityCache" },
        new[] { "AppData", "Local", "Microsoft", "OneAuth" },
        new[] { "AppData", "Local", "1Password" },
        new[] { "AppData", "Roaming", "Bitwarden" },
        new[] { "AppData", "Roaming", "gnupg" },
        new[] { "AppData", "Roaming", "GitHub CLI" },
        new[] { "AppData", "Roaming", "gcloud" },
        new[] { "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs", "Startup" },
        new[] { "AppData", "Local", "MuseLauncher" },
        new[] { "AppData", "Roaming", "MuseLauncher" },
    };

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".msix", ".appx", ".bat", ".cmd", ".com", ".scr", ".pif",
        ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".cpl", ".dll", ".sys", ".drv", ".ocx", ".lnk", ".url", ".reg", ".inf", ".jar",
        ".py", ".pyw", ".sh", ".vb", ".msc", ".chm", ".scf", ".settingcontent-ms",
    };

    public sealed class PolicyConfigSnapshot
    {
        public LocalFilesScopeMode ScopeMode { get; }
        public string[] AllowedDirs { get; }
        public string[] DisplayAllowedDirs { get; }
        public string[] BlockedDirs { get; }
        public string[] ProtectedBrowserDirs { get; }

        public PolicyConfigSnapshot(
            LocalFilesScopeMode scopeMode,
            string[] allowedDirs,
            string[] blockedDirs,
            string[]? displayAllowedDirs = null,
            string[]? protectedBrowserDirs = null)
        {
            ScopeMode = scopeMode;
            AllowedDirs = allowedDirs;
            DisplayAllowedDirs = displayAllowedDirs ?? allowedDirs;
            BlockedDirs = blockedDirs;
            ProtectedBrowserDirs = protectedBrowserDirs ?? Array.Empty<string>();
        }
    }

    public string HomeDirectory { get; }
    private readonly string[] homeRoots;
    private readonly string[] windowsDirs;
    private readonly string[] protectedMuseDirs;
    private readonly Func<LocalFilesNodeConfig> configProvider;

    public LocalFilesPolicy(
        Func<LocalFilesNodeConfig> configProvider,
        string? homeDirectory = null,
        string? museDataDirectory = null,
        string? windowsDirectory = null,
        IEnumerable<string>? extraProtectedDirs = null)
    {
        this.configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        var rawHome = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        HomeDirectory = NormalizeRealDir(rawHome);
        var homeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNormalizedAndReal(homeSet, rawHome);
        if (!string.IsNullOrEmpty(HomeDirectory)) homeSet.Add(HomeDirectory);
        homeRoots = homeSet.ToArray();

        var winSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddNormalizedAndReal(winSet, windowsDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        windowsDirs = winSet.ToArray();

        var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(museDataDirectory))
            AddNormalizedAndReal(protectedSet, museDataDirectory);
        AddNormalizedAndReal(protectedSet, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MuseLauncher"));
        AddNormalizedAndReal(protectedSet, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MuseLauncher"));
        if (extraProtectedDirs != null)
        {
            foreach (var d in extraProtectedDirs) AddNormalizedAndReal(protectedSet, d);
        }
        protectedMuseDirs = protectedSet.ToArray();
    }

    /// <summary>
    /// 捕获当前策略配置的轻量只读快照（一次展开 AllowedFolders/BlockedFolders 的词法路径与 Win32 真实路径），
    /// 避免在 10 万级目录扫描热路径上反复 Clone 配置或解析路径。
    /// </summary>
    public PolicyConfigSnapshot CaptureSnapshot()
    {
        var cfg = configProvider();
        return new PolicyConfigSnapshot(
            cfg.ScopeMode,
            ExpandFolderList(cfg.AllowedFolders),
            ExpandFolderList(cfg.BlockedFolders),
            NormalizeDisplayFolderList(cfg.AllowedFolders),
            ExpandExtraBrowserProtectedDirs());
    }

    private static string[] ExpandExtraBrowserProtectedDirs()
    {
        var extras = LocalBrowserCatalog.GetExtraProtectedProfileRoots();
        if (extras.Length == 0) return Array.Empty<string>();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extra in extras)
        {
            if (!string.IsNullOrWhiteSpace(extra))
                AddNormalizedAndReal(set, extra);
        }
        return set.Count == 0 ? Array.Empty<string>() : set.ToArray();
    }

    private static string[] NormalizeDisplayFolderList(List<string>? folders)
    {
        if (folders == null || folders.Count == 0) return Array.Empty<string>();
        string[] raw;
        try { raw = folders.ToArray(); }
        catch { try { raw = folders.ToArray(); } catch { return Array.Empty<string>(); } }
        var list = new List<string>(raw.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
        {
            var norm = NormalizeDir(item);
            if (!string.IsNullOrEmpty(norm) && seen.Add(norm))
                list.Add(norm);
        }
        return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }

    private static string FormatFolderList(string[] dirs, int maxItems = 8)
    {
        if (dirs.Length == 0) return "";
        if (dirs.Length <= maxItems) return string.Join(", ", dirs);
        return string.Join(", ", dirs.Take(maxItems)) + $" (+{dirs.Length - maxItems} more)";
    }

    private static string[] ExpandFolderList(List<string>? folders)
    {
        if (folders == null || folders.Count == 0) return Array.Empty<string>();
        string[] raw;
        try
        {
            raw = folders.ToArray();
        }
        catch
        {
            // 极端并发下重试一次读取
            try { raw = folders.ToArray(); } catch { return Array.Empty<string>(); }
        }
        if (raw.Length == 0) return Array.Empty<string>();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw)
            AddNormalizedAndReal(set, item);
        return set.Count == 0 ? Array.Empty<string>() : set.ToArray();
    }

    private static void AddNormalizedAndReal(HashSet<string> target, string? path)
    {
        var norm = NormalizeDir(path);
        if (string.IsNullOrEmpty(norm)) return;
        target.Add(norm);
        var real = NormalizeRealDir(norm);
        if (!string.IsNullOrEmpty(real)) target.Add(real);
    }

    /// <summary>
    /// 将目录路径解析为 Win32 真实规范路径（展开 8.3 短文件名、SUBST 虚拟盘符与祖先联接）；
    /// 若目标尚不存在则展开其最近存在的祖先目录，若无法访问则回退至词法规范路径。
    /// </summary>
    public static string NormalizeRealDir(string? path)
    {
        var norm = NormalizeDir(path);
        if (string.IsNullOrEmpty(norm) || !OperatingSystem.IsWindows()) return norm;
        var existing = norm;
        var tail = new Stack<string>();
        while (!string.IsNullOrEmpty(existing))
        {
            if (TryGetFinalPathWin32(existing, out var finalExisting, out var notFound)
                && !string.IsNullOrEmpty(finalExisting)
                && !finalExisting.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var combined = finalExisting;
                while (tail.Count > 0) combined = Path.Combine(combined, tail.Pop());
                var real = NormalizeDir(combined);
                return string.IsNullOrEmpty(real) ? norm : real;
            }
            if (!notFound) return norm;
            var parent = Path.GetDirectoryName(existing);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, existing, StringComparison.OrdinalIgnoreCase))
                return norm;
            var leaf = Path.GetFileName(existing);
            if (!string.IsNullOrEmpty(leaf)) tail.Push(leaf);
            existing = parent;
        }
        return norm;
    }

    public static bool IsReadOnlyCommand(string command) => ReadOnlyCommands.Contains(command);

    public static bool RequiresApproval(string command, LocalFilesNodeConfig config, bool taskGrantActive)
    {
        if (config.ApprovalMode == LocalFilesApprovalMode.ConfirmAll)
            return !taskGrantActive || command == "files.delete";
        if (config.ApprovalMode == LocalFilesApprovalMode.AutoAll)
            return command == "files.delete" && config.ConfirmPermanentDeleteEvenInAuto;
        // ConfirmWrites (default)
        if (IsReadOnlyCommand(command)) return false;
        if (command == "files.delete") return true;
        return !taskGrantActive;
    }

    public static bool IsExecutablePath(string path)
    {
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ExecutableExtensions.Contains(ext);
    }

    public static bool IsPasswordExportCsv(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return false;
        var len = Math.Min(bytes.Length, 4096);
        var slice = bytes[..len];
        string text;
        // 识别 UTF-16 LE/BE BOM 与无 BOM UTF-16，以及 UTF-8 BOM（避免导出密码 CSV 靠编码/BOM 绕过）
        if (slice.Length >= 4 && slice[0] == 0xFF && slice[1] == 0xFE && slice[2] == 0x00 && slice[3] == 0x00)
        {
            text = Encoding.UTF32.GetString(slice[4..]);
        }
        else if (slice.Length >= 2 && slice[0] == 0xFF && slice[1] == 0xFE)
        {
            text = Encoding.Unicode.GetString(slice[2..]);
        }
        else if (slice.Length >= 2 && slice[0] == 0xFE && slice[1] == 0xFF)
        {
            text = Encoding.BigEndianUnicode.GetString(slice[2..]);
        }
        else if (slice.Length >= 3 && slice[0] == 0xEF && slice[1] == 0xBB && slice[2] == 0xBF)
        {
            text = Encoding.UTF8.GetString(slice[3..]);
        }
        else if (LooksLikeUtf16LeWithoutBom(slice))
        {
            text = Encoding.Unicode.GetString(slice);
        }
        else if (LooksLikeUtf16BeWithoutBom(slice))
        {
            text = Encoding.BigEndianUnicode.GetString(slice);
        }
        else
        {
            text = Encoding.UTF8.GetString(slice);
        }

        var nl = text.IndexOfAny(new[] { '\r', '\n' });
        var header = (nl >= 0 ? text[..nl] : text).Trim('\uFEFF', '\0', ' ', '\t').ToLowerInvariant();
        if (header.Length < 10 || !header.Contains(',')) return false;
        var cols = header.Split(',')
            .Select(c => c.Trim('\uFEFF', '\0', ' ', '\t', '"', '\''))
            .ToHashSet(StringComparer.Ordinal);
        var hasPwd = cols.Contains("password") || cols.Contains("login_password");
        var hasUser = cols.Contains("username") || cols.Contains("login_username") || cols.Contains("login name");
        return hasPwd && hasUser;
    }

    private static bool LooksLikeUtf16LeWithoutBom(ReadOnlySpan<byte> s)
    {
        if (s.Length < 12) return false;
        var sample = Math.Min(s.Length & ~1, 64);
        var oddZero = 0;
        var evenZero = 0;
        for (var i = 0; i < sample; i += 2)
        {
            if (s[i] == 0) evenZero++;
            if (s[i + 1] == 0) oddZero++;
        }
        var pairs = sample / 2;
        return oddZero >= pairs * 3 / 4 && evenZero == 0;
    }

    private static bool LooksLikeUtf16BeWithoutBom(ReadOnlySpan<byte> s)
    {
        if (s.Length < 12) return false;
        var sample = Math.Min(s.Length & ~1, 64);
        var oddZero = 0;
        var evenZero = 0;
        for (var i = 0; i < sample; i += 2)
        {
            if (s[i] == 0) evenZero++;
            if (s[i + 1] == 0) oddZero++;
        }
        var pairs = sample / 2;
        return evenZero >= pairs * 3 / 4 && oddZero == 0;
    }

    public (string? CanonicalPath, string? ErrorCode, string? ErrorMessage) ValidatePath(
        string? rawPath,
        bool rejectTopLevelReparsePoint = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return (null, "invalid_params", "path is required.");

        var trimmed = rawPath.Trim();
        foreach (var ch in trimmed)
        {
            if (ch == '\0' || ch < 0x20)
                return (null, "invalid_params", "path contains invalid control characters.");
        }

        // 先统一斜杠再拦截 UNC / 混合斜杠 / 设备路径，彻底杜绝 \/host、/\host、~/\\host 触发系统直连 SMB/WebDAV
        var p = trimmed.Replace('/', '\\');
        if (p.StartsWith(@"\\", StringComparison.Ordinal))
            return (null, "invalid_params", "path must be an absolute local path; network shares and device paths are refused.");

        // 展开 ~ 到 HomeDirectory（拒绝 ~/ 后面紧跟根路径或盘符）
        if (p == "~")
        {
            p = HomeDirectory;
        }
        else if (p.StartsWith(@"~\", StringComparison.Ordinal))
        {
            var rest = p[2..];
            if (rest.StartsWith(@"\", StringComparison.Ordinal) || Path.IsPathRooted(rest) || rest.Contains(':'))
                return (null, "invalid_params", "path after ~/ must be a safe relative local path.");
            p = Path.Combine(HomeDirectory, rest);
        }

        // 强制必须为驱动器盘符本地绝对路径（如 C:\...），禁止相对路径、盘符相对路径 C:foo、UNC 与设备路径
        if (!IsDriveLetterAbsolutePath(p))
        {
            if (configProvider().ScopeMode == LocalFilesScopeMode.AllowlistOnly)
                return (null, "invalid_params", "path must be an absolute local path inside one of the user's allowed folders.");
            return (null, "invalid_params", $"path must be an absolute local path such as {HomeDirectory}\\Documents\\notes.txt (~ is the user's profile folder).");
        }

        // 拒绝 NTFS Alternate Data Streams（盘符后的冒号）
        if (p[2..].Contains(':'))
            return (null, "invalid_params", "alternate data streams are refused.");

        string canonical;
        try
        {
            canonical = Path.GetFullPath(p);
            if (canonical.Length > 3) canonical = canonical.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return (null, "invalid_params", "path is not a valid Windows path.");
        }

        if (!IsDriveLetterAbsolutePath(canonical) || canonical.StartsWith(@"\\", StringComparison.Ordinal))
            return (null, "invalid_params", "path must resolve to a local drive path.");

        // 检查保留设备名
        if (HasReservedDeviceName(canonical))
            return (null, "invalid_params", "Windows device names are refused.");

        var snap = CaptureSnapshot();

        // 第一关（零磁盘 I/O）：先在词法路径上做黑名单与作用域校验，未通过前绝不触盘
        var deny = CheckDenylistAndScope(canonical, snap);
        if (deny != null) return (null, deny.Value.Code, deny.Value.Message);

        // 写/改/删/移/复制类操作：在解析并覆写 canonical=resolved 之前，严禁顶层路径本身为符号链接或 NTFS Junction
        // （否则 files.delete("~/LinkToDocs") 会被覆写为真实目标路径并销毁整个 ~/Documents）
        if (rejectTopLevelReparsePoint && IsLexicalReparsePoint(canonical))
            return (null, "permission_denied", "Refusing to modify, move, copy, or delete a symbolic link or junction.");

        // 第二关（Win32 真实规范路径解析，Fail-Closed）：
        // 穿透全部祖先目录 NTFS Junction / Symlink（如 ~/Local Settings、~/Application Data）与 8.3 短文件名
        var (resolved, resolveErrCode, resolveErrMsg) = ResolveRealFinalPathFailClosed(canonical);
        if (resolveErrCode != null)
            return (null, resolveErrCode, resolveErrMsg);

        if (!string.IsNullOrEmpty(resolved))
        {
            if (resolved.StartsWith(@"\\", StringComparison.Ordinal) || !IsDriveLetterAbsolutePath(resolved))
                return (null, "permission_denied", "That path leads to a network or non-local location, which the agent cannot use.");
            if (HasReservedDeviceName(resolved))
                return (null, "invalid_params", "Windows device names are refused.");
            if (!string.Equals(resolved, canonical, StringComparison.OrdinalIgnoreCase))
            {
                var targetDeny = CheckDenylistAndScope(resolved, snap);
                if (targetDeny != null) return (null, targetDeny.Value.Code, targetDeny.Value.Message);
                canonical = resolved;
            }
        }

        return (canonical, null, null);
    }

    private static bool IsLexicalReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch { return false; }
    }

    private static bool IsDriveLetterAbsolutePath(string p)
        => p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] == '\\';

    private static bool HasReservedDeviceName(string canonical)
    {
        foreach (var seg in SplitSegments(canonical))
        {
            if (seg.Length >= 2 && seg[1] == ':') continue;
            var cleaned = seg.TrimEnd(' ', '.');
            var dot = cleaned.IndexOf('.');
            var baseSeg = dot >= 0 ? cleaned[..dot] : cleaned;
            if (DeviceNames.Contains(baseSeg)) return true;
        }
        return false;
    }

    public (string Code, string Message)? CheckDenylistOnly(string canonical, PolicyConfigSnapshot? snapshot = null)
    {
        foreach (var winDir in windowsDirs)
        {
            if (IsWithin(canonical, winDir))
                return ("permission_denied", "The Windows folder is off-limits to the agent.");
        }

        foreach (var museDir in protectedMuseDirs)
        {
            if (IsWithin(canonical, museDir))
                return ("permission_denied", "Muse's own data is off-limits to the agent.");
        }

        // 同步保护用户自定义的外部浏览器稳定会话目录，防止 AI 文件工具读写外部浏览器 Cookie 与登录态
        var browserProtectedDirs = snapshot != null
            ? snapshot.ProtectedBrowserDirs
            : ExpandExtraBrowserProtectedDirs();
        foreach (var normBrowserRoot in browserProtectedDirs)
        {
            if (IsWithin(canonical, normBrowserRoot))
                return ("permission_denied", "That path holds Muse external browser session data, so it isn't available to the agent.");
        }

        var segs = SplitSegments(canonical);
        for (var i = 0; i < segs.Length; i++)
        {
            if (DeniedComponents.Contains(segs[i]))
            {
                if (segs[i].Equals("$recycle.bin", StringComparison.OrdinalIgnoreCase)
                    || segs[i].Equals("recycler", StringComparison.OrdinalIgnoreCase))
                    return ("permission_denied", "The Recycle Bin is off-limits to the agent. Use files.trash instead.");
                return ("permission_denied", "That path holds credentials, so it isn't available to the agent.");
            }
        }

        foreach (var run in DeniedPathRuns)
        {
            if (ContainsRun(segs, run))
                return ("permission_denied", "That path holds credentials, app private data, or autostart items, so it isn't available to the agent.");
        }

        if (segs.Length > 0)
        {
            var leaf = segs[^1];
            if (DeniedFileNames.Contains(leaf))
                return ("permission_denied", "That file holds credentials or browser secrets, so it isn't available to the agent.");

            foreach (var suf in DeniedFileSuffixes)
            {
                if (leaf.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                    return ("permission_denied", "That file holds credentials or private mail/keychain data, so it isn't available to the agent.");
            }
            foreach (var pre in DeniedFilePrefixes)
            {
                if (leaf.StartsWith(pre, StringComparison.OrdinalIgnoreCase))
                    return ("permission_denied", "That file appears to be a password manager export, so it isn't available to the agent.");
            }

            // 保护 .env 密钥文件（但放行 .env.example / .env.sample / .env.template / .env.dist）
            if (leaf.Equals(".env", StringComparison.OrdinalIgnoreCase)
                || (leaf.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
                    && !EnvTemplateSuffixes.Any(s => leaf.EndsWith(s, StringComparison.OrdinalIgnoreCase))))
            {
                return ("permission_denied", "That .env file may hold secrets or credentials, so it isn't available to the agent.");
            }
        }

        // 用户自定义屏蔽目录：优先复用外部传入的轻量快照，零 Clone 开销；仅拦截位于屏蔽目录内部的路径
        var blockedDirs = snapshot != null
            ? snapshot.BlockedDirs
            : ExpandFolderList(configProvider().BlockedFolders);
        foreach (var normBlk in blockedDirs)
        {
            if (IsWithin(canonical, normBlk))
                return ("permission_denied", "That path is in a folder the user blocked in Muse.");
        }

        return null;
    }

    private (string Code, string Message)? CheckDenylistAndScope(string canonical, PolicyConfigSnapshot snap)
    {
        var denied = CheckDenylistOnly(canonical, snap);
        if (denied != null) return denied;

        if (snap.ScopeMode == LocalFilesScopeMode.AllowlistOnly)
        {
            foreach (var root in snap.AllowedDirs)
            {
                if (IsWithin(canonical, root)) return null;
            }
            if (snap.DisplayAllowedDirs.Length == 0)
            {
                return ("permission_denied",
                    "No folders are currently allowed in Muse allowlist mode. Add at least one allowed folder in Muse Local Files settings.");
            }
            return ("permission_denied",
                $"That path is outside the user's allowed folders in Muse. Allowed folders: {FormatFolderList(snap.DisplayAllowedDirs)}");
        }

        // 默认 UserHomeWithDenylist：允许 HomeDirectory 以及用户额外授权的目录
        foreach (var homeRoot in homeRoots)
        {
            if (IsWithin(canonical, homeRoot)) return null;
        }
        foreach (var root in snap.AllowedDirs)
        {
            if (IsWithin(canonical, root)) return null;
        }

        var extraHint = snap.DisplayAllowedDirs.Length > 0
            ? $" Allowed folders: {FormatFolderList(snap.DisplayAllowedDirs)}"
            : "";
        return ("permission_denied", $"That path is outside the user profile folder ({HomeDirectory}) and allowed folders.{extraHint}");
    }

    /// <summary>
    /// 检查目录是否等于/包住了任何根目录、屏蔽目录、Muse 自身数据目录或敏感凭据路径前缀（如 ~/.claude、~/.codex、~/AppData/Roaming/Telegram Desktop），
    /// 防止整目录 rename 洗白凭据或整目录 trash/delete 破坏根目录与黑名单项。
    /// </summary>
    public bool EnclosesProtectedRoot(string canonicalDir, PolicyConfigSnapshot? snapshot = null)
    {
        if (string.IsNullOrWhiteSpace(canonicalDir)) return true;
        foreach (var homeRoot in homeRoots)
        {
            if (IsWithin(homeRoot, canonicalDir)) return true;
        }
        foreach (var winDir in windowsDirs)
        {
            if (IsWithin(winDir, canonicalDir)) return true;
        }
        foreach (var museDir in protectedMuseDirs)
        {
            if (IsWithin(museDir, canonicalDir)) return true;
        }

        var snap = snapshot ?? CaptureSnapshot();
        foreach (var na in snap.AllowedDirs)
        {
            if (IsWithin(na, canonicalDir)) return true;
        }
        foreach (var nb in snap.BlockedDirs)
        {
            if (IsWithin(nb, canonicalDir)) return true;
        }
        foreach (var np in snap.ProtectedBrowserDirs)
        {
            if (IsWithin(np, canonicalDir)) return true;
        }

        // 拦截对任一 DeniedPathRuns 前缀目录或 DeniedComponents 目录执行移动/重命名/删除（如 ~/.claude、~/.docker、~/AppData）
        var segs = SplitSegments(canonicalDir);
        foreach (var seg in segs)
        {
            if (DeniedComponents.Contains(seg)) return true;
        }
        foreach (var run in DeniedPathRuns)
        {
            if (EndsWithRunPrefix(segs, run)) return true;
        }

        return false;
    }

    /// <summary>
    /// 有界检查目录子树中是否存在受保护/凭据子项或符号链接/联接（防止整目录 rename/delete/trash 夹带 .env/.ssh/软链）。
    /// </summary>
    public (string Code, string Message)? CheckSubtreeSafeForMutation(string canonicalDir, int maxScanItems = CopyMaxItems)
    {
        var snap = CaptureSnapshot();
        if (EnclosesProtectedRoot(canonicalDir, snap))
            return ("permission_denied", "That folder encloses a protected, credential, root, or blocked folder.");

        try
        {
            var dirInfo = new DirectoryInfo(canonicalDir);
            if (!dirInfo.Exists) return null;
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                return ("permission_denied", "Moving or deleting symbolic links or junctions as folders is refused.");

            var queue = new Queue<(DirectoryInfo Dir, int Depth)>();
            queue.Enqueue((dirInfo, 0));
            var scanned = 0;

            while (queue.Count > 0)
            {
                var (cur, depth) = queue.Dequeue();
                if (depth > 64)
                    return ("permission_denied", "Folder nesting is too deep to verify safely.");

                IEnumerable<FileSystemInfo> items;
                try { items = cur.EnumerateFileSystemInfos(); }
                catch (UnauthorizedAccessException)
                {
                    return ("permission_denied", "Folder contains inaccessible entries and cannot be moved or deleted as a whole.");
                }

                foreach (var fsi in items)
                {
                    scanned++;
                    if (scanned > maxScanItems)
                        return ("invalid_params", $"Folder has over {maxScanItems} items and cannot be moved or deleted safely as a whole.");
                    if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0)
                        return ("permission_denied", "That folder contains a symbolic link or junction, so it cannot be moved or deleted as a whole.");

                    var full = NormalizeDir(fsi.FullName);
                    if (CheckDenylistOnly(full, snap) != null)
                        return ("permission_denied", "That folder contains protected or credential items and cannot be moved or deleted as a whole.");

                    if (fsi is DirectoryInfo subDir)
                    {
                        if (EnclosesProtectedRoot(full, snap))
                            return ("permission_denied", "That folder encloses a protected or credential folder.");
                        queue.Enqueue((subDir, depth + 1));
                    }
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return ("permission_denied", "Windows denied access while verifying folder contents.");
        }
        return null;
    }

    private static bool EndsWithRunPrefix(string[] segments, string[] run)
    {
        if (segments.Length == 0 || run.Length == 0) return false;
        var maxPrefix = Math.Min(segments.Length, run.Length);
        for (var k = 1; k <= maxPrefix; k++)
        {
            var start = segments.Length - k;
            var match = true;
            for (var j = 0; j < k; j++)
            {
                if (!string.Equals(segments[start + j], run[j], StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    public static bool IsWithin(string candidate, string root)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(root)) return false;
        var c = NormalizeDir(candidate);
        var r = NormalizeDir(root);
        if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            var full = Path.GetFullPath(path.Trim());
            return full.Length > 3 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }
        catch { return ""; }
    }

    private static string[] SplitSegments(string canonical)
        => canonical.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

    private static bool ContainsRun(string[] segments, string[] run)
    {
        if (run.Length == 0 || segments.Length < run.Length) return false;
        for (var i = 0; i <= segments.Length - run.Length; i++)
        {
            var match = true;
            for (var j = 0; j < run.Length; j++)
            {
                if (!string.Equals(segments[i + j], run[j], StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    // ------------------- Win32 真实路径解析（穿透全部祖先 Junction/Symlink 与 8.3 短文件名，Fail-Closed） ------------------- //

    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileNameNormalized = 0x0;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        [Out] char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(
        string lpszShortPath,
        [Out] char[] lpszLongPath,
        uint cchBuffer);

    /// <summary>
    /// 使用 Win32 GetFinalPathNameByHandleW 解析真实最终路径（同时展开所有祖先目录 NTFS Junction / Symlink 与 8.3 短文件名）。
    /// 当目标路径尚不存在时，定位最近存在的祖先目录并对其执行真实路径解析，再拼回剩余子路径；
    /// 若存在任一重解析点或路径无法安全解析，严格 Fail-Closed 返回 permission_denied，绝不吞异常放行。
    /// </summary>
    internal static (string? ResolvedPath, string? ErrorCode, string? ErrorMessage) ResolveRealFinalPathFailClosed(string canonical)
    {
        if (!OperatingSystem.IsWindows())
            return (canonical, null, null);

        // 先检查每一级已存在的祖先段是否存在重解析点或拒绝访问的联接
        var existing = canonical;
        var missingTailParts = new Stack<string>();
        while (!string.IsNullOrEmpty(existing))
        {
            if (TryGetFinalPathWin32(existing, out var finalExisting, out var notFound))
            {
                if (finalExisting == null)
                    return (null, "permission_denied", "Failed to resolve the real path of a link or folder.");
                if (finalExisting.StartsWith(@"\\", StringComparison.Ordinal))
                    return (null, "permission_denied", "That path leads to a network location, which the agent cannot use.");

                var combined = finalExisting;
                while (missingTailParts.Count > 0)
                    combined = Path.Combine(combined, missingTailParts.Pop());
                var norm = NormalizeDir(combined);
                if (string.IsNullOrEmpty(norm))
                    return (null, "permission_denied", "Resolved path is invalid.");
                return (norm, null, null);
            }

            if (!notFound)
            {
                // 存在但无法打开元数据句柄（例如悬挂软链、循环联接、无权解析的重解析点）→ 强制 Fail-Closed
                return (null, "permission_denied", "That path contains a link, junction, or protected folder that could not be verified safely.");
            }

            var parent = Path.GetDirectoryName(existing);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, existing, StringComparison.OrdinalIgnoreCase))
            {
                // 驱动器根目录本身不可访问或不存在
                return (canonical, null, null);
            }
            var leaf = Path.GetFileName(existing);
            if (!string.IsNullOrEmpty(leaf)) missingTailParts.Push(leaf);
            existing = parent;
        }

        return (canonical, null, null);
    }

    private static bool TryGetFinalPathWin32(string path, out string? normalizedFinal, out bool notFound)
    {
        normalizedFinal = null;
        notFound = false;

        using var handle = CreateFileW(
            path,
            dwDesiredAccess: 0, // 仅元数据访问，可在不读内容情况下解析 ~/Local Settings 等带 DENY LIST_DIRECTORY ACL 的内置联接
            dwShareMode: FileShareAll,
            lpSecurityAttributes: IntPtr.Zero,
            dwCreationDisposition: OpenExisting,
            dwFlagsAndAttributes: FileFlagBackupSemantics,
            hTemplateFile: IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorFileNotFound || err == ErrorPathNotFound)
            {
                // 检查该路径本身是不是悬挂的符号链接/联接（CreateFileW 跟随目标会报 FileNotFound，但该路径项本身存在 ReparsePoint 属性）
                try
                {
                    var attrs = File.GetAttributes(path);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        notFound = false;
                        return false;
                    }
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch
                {
                    notFound = false;
                    return false;
                }
                notFound = true;
                return false;
            }
            return false;
        }

        var buf = new char[1024];
        var len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
        if (len == 0) return false;
        if (len >= buf.Length)
        {
            buf = new char[len + 1];
            len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized);
            if (len == 0 || len >= buf.Length) return false;
        }

        var rawFinal = new string(buf, 0, (int)len);
        if (rawFinal.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            normalizedFinal = @"\\" + rawFinal[8..];
            return true;
        }
        if (rawFinal.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            rawFinal = rawFinal[4..];
        }

        // 兜底再走一次 GetLongPathNameW 确保 8.3 短文件名完全展开
        var longBuf = new char[Math.Max(1024, rawFinal.Length + 256)];
        var longLen = GetLongPathNameW(rawFinal, longBuf, (uint)longBuf.Length);
        if (longLen > 0 && longLen < longBuf.Length)
            rawFinal = new string(longBuf, 0, (int)longLen);

        normalizedFinal = NormalizeDir(rawFinal);
        return !string.IsNullOrEmpty(normalizedFinal);
    }
}
