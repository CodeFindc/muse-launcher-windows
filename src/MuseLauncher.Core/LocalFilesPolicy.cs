using System.Text;
using System.Text.Json;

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
    bool IsDestructive);

public sealed record LocalFileAuditEntry(
    DateTimeOffset TimestampUtc,
    string Command,
    string TargetPath,
    bool Ok,
    string Summary,
    long DurationMs);

public sealed class LocalFilesNodeConfig
{
    public bool AutoConnect { get; set; }
    public LocalFilesScopeMode ScopeMode { get; set; } = LocalFilesScopeMode.UserHomeWithDenylist;
    public LocalFilesApprovalMode ApprovalMode { get; set; } = LocalFilesApprovalMode.ConfirmWrites;
    public bool ConfirmPermanentDeleteEvenInAuto { get; set; } = true;
    public List<string> AllowedFolders { get; set; } = new();
    public List<string> BlockedFolders { get; set; } = new();
    public Dictionary<string, string> AccountClientIds { get; set; } = new(StringComparer.Ordinal);
}

public static class LocalFilesConfigStore
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher", "local_files_node.json");

    public static LocalFilesNodeConfig Load()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var raw = File.ReadAllText(ConfigPath, Encoding.UTF8);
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

    public static void Save(LocalFilesNodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (Gate)
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOpts), Encoding.UTF8);
            File.Move(tmp, ConfigPath, overwrite: true);
        }
    }

    public static string GetOrCreateClientId(LocalFilesNodeConfig config, long accountId)
    {
        var key = accountId.ToString();
        lock (Gate)
        {
            if (config.AccountClientIds.TryGetValue(key, out var existing) && Guid.TryParse(existing, out var g))
                return g.ToString("D");
            var created = Guid.NewGuid().ToString("D");
            config.AccountClientIds[key] = created;
            try { Save(config); } catch { }
            return created;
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
    };

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".msix", ".appx", ".bat", ".cmd", ".com", ".scr", ".pif",
        ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta",
        ".cpl", ".dll", ".sys", ".drv", ".ocx", ".lnk", ".url", ".reg", ".inf", ".jar",
        ".py", ".pyw", ".sh", ".vb", ".msc", ".chm", ".scf", ".settingcontent-ms",
    };

    public string HomeDirectory { get; }
    private readonly string windowsDir;
    private readonly string museDataDir;
    private readonly Func<LocalFilesNodeConfig> configProvider;

    public LocalFilesPolicy(
        Func<LocalFilesNodeConfig> configProvider,
        string? homeDirectory = null,
        string? museDataDirectory = null,
        string? windowsDirectory = null)
    {
        this.configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        HomeDirectory = NormalizeDir(homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        museDataDir = NormalizeDir(museDataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MuseLauncher"));
        windowsDir = NormalizeDir(windowsDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.Windows));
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
        var text = Encoding.UTF8.GetString(bytes[..len]);
        var nl = text.IndexOfAny(new[] { '\r', '\n' });
        var header = (nl >= 0 ? text[..nl] : text).Trim().ToLowerInvariant();
        if (header.Length < 10 || !header.Contains(',')) return false;
        var cols = header.Split(',').Select(c => c.Trim(' ', '"', '\'')).ToHashSet(StringComparer.Ordinal);
        var hasPwd = cols.Contains("password") || cols.Contains("login_password");
        var hasUser = cols.Contains("username") || cols.Contains("login_username") || cols.Contains("login name");
        return hasPwd && hasUser;
    }

    public (string? CanonicalPath, string? ErrorCode, string? ErrorMessage) ValidatePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return (null, "invalid_params", "path is required.");

        var p = rawPath.Trim();
        if (p.IndexOf('\0') >= 0)
            return (null, "invalid_params", "path contains invalid control characters.");

        // 拒绝网络共享、设备路径与 NTFS Alternate Data Streams
        if (p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal))
            return (null, "invalid_params", "path must be an absolute local path; network shares and device paths are refused.");

        // 展开 ~ 到 HomeDirectory
        if (p == "~")
            p = HomeDirectory;
        else if (p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith(@"~\", StringComparison.Ordinal))
            p = Path.Combine(HomeDirectory, p[2..].Replace('/', Path.DirectorySeparatorChar));

        // 校验绝对本地路径且不含 ADS（盘符后的冒号）
        if (!Path.IsPathFullyQualified(p))
            return (null, "invalid_params", $"path must be an absolute local path such as {HomeDirectory}\\Documents\\notes.txt (~ is the user's profile folder).");

        var afterDrive = p.Length >= 2 && p[1] == ':' ? p[2..] : p;
        if (afterDrive.Contains(':'))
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

        // 检查保留设备名
        foreach (var seg in SplitSegments(canonical))
        {
            var baseSeg = seg.Contains('.') ? seg[..seg.IndexOf('.')] : seg;
            if (DeviceNames.Contains(baseSeg))
                return (null, "invalid_params", "Windows device names are refused.");
        }

        // 若存在符号链接/目录联接，一并校验其真实最终目标，防止 symlink 越狱
        var finalTarget = TryResolveFinalTarget(canonical);
        var deny = CheckDenylistAndScope(canonical);
        if (deny != null) return (null, deny.Value.Code, deny.Value.Message);

        if (!string.IsNullOrEmpty(finalTarget) && !string.Equals(finalTarget, canonical, StringComparison.OrdinalIgnoreCase))
        {
            if (finalTarget.StartsWith(@"\\", StringComparison.Ordinal))
                return (null, "permission_denied", "That path leads to a network location, which the agent cannot use.");
            var targetDeny = CheckDenylistAndScope(finalTarget);
            if (targetDeny != null) return (null, targetDeny.Value.Code, targetDeny.Value.Message);
        }

        return (canonical, null, null);
    }

    public (string Code, string Message)? CheckDenylistOnly(string canonical)
    {
        if (!string.IsNullOrEmpty(windowsDir) && IsWithin(canonical, windowsDir))
            return ("permission_denied", "The Windows folder is off-limits to the agent.");

        if (!string.IsNullOrEmpty(museDataDir) && IsWithin(canonical, museDataDir))
            return ("permission_denied", "Muse's own data is off-limits to the agent.");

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

        // 用户自定义屏蔽目录
        var cfg = configProvider();
        foreach (var blk in cfg.BlockedFolders)
        {
            var normBlk = NormalizeDir(blk);
            if (!string.IsNullOrEmpty(normBlk) && (IsWithin(canonical, normBlk) || IsWithin(normBlk, canonical)))
                return ("permission_denied", "That path is in or encloses a folder the user blocked in Muse.");
        }

        return null;
    }

    private (string Code, string Message)? CheckDenylistAndScope(string canonical)
    {
        var denied = CheckDenylistOnly(canonical);
        if (denied != null) return denied;

        var cfg = configProvider();
        if (cfg.ScopeMode == LocalFilesScopeMode.AllowlistOnly)
        {
            var allowed = cfg.AllowedFolders
                .Select(NormalizeDir)
                .Where(d => !string.IsNullOrEmpty(d))
                .Any(root => IsWithin(canonical, root));
            if (!allowed)
                return ("permission_denied", "That path is outside the user's allowed folders in Muse.");
            return null;
        }

        // 默认 UserHomeWithDenylist：允许 HomeDirectory 以及用户额外授权的目录
        if (IsWithin(canonical, HomeDirectory))
            return null;
        if (cfg.AllowedFolders.Select(NormalizeDir).Where(d => !string.IsNullOrEmpty(d)).Any(root => IsWithin(canonical, root)))
            return null;

        return ("permission_denied", $"That path is outside the user profile folder ({HomeDirectory}) and allowed folders.");
    }

    /// <summary>检查目录是否包住了任何用户屏蔽目录或 Muse 自身目录，防止整目录删除/移动绕过。</summary>
    public bool EnclosesProtectedRoot(string canonicalDir)
    {
        if (!string.IsNullOrEmpty(museDataDir) && IsWithin(museDataDir, canonicalDir)) return true;
        if (!string.IsNullOrEmpty(windowsDir) && IsWithin(windowsDir, canonicalDir)) return true;
        var cfg = configProvider();
        foreach (var blk in cfg.BlockedFolders)
        {
            var nb = NormalizeDir(blk);
            if (!string.IsNullOrEmpty(nb) && IsWithin(nb, canonicalDir)) return true;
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

    private static string? TryResolveFinalTarget(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var target = File.ResolveLinkTarget(path, returnFinalTarget: true);
                if (target != null) return NormalizeDir(target.FullName);
            }
            else if (Directory.Exists(path))
            {
                var target = Directory.ResolveLinkTarget(path, returnFinalTarget: true);
                if (target != null) return NormalizeDir(target.FullName);
            }
            else
            {
                // 文件尚不存在时检查最近存在的父目录是否为符号链接
                var cur = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(cur))
                {
                    if (Directory.Exists(cur))
                    {
                        var target = Directory.ResolveLinkTarget(cur, returnFinalTarget: true);
                        if (target != null)
                        {
                            var rel = Path.GetRelativePath(cur, path);
                            return NormalizeDir(Path.Combine(target.FullName, rel));
                        }
                        break;
                    }
                    cur = Path.GetDirectoryName(cur);
                }
            }
        }
        catch { }
        return null;
    }
}
