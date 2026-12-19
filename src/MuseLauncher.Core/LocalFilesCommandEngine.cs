using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

public sealed record MuseNodeAttachment(string Name, string MimeType, byte[] Data);

public sealed record LocalFileCommandResult(
    bool Ok,
    JsonObject? Payload,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyList<MuseNodeAttachment>? Files = null,
    string Summary = "")
{
    public static LocalFileCommandResult Success(JsonObject payload, string summary = "", IReadOnlyList<MuseNodeAttachment>? files = null)
        => new(true, payload, null, null, files, summary);

    public static LocalFileCommandResult Fail(string code, string message)
        => new(false, null, code, message, null, message);
}

public interface IVmFileTransferBridge
{
    Task<(bool Ok, string? UploadedPath, long BytesWritten, string? Error)> UploadFileToVmAsync(
        string localFilePath, string originalName, CancellationToken ct);

    Task<(bool Ok, byte[]? Data, string? ErrorCode, string? ErrorMessage)> DownloadFileFromVmAsync(
        string vmPath, long maxBytes, CancellationToken ct);
}

/// <summary>
/// 100% 复刻 Muse_6.20.0.0-Windows (Muse.Core.Files) 全部 13 项本地文件操作指令：
/// files.list / files.search / files.read / files.write / files.edit / files.mkdir /
/// files.rename / files.copy / files.trash / files.delete / files.restore / files.upload / files.download。
/// </summary>
public sealed class LocalFilesCommandEngine
{
    public static readonly IReadOnlyList<string> AllCommandNames = new[]
    {
        "files.list", "files.search", "files.read",
        "files.write", "files.edit", "files.mkdir",
        "files.rename", "files.copy",
        "files.trash", "files.delete", "files.restore",
        "files.upload", "files.download",
    };

    private sealed record TrashedRecord(string OriginalPath, string TrashedPath, bool IsDirectory, DateTimeOffset TrashedAt);

    private readonly LocalFilesPolicy policy;
    private readonly string trashRoot;
    private readonly object trashGate = new();
    private readonly List<TrashedRecord> sessionTrash = new();
    private readonly SemaphoreSlim heavyOpGate = new(4, 4);

    public LocalFilesCommandEngine(LocalFilesPolicy policy, string? trashRootDir = null)
    {
        this.policy = policy ?? throw new ArgumentNullException(nameof(policy));
        trashRoot = string.IsNullOrWhiteSpace(trashRootDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MuseLauncher", "LocalFilesTrash")
            : trashRootDir;
    }

    public LocalFilesPolicy Policy => policy;

    /// <summary>
    /// 构造与 Muse_6.20.0.0-Windows 完全字节对齐的 capabilities.device_commands 注册描述
    /// （NodeArgType 整数编码：1=String, 2=Integer, 4=Boolean，timeout_ms=120000）。
    /// </summary>
    public static JsonObject BuildOfficialDeviceCommandsJson(
        string? customHomeHint = null,
        bool allowlistOnly = false,
        IReadOnlyList<string>? allowedFolders = null)
    {
        var homeHint = string.IsNullOrWhiteSpace(customHomeHint) ? @"C:\Users\name" : customHomeHint.Trim().TrimEnd('\\', '/');
        var allCleanAllowed = allowedFolders?
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => { var t = x.Trim().Replace('/', '\\'); return t.Length > 3 ? t.TrimEnd('\\') : t; })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? Array.Empty<string>();
        var shownAllowed = allCleanAllowed.Take(8).ToArray();
        var allowedListText = allCleanAllowed.Length > shownAllowed.Length
            ? string.Join(", ", shownAllowed) + $" (+{allCleanAllowed.Length - shownAllowed.Length} more)"
            : string.Join(", ", shownAllowed);
        var primaryRoot = allowlistOnly
            ? (shownAllowed.Length > 0 ? shownAllowed[0] : "<allowed-folder>")
            : homeHint;
        var primaryPrefix = primaryRoot.EndsWith('\\') ? primaryRoot : (primaryRoot + "\\");
        var scopeHint = allowlistOnly
            ? (shownAllowed.Length > 0
                ? $"Allowlist mode is active; ONLY paths inside these allowed folders are accessible: {allowedListText}. Start from {shownAllowed[0]} (do not use ~ unless it is inside an allowed folder)."
                : "Allowlist mode is active, but no allowed folders are configured yet. Ask the user to add an allowed folder in Muse Local Files settings.")
            : (shownAllowed.Length > 0
                ? $"~ is the user's profile folder ({homeHint}). Additional allowed folders: {allowedListText}."
                : "~ is the user's profile folder.");
        var cmds = new JsonObject();

        JsonObject Arg(int type, string desc) => new()
        {
            ["type"] = type,
            ["description"] = desc,
        };

        JsonObject Cmd(string desc, JsonObject req, JsonObject opt) => new()
        {
            ["description"] = desc,
            ["required"] = req,
            ["optional"] = opt,
            ["permissions"] = new JsonArray(),
            ["timeout_ms"] = 120_000,
        };

        var listExample = allowlistOnly ? primaryRoot : $"{homeHint}\\Downloads";
        cmds["files.list"] = Cmd(
            "List one folder on this PC. Accepts only path, sort, limit and offset; any other argument is rejected. For filters or recursion, call files.search instead. Defaults to size_desc and limit=20; an unknown sort falls back to size_desc. Hidden and dot-named files, credential folders, other apps' private data, the Recycle Bin, Windows, folders the user blocked and cloud-only files are left out. Returns {path, sort, offset, total_count, match_count, scanned_count, truncated, partial, partial_reason?, permission_denied?, next_offset?, entries:[{name, path, size_bytes, modified_at, created_at?, is_directory}]}; pass next_offset as offset with the same path and sort for the next page.",
            new JsonObject
            {
                ["path"] = Arg(1, $"Absolute folder path on this PC, such as {listExample}. {scopeHint} Credential folders, other apps' private data, the Recycle Bin and folders the user blocked are refused."),
            },
            new JsonObject
            {
                ["sort"] = Arg(1, "size_desc (default), size_asc, modified_desc, modified_asc, or name."),
                ["limit"] = Arg(2, "Entries to return (default 20, max 200)."),
                ["offset"] = Arg(2, "Zero-based offset, 0-999. Pass next_offset from the previous page with the same path and sort."),
            });

        cmds["files.search"] = Cmd(
            "Find or list files and folders on this PC. Omit query to match all names; use recursive=false to list one folder. Combine filters with AND. Searches names and metadata, not contents. Hidden and dot-named files, credential folders, other apps' private data, the Recycle Bin, Windows, folders the user blocked and links to other folders are skipped. Scans stop at 100000 entries or 6 seconds and keep the best 1000 matches by sort. Returns {path, query, recursive, sort, offset, next_offset?, total_count, match_count, scanned_count, truncated, partial, partial_reason?, permission_denied?, entries:[{name, path, size_bytes, modified_at, created_at?, is_directory}]}.",
            new JsonObject
            {
                ["path"] = Arg(1, $"Absolute folder on this PC, such as {primaryRoot}. {scopeHint}"),
            },
            new JsonObject
            {
                ["query"] = Arg(1, "Case-insensitive name substring, or whole-name pattern with * and ?. Omit to match every name."),
                ["recursive"] = Arg(4, "Search subfolders (default true). Set false for a folder listing."),
                ["kind"] = Arg(1, "any (default), file, or folder."),
                ["extension"] = Arg(1, "Case-insensitive file extension, such as pdf or .pdf."),
                ["min_size_bytes"] = Arg(2, "Inclusive minimum size in bytes. Folders report size 0."),
                ["max_size_bytes"] = Arg(2, "Inclusive maximum size in bytes."),
                ["modified_after"] = Arg(1, "Inclusive lower bound, ISO 8601 with time zone."),
                ["modified_before"] = Arg(1, "Inclusive upper bound, ISO 8601 with time zone."),
                ["created_after"] = Arg(1, "Inclusive lower bound, ISO 8601 with time zone."),
                ["created_before"] = Arg(1, "Inclusive upper bound, ISO 8601 with time zone."),
                ["sort"] = Arg(1, "modified_desc (default), modified_asc, created_desc, created_asc, size_desc, size_asc, name, or name_desc."),
                ["offset"] = Arg(2, "Zero-based offset, 0-999."),
                ["limit"] = Arg(2, "Entries per page (default 50, max 200)."),
            });

        cmds["files.read"] = Cmd(
            "Read UTF-8 or UTF-16 text from a file on this PC; credential files are refused. Returns {ok, path, content, start_line, line_count, total_lines, truncated, next_offset?, truncated_reason?, upload_hint?, eof, size_bytes}. PNG, JPEG, GIF and WebP images up to 3 MB come back as an attached file instead of content, with mime_type and size_bytes. Use files.upload for other binaries and files over 50 MB.",
            new JsonObject
            {
                ["path"] = Arg(1, $"Absolute file path on this PC, such as {primaryPrefix}notes.txt. {scopeHint}"),
            },
            new JsonObject
            {
                ["offset"] = Arg(2, "1-indexed line to start from (default 1; start_line is accepted too)."),
                ["limit"] = Arg(2, "Most lines to return (default 2000). The response is also size-capped."),
            });

        var writeExample = allowlistOnly ? $"{primaryPrefix}notes.txt" : $"{homeHint}\\Documents\\notes.txt";
        cmds["files.write"] = Cmd(
            "Create or overwrite a file on this PC. Pass exactly one of content (UTF-8 text, up to 10 MB) or vm_path (a file on the connected VM, copied byte for byte up to 50 MB). The parent folder must exist; use files.mkdir first. Returns {ok, path, bytes_written}, and vm_path for a file from the VM.",
            new JsonObject
            {
                ["path"] = Arg(1, $"Absolute file path to write, such as {writeExample}. {scopeHint}"),
            },
            new JsonObject
            {
                ["content"] = Arg(1, "The full new UTF-8 contents of the file. Overwrites any existing file at this path."),
                ["vm_path"] = Arg(1, "Path of a regular file on the connected VM, relative to the VM home, such as workspace/out/report.pdf."),
            });

        cmds["files.edit"] = Cmd(
            "Replace exactly one text snippet in an existing file on this PC in place. Copy old_text verbatim from files.read; zero or multiple matches are refused. Keeps encoding and line endings. Returns {ok, path, bytes_written, replacements}.",
            new JsonObject
            {
                ["path"] = Arg(1, $"Absolute path of the existing file to edit. {scopeHint}"),
                ["old_text"] = Arg(1, "The exact text to find, copied verbatim from the file. Must match exactly one place."),
                ["new_text"] = Arg(1, "The replacement text. Use an empty string to delete the matched text."),
            },
            new JsonObject());

        cmds["files.mkdir"] = Cmd(
            "Create a folder on this PC. Returns {ok, path}.",
            new JsonObject
            {
                ["path"] = Arg(1, $"Absolute folder path to create. {scopeHint}"),
            },
            new JsonObject
            {
                ["create_intermediates"] = Arg(4, "When true, also create any missing parent folders, and succeed if the folder already exists. Default false."),
            });

        cmds["files.rename"] = Cmd(
            "Move or rename a file or folder on this PC; the source disappears. The destination must not exist. Returns {ok, from_path, to_path}.",
            new JsonObject
            {
                ["from_path"] = Arg(1, $"Absolute path of the existing file or folder to move. {scopeHint}"),
                ["to_path"] = Arg(1, $"Absolute destination path. {scopeHint} Must not already exist."),
            },
            new JsonObject());

        cmds["files.copy"] = Cmd(
            "Copy a file or folder on this PC byte for byte, leaving the source unchanged. The destination must not exist. Refuses copies over 2 GiB or 50,000 items. Returns {ok, from_path, to_path}.",
            new JsonObject
            {
                ["from_path"] = Arg(1, $"Absolute path of the existing file or folder to copy. {scopeHint}"),
                ["to_path"] = Arg(1, $"Absolute destination path. {scopeHint} Must not already exist."),
            },
            new JsonObject());

        cmds["files.trash"] = Cmd(
            "Move files or folders on this PC to a recoverable trash folder. Returns {ok, permanent, requested_count, removed_count, failed_count, permission_denied_paths?, duplicates_ignored?, results:[{path, status, trashed_path?, message?}]}. files.restore puts an item back.",
            new JsonObject
            {
                ["paths_json"] = Arg(1, $"JSON array string of 1+ absolute paths to move to trash. At most 4 KiB of UTF-8 text. {scopeHint}"),
            },
            new JsonObject());

        cmds["files.delete"] = Cmd(
            "Permanently delete PC files or folders; cannot be undone. Prefer files.trash unless permanent deletion is explicitly requested. Returns {ok, permanent, requested_count, removed_count, failed_count, permission_denied_paths?, duplicates_ignored?, results:[{path, status, message?}]}.",
            new JsonObject
            {
                ["paths_json"] = Arg(1, $"JSON array string of 1+ absolute paths to permanently delete. At most 4 KiB of UTF-8 text. {scopeHint}"),
            },
            new JsonObject());

        cmds["files.restore"] = Cmd(
            "Put a file or folder that files.trash moved since Muse started back to the path it was deleted from. Refuses when something is at that path again. Returns {ok, path}.",
            new JsonObject
            {
                ["path"] = Arg(1, $"The absolute path the item was deleted from, as files.trash reported it. {scopeHint}"),
            },
            new JsonObject());

        cmds["files.upload"] = Cmd(
            "Copy a complete regular file on this PC, up to 50 MB, to the connected VM. Returns {ok, path, uploaded_path, size_bytes}; uploaded_path is a unique uploads/ path relative to the VM home.",
            new JsonObject
            {
                ["path"] = Arg(1, $"Absolute path of the file on this PC. {scopeHint}"),
            },
            new JsonObject());

        var downloadExample = allowlistOnly ? $"{primaryPrefix}report.pdf" : $"{homeHint}\\Downloads\\report.pdf";
        cmds["files.download"] = Cmd(
            "Save a file from the connected VM, up to 50 MB, to a new path on this PC. Never overwrites: the destination must not exist. Programs and scripts (.exe, .msi, .bat, .ps1, .js, etc.) are refused. Returns {ok, vm_path, path, size_bytes, quarantined}.",
            new JsonObject
            {
                ["vm_path"] = Arg(1, "The file's path on the VM, relative to the VM home, such as outputs/report.pdf."),
                ["path"] = Arg(1, $"Absolute destination path on this PC, such as {downloadExample}. {scopeHint} Must not exist."),
            },
            new JsonObject());

        return cmds;
    }

    public string DescribeAction(string command, JsonObject args)
    {
        var path = Str(args, "path");
        var from = Str(args, "from_path");
        var to = Str(args, "to_path");
        var vmPath = Str(args, "vm_path");
        return command switch
        {
            "files.list" => $"列出目录：{path}",
            "files.search" => $"搜索文件：{path}" + (string.IsNullOrEmpty(Str(args, "query")) ? "" : $"（{Str(args, "query")}）"),
            "files.read" => $"读取文件：{path}",
            "files.write" => string.IsNullOrEmpty(vmPath) ? $"写入文件：{path}" : $"从云端 VM 覆盖写入：{vmPath} → {path}",
            "files.edit" => $"局部编辑文件：{path}",
            "files.mkdir" => $"新建文件夹：{path}",
            "files.rename" => $"移动/重命名：{from} → {to}",
            "files.copy" => $"复制：{from} → {to}",
            "files.trash" => $"移至回收站：{ShortPaths(Str(args, "paths_json"))}",
            "files.delete" => $"⚠ 永久删除：{ShortPaths(Str(args, "paths_json"))}",
            "files.restore" => $"从回收站恢复：{path}",
            "files.upload" => $"上传到云端 VM：{path}",
            "files.download" => $"从云端 VM 下载：{vmPath} → {path}",
            _ => command,
        };
    }

    public async Task<LocalFileCommandResult> ExecuteAsync(
        string command,
        JsonObject args,
        IVmFileTransferBridge? vmBridge,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        try
        {
            return command switch
            {
                "files.list" => ExecuteList(args),
                "files.search" => ExecuteSearch(args, ct),
                "files.read" => ExecuteRead(args),
                "files.write" => await ExecuteWriteAsync(args, vmBridge, ct).ConfigureAwait(false),
                "files.edit" => ExecuteEdit(args),
                "files.mkdir" => ExecuteMkdir(args),
                "files.rename" => ExecuteRename(args),
                "files.copy" => ExecuteCopy(args, ct),
                "files.trash" => ExecuteTrash(args),
                "files.delete" => ExecuteDelete(args),
                "files.restore" => ExecuteRestore(args),
                "files.upload" => await ExecuteUploadAsync(args, vmBridge, ct).ConfigureAwait(false),
                "files.download" => await ExecuteDownloadAsync(args, vmBridge, ct).ConfigureAwait(false),
                _ => LocalFileCommandResult.Fail("unsupported_command", "Unsupported files command: " + command),
            };
        }
        catch (OperationCanceledException)
        {
            return LocalFileCommandResult.Fail("cancelled", "The operation was cancelled.");
        }
        catch (UnauthorizedAccessException)
        {
            return LocalFileCommandResult.Fail("permission_denied", "Windows denied access to that path.");
        }
        catch (IOException ex)
        {
            return LocalFileCommandResult.Fail("temporarily_unavailable", "I/O error: " + ex.Message);
        }
        catch (Exception ex)
        {
            return LocalFileCommandResult.Fail("internal_error", ex.Message);
        }
    }

    // ------------------- files.list & files.search ------------------- //

    private LocalFileCommandResult ExecuteList(JsonObject args)
    {
        var (dir, errCode, errMsg) = policy.ValidatePath(Str(args, "path"));
        if (dir == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (File.Exists(dir)) return LocalFileCommandResult.Fail("invalid_params", "That path is a file, not a folder. Use files.read for its contents.");
        if (!Directory.Exists(dir)) return LocalFileCommandResult.Fail("not_found", "No file or folder exists at that path.");

        var sort = Str(args, "sort");
        if (sort is not ("size_desc" or "size_asc" or "modified_desc" or "modified_asc" or "name"))
            sort = "size_desc";
        var limit = Math.Clamp(IntArg(args, "limit", LocalFilesPolicy.ListDefault), 1, LocalFilesPolicy.PageMax);
        var offset = LongArg(args, "offset", 0);
        if (offset < 0 || offset > LocalFilesPolicy.MaxOffset)
            return LocalFileCommandResult.Fail("invalid_params", "offset must be 0-999.");

        var entries = new List<FileEntryRecord>();
        var scanned = 0;
        var partial = false;
        string? partialReason = null;
        var permDenied = false;
        var snap = policy.CaptureSnapshot();

        try
        {
            foreach (var fsi in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                scanned++;
                if (IsSkippedEntry(fsi)) continue;
                var full = LocalFilesPolicy.NormalizeDir(fsi.FullName);
                if (IsReparsePoint(fsi))
                {
                    var (resolved, _, _) = policy.ValidatePath(full);
                    if (resolved == null) continue;
                }
                else if (policy.CheckDenylistOnly(full, snap) != null)
                {
                    continue;
                }
                entries.Add(ToEntryRecord(fsi, full));
                if (scanned >= LocalFilesPolicy.MaxScanned)
                {
                    partial = true;
                    partialReason = "scan_limit";
                    break;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            permDenied = true;
            partial = true;
            partialReason = "permission_denied";
        }

        SortEntries(entries, sort);
        var payload = BuildPageJson(dir, sort, (int)offset, limit, entries, scanned, partial, partialReason, permDenied);
        return LocalFileCommandResult.Success(payload, $"列出 {entries.Count} 项 ({dir})");
    }

    private LocalFileCommandResult ExecuteSearch(JsonObject args, CancellationToken ct)
    {
        var (dir, errCode, errMsg) = policy.ValidatePath(Str(args, "path"));
        if (dir == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (File.Exists(dir)) return LocalFileCommandResult.Fail("invalid_params", "That path is a file, not a folder. Use files.read for its contents.");
        if (!Directory.Exists(dir)) return LocalFileCommandResult.Fail("not_found", "No file or folder exists at that path.");

        var sort = Str(args, "sort");
        if (string.IsNullOrEmpty(sort)) sort = "modified_desc";
        if (sort is not ("modified_desc" or "modified_asc" or "created_desc" or "created_asc" or "size_desc" or "size_asc" or "name" or "name_desc"))
            return LocalFileCommandResult.Fail("invalid_params", "Invalid sort option: " + sort);

        var kind = Str(args, "kind");
        if (string.IsNullOrEmpty(kind)) kind = "any";
        if (kind is not ("any" or "file" or "folder"))
            return LocalFileCommandResult.Fail("invalid_params", "kind must be any, file or folder.");

        var limit = Math.Clamp(IntArg(args, "limit", LocalFilesPolicy.SearchDefault), 1, LocalFilesPolicy.PageMax);
        var offset = LongArg(args, "offset", 0);
        if (offset < 0 || offset > LocalFilesPolicy.MaxOffset)
            return LocalFileCommandResult.Fail("invalid_params", "offset must be 0-999.");

        var recursive = BoolArg(args, "recursive", true);
        var query = Str(args, "query");
        if (query.Length > 256)
            return LocalFileCommandResult.Fail("invalid_params", "query must be at most 256 characters.");
        var isGlobQuery = !string.IsNullOrEmpty(query) && (query.Contains('*') || query.Contains('?'));
        var collapsedGlob = isGlobQuery ? CollapseConsecutiveWildcards(query) : "";

        var extFilter = Str(args, "extension").Trim().TrimStart('.');
        var minSize = NullableLongArg(args, "min_size_bytes");
        var maxSize = NullableLongArg(args, "max_size_bytes");
        if (minSize.HasValue && maxSize.HasValue && minSize.Value > maxSize.Value)
            return LocalFileCommandResult.Fail("invalid_params", "min_size_bytes must not exceed max_size_bytes.");

        if (!TryParseOptionalIsoDate(Str(args, "modified_after"), out var modAfter))
            return LocalFileCommandResult.Fail("invalid_params", "modified_after must be a valid ISO 8601 date-time with time zone.");
        if (!TryParseOptionalIsoDate(Str(args, "modified_before"), out var modBefore))
            return LocalFileCommandResult.Fail("invalid_params", "modified_before must be a valid ISO 8601 date-time with time zone.");
        if (!TryParseOptionalIsoDate(Str(args, "created_after"), out var creAfter))
            return LocalFileCommandResult.Fail("invalid_params", "created_after must be a valid ISO 8601 date-time with time zone.");
        if (!TryParseOptionalIsoDate(Str(args, "created_before"), out var creBefore))
            return LocalFileCommandResult.Fail("invalid_params", "created_before must be a valid ISO 8601 date-time with time zone.");

        var matches = new List<FileEntryRecord>();
        var queue = new Queue<string>();
        queue.Enqueue(dir);
        var scanned = 0;
        var partial = false;
        string? partialReason = null;
        var permDenied = false;
        var snap = policy.CaptureSnapshot();
        var sw = Stopwatch.StartNew();

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed.TotalSeconds >= LocalFilesPolicy.ScanBudgetSeconds)
            {
                partial = true;
                partialReason ??= "timeout";
                break;
            }

            var cur = queue.Dequeue();
            IEnumerable<FileSystemInfo> items;
            try
            {
                items = new DirectoryInfo(cur).EnumerateFileSystemInfos();
            }
            catch (UnauthorizedAccessException)
            {
                permDenied = true;
                partial = true;
                partialReason ??= "permission_denied";
                continue;
            }
            catch
            {
                partial = true;
                partialReason ??= "enumeration_failed";
                continue;
            }

            foreach (var fsi in items)
            {
                ct.ThrowIfCancellationRequested();
                scanned++;
                if (scanned > LocalFilesPolicy.MaxScanned)
                {
                    partial = true;
                    partialReason ??= "scan_limit";
                    queue.Clear();
                    break;
                }
                if (sw.Elapsed.TotalSeconds >= LocalFilesPolicy.ScanBudgetSeconds)
                {
                    partial = true;
                    partialReason ??= "timeout";
                    queue.Clear();
                    break;
                }
                if (IsSkippedEntry(fsi)) continue;
                var full = LocalFilesPolicy.NormalizeDir(fsi.FullName);
                var isReparse = IsReparsePoint(fsi);
                if (isReparse)
                {
                    if (fsi is DirectoryInfo) continue;
                    var (resolved, _, _) = policy.ValidatePath(full);
                    if (resolved == null) continue;
                }
                else if (policy.CheckDenylistOnly(full, snap) != null)
                {
                    continue;
                }

                var isDir = fsi is DirectoryInfo;
                if (isDir && recursive && !isReparse)
                    queue.Enqueue(full);

                if (kind == "file" && isDir) continue;
                if (kind == "folder" && !isDir) continue;

                if (!string.IsNullOrEmpty(query))
                {
                    var nameOk = isGlobQuery
                        ? GlobMatchIgnoreCase(fsi.Name, collapsedGlob)
                        : fsi.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
                    if (!nameOk) continue;
                }
                if (!string.IsNullOrEmpty(extFilter))
                {
                    if (isDir) continue;
                    var fext = Path.GetExtension(fsi.Name).TrimStart('.');
                    if (!fext.Equals(extFilter, StringComparison.OrdinalIgnoreCase)) continue;
                }

                var rec = ToEntryRecord(fsi, full);
                if (minSize.HasValue && rec.SizeBytes < minSize.Value) continue;
                if (maxSize.HasValue && rec.SizeBytes > maxSize.Value) continue;
                if (modAfter.HasValue && rec.ModifiedUtc < modAfter.Value) continue;
                if (modBefore.HasValue && rec.ModifiedUtc > modBefore.Value) continue;
                if (creAfter.HasValue && rec.CreatedUtc < creAfter.Value) continue;
                if (creBefore.HasValue && rec.CreatedUtc > creBefore.Value) continue;

                matches.Add(rec);
                if (matches.Count >= LocalFilesPolicy.MaxMatches * 2)
                {
                    SortEntries(matches, sort);
                    matches.RemoveRange(LocalFilesPolicy.MaxMatches, matches.Count - LocalFilesPolicy.MaxMatches);
                    partial = true;
                    partialReason ??= "match_limit";
                }
            }
        }

        SortEntries(matches, sort);
        if (matches.Count > LocalFilesPolicy.MaxMatches)
        {
            matches.RemoveRange(LocalFilesPolicy.MaxMatches, matches.Count - LocalFilesPolicy.MaxMatches);
            partial = true;
            partialReason ??= "match_limit";
        }

        var payload = BuildPageJson(dir, sort, (int)offset, limit, matches, scanned, partial, partialReason, permDenied);
        payload["query"] = query;
        payload["recursive"] = recursive;
        return LocalFileCommandResult.Success(payload, $"搜索命中 {matches.Count} 项 ({dir})");
    }

    // ------------------- files.read（流式逐行读取，O(1) 堆内存防并发 OOM） ------------------- //

    private LocalFileCommandResult ExecuteRead(JsonObject args)
    {
        var (path, errCode, errMsg) = policy.ValidatePath(Str(args, "path"));
        if (path == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (Directory.Exists(path)) return LocalFileCommandResult.Fail("invalid_params", "That path is a folder. Use files.list or files.search.");
        if (!File.Exists(path)) return LocalFileCommandResult.Fail("not_found", "No file or folder exists at that path.");

        var fi = new FileInfo(path);
        var fileLen = fi.Length;
        if (fileLen > LocalFilesPolicy.MaxFileBytes)
            return LocalFileCommandResult.Fail("invalid_params", "That file is over 50 MB. Use files.upload to copy it to the VM.");

        // 仅读取头部最多 8 KiB 嗅探密码 CSV、图片魔数与文本编码，绝不将 50 MB 文件全量读入托管堆
        var headLen = (int)Math.Min(8192, fileLen);
        var head = new byte[headLen];
        if (headLen > 0)
        {
            using var probeFs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var got = 0;
            while (got < headLen)
            {
                var n = probeFs.Read(head, got, headLen - got);
                if (n <= 0) break;
                got += n;
            }
            if (got < headLen) Array.Resize(ref head, got);
        }

        if (LocalFilesPolicy.IsPasswordExportCsv(head))
            return LocalFileCommandResult.Fail("permission_denied", "That file appears to be a password export, so it isn't available to the agent.");

        var imgMime = DetectSupportedImageMime(head);
        if (imgMime != null)
        {
            if (fileLen > LocalFilesPolicy.ImageMaxBytes)
                return LocalFileCommandResult.Fail("invalid_params", "That image is over the 3 MB inline image limit. Use files.upload to copy the complete file to the VM.");
            var imgBytes = File.ReadAllBytes(path);
            var imgPayload = new JsonObject
            {
                ["ok"] = true,
                ["path"] = path,
                ["mime_type"] = imgMime,
                ["size_bytes"] = imgBytes.Length,
            };
            var att = new MuseNodeAttachment(Path.GetFileName(path), imgMime, imgBytes);
            return LocalFileCommandResult.Success(imgPayload, $"读取图片 {Path.GetFileName(path)} ({imgBytes.Length / 1024} KB)", new[] { att });
        }

        if (!TryDetectTextEncoding(head, fileLen, out var encoding, out var bomBytes, out var isUtf8))
            return LocalFileCommandResult.Fail("invalid_params", "That file isn't UTF-8 or UTF-16 text and isn't a supported image. Use files.upload to copy the complete file to the VM.");

        var offsetVal = IntArg(args, "offset", IntArg(args, "start_line", 1));
        var startLine = Math.Max(1, offsetVal);
        var limit = Math.Max(1, IntArg(args, "limit", LocalFilesPolicy.ReadDefaultLines));

        var sb = new StringBuilder();
        var usedBytes = 0;
        var emitted = 0;
        var totalLines = 0;
        var truncated = false;
        string? truncatedReason = null;
        var stopEmitting = false;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (bomBytes > 0) fs.Seek(bomBytes, SeekOrigin.Begin);
            using var reader = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 16384);

            // 逐行流式读取（校验 NUL 与非法字节，同时统计 totalLines，不持有整文件行列表）
            var buf = new char[8192];
            var lineSb = new StringBuilder(256);
            var sawAnyChar = false;
            var hasCharsOnLine = false;
            var endedWithNewline = false;
            var prevWasCr = false;
            var lineOverflow = false;
            const int MaxSingleLineChars = LocalFilesPolicy.ReadMaxBytes * 2;

            void FinishLine()
            {
                totalLines++;
                if (!stopEmitting && totalLines >= startLine && emitted < limit)
                {
                    var line = lineSb.ToString();
                    var lineBytes = Encoding.UTF8.GetByteCount(line) + (emitted > 0 ? 1 : 0);
                    if (lineOverflow || usedBytes + lineBytes > LocalFilesPolicy.ReadMaxBytes)
                    {
                        if (emitted == 0)
                        {
                            var clipped = ClipUtf8(line, LocalFilesPolicy.ReadMaxBytes);
                            sb.Append(clipped);
                            emitted = 1;
                            truncated = true;
                            truncatedReason = "line_too_long";
                        }
                        else
                        {
                            truncated = true;
                            truncatedReason = "byte_limit";
                        }
                        stopEmitting = true;
                    }
                    else
                    {
                        if (emitted > 0) { sb.Append('\n'); usedBytes++; }
                        sb.Append(line);
                        usedBytes += Encoding.UTF8.GetByteCount(line);
                        emitted++;
                    }
                }
                lineSb.Clear();
                lineOverflow = false;
                hasCharsOnLine = false;
            }

            while (true)
            {
                var n = reader.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                sawAnyChar = true;
                for (var i = 0; i < n; i++)
                {
                    var c = buf[i];
                    if (c == '\0')
                        return LocalFileCommandResult.Fail("invalid_params", "That file isn't UTF-8 or UTF-16 text and isn't a supported image. Use files.upload to copy the complete file to the VM.");

                    if (prevWasCr)
                    {
                        prevWasCr = false;
                        if (c == '\n')
                        {
                            endedWithNewline = true;
                            continue;
                        }
                    }

                    if (c == '\r')
                    {
                        FinishLine();
                        prevWasCr = true;
                        endedWithNewline = true;
                    }
                    else if (c == '\n')
                    {
                        FinishLine();
                        endedWithNewline = true;
                    }
                    else
                    {
                        endedWithNewline = false;
                        hasCharsOnLine = true;
                        // 仅当该行处于目标窗口内时才缓存字符，其余行直接丢弃，保持恒定内存占用
                        if (!stopEmitting && (totalLines + 1) >= startLine && emitted < limit)
                        {
                            if (lineSb.Length < MaxSingleLineChars)
                                lineSb.Append(c);
                            else
                                lineOverflow = true;
                        }
                    }
                }
            }

            if (sawAnyChar)
            {
                if (hasCharsOnLine || endedWithNewline)
                    FinishLine();
            }
        }
        catch (DecoderFallbackException)
        {
            return LocalFileCommandResult.Fail("invalid_params", "That file isn't UTF-8 or UTF-16 text and isn't a supported image. Use files.upload to copy the complete file to the VM.");
        }

        if (totalLines > 0 && startLine > totalLines)
            return LocalFileCommandResult.Fail("invalid_params", $"offset is past the end of the file, which has {totalLines} line(s).");

        var nextLine = startLine + emitted;
        var hasMoreLines = totalLines > 0 && nextLine <= totalLines;
        var eof = totalLines == 0 || !hasMoreLines;
        if (!eof && !truncated)
            truncated = true;

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["path"] = path,
            ["content"] = sb.ToString(),
            ["start_line"] = totalLines == 0 ? 0 : startLine,
            ["line_count"] = emitted,
            ["total_lines"] = totalLines,
            ["truncated"] = truncated,
            ["eof"] = eof,
            ["size_bytes"] = fileLen,
        };
        if (truncated)
        {
            if (hasMoreLines) payload["next_offset"] = nextLine;
            if (!string.IsNullOrEmpty(truncatedReason)) payload["truncated_reason"] = truncatedReason;
            payload["upload_hint"] = "Use files.upload with this path to copy the complete file to the VM without inline content limits.";
        }
        return LocalFileCommandResult.Success(payload, $"读取 {Path.GetFileName(path)} ({emitted}/{totalLines} 行)");
    }

    // ------------------- files.write & files.edit ------------------- //

    private async Task<LocalFileCommandResult> ExecuteWriteAsync(JsonObject args, IVmFileTransferBridge? vmBridge, CancellationToken ct)
    {
        var hasContent = args.ContainsKey("content") && args["content"] != null;
        var hasVmPath = args.ContainsKey("vm_path") && !string.IsNullOrWhiteSpace(Str(args, "vm_path"));
        if (!hasContent && !hasVmPath)
            return LocalFileCommandResult.Fail("invalid_params", "files.write requires content or vm_path.");
        if (hasContent && hasVmPath)
            return LocalFileCommandResult.Fail("invalid_params", "files.write accepts either content or vm_path, not both.");

        var (path, errCode, errMsg) = policy.ValidatePath(Str(args, "path"), rejectTopLevelReparsePoint: true);
        if (path == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (Directory.Exists(path)) return LocalFileCommandResult.Fail("invalid_params", "That path is a folder, not a file.");

        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            return LocalFileCommandResult.Fail("not_found", "Parent folder does not exist. Use files.mkdir first.");

        if (hasVmPath)
        {
            if (LocalFilesPolicy.IsExecutablePath(path))
                return LocalFileCommandResult.Fail("permission_denied", "Programs and scripts can't be written from the VM to this PC.");
            var vmPath = NormalizeVmRelativePath(Str(args, "vm_path"));
            if (vmPath == null)
                return LocalFileCommandResult.Fail("invalid_params", "vm_path must be a safe relative path inside the VM home.");
            if (vmBridge == null)
                return LocalFileCommandResult.Fail("temporarily_unavailable", "This PC is not connected to the VM right now.");

            var (ok, bytes, dCode, dErr) = await vmBridge.DownloadFileFromVmAsync(vmPath, LocalFilesPolicy.MaxFileBytes, ct).ConfigureAwait(false);
            if (!ok || bytes == null)
                return LocalFileCommandResult.Fail(dCode ?? "temporarily_unavailable", dErr ?? "VM download failed.");

            WriteAtomic(path, bytes);
            var quarantined = TryWriteMarkOfTheWeb(path);
            var payload = new JsonObject
            {
                ["ok"] = true,
                ["path"] = path,
                ["bytes_written"] = bytes.Length,
                ["vm_path"] = vmPath,
                ["quarantined"] = quarantined,
            };
            return LocalFileCommandResult.Success(payload, $"从 VM 写入 {Path.GetFileName(path)} ({bytes.Length} B)");
        }
        else
        {
            if (LocalFilesPolicy.IsExecutablePath(path))
                return LocalFileCommandResult.Fail("permission_denied", "Writing executable programs or scripts is refused.");
            var content = Str(args, "content");
            var bytes = Encoding.UTF8.GetBytes(content);
            if (bytes.Length > LocalFilesPolicy.WriteMaxBytes)
                return LocalFileCommandResult.Fail("invalid_params", "content is over 10 MB.");

            WriteAtomic(path, bytes);
            var payload = new JsonObject
            {
                ["ok"] = true,
                ["path"] = path,
                ["bytes_written"] = bytes.Length,
            };
            return LocalFileCommandResult.Success(payload, $"写入 {Path.GetFileName(path)} ({bytes.Length} B)");
        }
    }

    private LocalFileCommandResult ExecuteEdit(JsonObject args)
    {
        var (path, errCode, errMsg) = policy.ValidatePath(Str(args, "path"), rejectTopLevelReparsePoint: true);
        if (path == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (Directory.Exists(path)) return LocalFileCommandResult.Fail("invalid_params", "That path is a folder, not a file.");
        if (!File.Exists(path)) return LocalFileCommandResult.Fail("not_found", "No file or folder exists at that path.");
        if (LocalFilesPolicy.IsExecutablePath(path))
            return LocalFileCommandResult.Fail("permission_denied", "Editing executable programs or scripts is refused.");

        var oldText = Str(args, "old_text");
        var newText = args.ContainsKey("new_text") && args["new_text"] != null ? Str(args, "new_text") : null;
        if (string.IsNullOrEmpty(oldText))
            return LocalFileCommandResult.Fail("invalid_params", "old_text is required and must not be empty.");
        if (newText == null)
            return LocalFileCommandResult.Fail("invalid_params", "new_text is required (use an empty string to delete the matched text).");
        if (oldText == newText)
            return LocalFileCommandResult.Fail("invalid_params", "old_text and new_text are identical, so there is nothing to change.");

        var fi = new FileInfo(path);
        if (fi.Length > LocalFilesPolicy.WriteMaxBytes)
            return LocalFileCommandResult.Fail("invalid_params", "That file is over 10 MB, too large to edit in place.");

        heavyOpGate.Wait();
        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(path);
        }
        finally
        {
            heavyOpGate.Release();
        }
        if (LocalFilesPolicy.IsPasswordExportCsv(raw))
            return LocalFileCommandResult.Fail("permission_denied", "That file appears to be a password export.");
        if (!TryDecodeText(raw, out var text, out var encoding, out var newline))
            return LocalFileCommandResult.Fail("invalid_params", "That file is not UTF-8 or UTF-16 text, so it can't be edited.");

        var normOld = NormalizeNewlines(oldText, newline);
        var normNew = NormalizeNewlines(newText, newline);
        if (normOld == normNew)
            return LocalFileCommandResult.Fail("invalid_params", "old_text and new_text are the same once line endings are matched.");

        var first = text.IndexOf(normOld, StringComparison.Ordinal);
        if (first < 0)
            return LocalFileCommandResult.Fail("not_found", "old_text wasn't found in the file. Copy it verbatim from files.read.");
        // 从 first + 1 查找二次匹配，防止 "aaa" 匹配 "aaaa" 时漏判重叠多匹配
        var second = text.IndexOf(normOld, first + 1, StringComparison.Ordinal);
        if (second >= 0)
            return LocalFileCommandResult.Fail("invalid_params", "old_text appears more than once in the file. Include more surrounding text so it matches exactly one place.");

        var updated = string.Concat(text.AsSpan(0, first), normNew, text.AsSpan(first + normOld.Length));
        var encoded = EncodeTextWithOriginalEncoding(updated, encoding);
        if (encoded.Length > LocalFilesPolicy.MaxFileBytes)
            return LocalFileCommandResult.Fail("invalid_params", "The edited file would be over 50 MB.");

        WriteAtomic(path, encoded);
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["path"] = path,
            ["bytes_written"] = encoded.Length,
            ["replacements"] = 1,
        };
        return LocalFileCommandResult.Success(payload, $"编辑 {Path.GetFileName(path)} (1 处替换)");
    }

    // ------------------- files.mkdir / files.rename / files.copy ------------------- //

    private LocalFileCommandResult ExecuteMkdir(JsonObject args)
    {
        var (path, errCode, errMsg) = policy.ValidatePath(Str(args, "path"), rejectTopLevelReparsePoint: true);
        if (path == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        var createIntermediates = BoolArg(args, "create_intermediates", false);

        if (File.Exists(path))
            return LocalFileCommandResult.Fail("invalid_params", "A file is in the way of that folder path.");
        if (Directory.Exists(path))
        {
            if (createIntermediates)
                return LocalFileCommandResult.Success(new JsonObject { ["ok"] = true, ["path"] = path }, $"目录已存在 ({path})");
            return LocalFileCommandResult.Fail("invalid_params", "That folder already exists.");
        }

        var parent = Path.GetDirectoryName(path);
        if (!createIntermediates && (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)))
            return LocalFileCommandResult.Fail("not_found", "The parent folder does not exist. Pass create_intermediates=true or create it first.");

        Directory.CreateDirectory(path);
        return LocalFileCommandResult.Success(new JsonObject { ["ok"] = true, ["path"] = path }, $"已创建目录 {path}");
    }

    private LocalFileCommandResult ExecuteRename(JsonObject args)
    {
        var (from, fc, fm) = policy.ValidatePath(Str(args, "from_path"), rejectTopLevelReparsePoint: true);
        if (from == null) return LocalFileCommandResult.Fail(fc!, fm!);
        var (to, tc, tm) = policy.ValidatePath(Str(args, "to_path"), rejectTopLevelReparsePoint: true);
        if (to == null) return LocalFileCommandResult.Fail(tc!, tm!);

        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            return LocalFileCommandResult.Fail("invalid_params", "from_path and to_path are the same.");
        if (!File.Exists(from) && !Directory.Exists(from))
            return LocalFileCommandResult.Fail("not_found", "No file or folder exists at from_path.");
        if (File.Exists(to) || Directory.Exists(to))
            return LocalFileCommandResult.Fail("invalid_params", "Destination already exists.");
        if (LocalFilesPolicy.IsExecutablePath(to))
            return LocalFileCommandResult.Fail("permission_denied", "Renaming a file to an executable extension is refused.");

        var isDir = Directory.Exists(from);
        if (isDir)
        {
            if (LocalFilesPolicy.IsWithin(to, from))
                return LocalFileCommandResult.Fail("invalid_params", "A folder can't be moved into itself.");
            if (policy.EnclosesProtectedRoot(to))
                return LocalFileCommandResult.Fail("permission_denied", "Destination path encloses or targets a protected, credential, root, or blocked folder.");
            var subtreeDeny = policy.CheckSubtreeSafeForMutation(from);
            if (subtreeDeny != null)
                return LocalFileCommandResult.Fail(subtreeDeny.Value.Code, subtreeDeny.Value.Message);
            var fromRoot = Path.GetPathRoot(from);
            var toRoot = Path.GetPathRoot(to);
            if (!string.Equals(fromRoot, toRoot, StringComparison.OrdinalIgnoreCase))
                return LocalFileCommandResult.Fail("invalid_params", "A folder can't move to another drive.");
            var parent = Path.GetDirectoryName(to);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                return LocalFileCommandResult.Fail("not_found", "Destination parent folder does not exist.");
            Directory.Move(from, to);
        }
        else
        {
            var parent = Path.GetDirectoryName(to);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                return LocalFileCommandResult.Fail("not_found", "Destination parent folder does not exist.");
            MoveFileAcrossOrSameDrive(from, to);
        }

        return LocalFileCommandResult.Success(
            new JsonObject { ["ok"] = true, ["from_path"] = from, ["to_path"] = to },
            $"已移动 {Path.GetFileName(from)} → {to}");
    }

    private LocalFileCommandResult ExecuteCopy(JsonObject args, CancellationToken ct)
    {
        var (from, fc, fm) = policy.ValidatePath(Str(args, "from_path"), rejectTopLevelReparsePoint: true);
        if (from == null) return LocalFileCommandResult.Fail(fc!, fm!);
        var (to, tc, tm) = policy.ValidatePath(Str(args, "to_path"), rejectTopLevelReparsePoint: true);
        if (to == null) return LocalFileCommandResult.Fail(tc!, tm!);

        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            return LocalFileCommandResult.Fail("invalid_params", "from_path and to_path are the same.");
        if (!File.Exists(from) && !Directory.Exists(from))
            return LocalFileCommandResult.Fail("not_found", "No file or folder exists at from_path.");
        if (File.Exists(to) || Directory.Exists(to))
            return LocalFileCommandResult.Fail("invalid_params", "Destination already exists.");
        if (LocalFilesPolicy.IsExecutablePath(to))
            return LocalFileCommandResult.Fail("permission_denied", "Copying to an executable extension is refused.");

        var parent = Path.GetDirectoryName(to);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            return LocalFileCommandResult.Fail("not_found", "Destination parent folder does not exist.");

        if (File.Exists(from))
        {
            var fi = new FileInfo(from);
            if (fi.Length > LocalFilesPolicy.CopyMaxBytes)
                return LocalFileCommandResult.Fail("invalid_params", "That file is over 2 GiB, too large to copy.");
            File.Copy(from, to, overwrite: false);
            return LocalFileCommandResult.Success(
                new JsonObject { ["ok"] = true, ["from_path"] = from, ["to_path"] = to },
                $"已复制文件 {Path.GetFileName(from)}");
        }

        var snap = policy.CaptureSnapshot();
        if (LocalFilesPolicy.IsWithin(to, from))
            return LocalFileCommandResult.Fail("invalid_params", "A folder can't be copied into itself.");
        if (policy.EnclosesProtectedRoot(from, snap))
            return LocalFileCommandResult.Fail("permission_denied", "That folder encloses a protected or blocked folder.");
        if (policy.EnclosesProtectedRoot(to, snap))
            return LocalFileCommandResult.Fail("permission_denied", "Destination path encloses or targets a protected, credential, root, or blocked folder.");

        // 预扫描校验 2 GiB / 50,000 项 / 禁止含符号链接或源/目标黑名单子项
        long totalBytes = 0;
        var items = new List<(string Src, string Rel, bool IsDir)>();
        var queue = new Queue<string>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var cur = queue.Dequeue();
            foreach (var fsi in new DirectoryInfo(cur).EnumerateFileSystemInfos())
            {
                if (IsReparsePoint(fsi))
                    return LocalFileCommandResult.Fail("invalid_params", "That folder holds a link or junction, so files.copy won't copy it as a whole.");
                var full = LocalFilesPolicy.NormalizeDir(fsi.FullName);
                if (policy.CheckDenylistOnly(full, snap) != null)
                    return LocalFileCommandResult.Fail("permission_denied", "That folder holds protected or credential items and can't be copied as a whole.");
                var rel = Path.GetRelativePath(from, full);
                var destNorm = LocalFilesPolicy.NormalizeDir(Path.Combine(to, rel));
                if (policy.CheckDenylistOnly(destNorm, snap) != null)
                    return LocalFileCommandResult.Fail("permission_denied", "Destination folder would create protected or credential items and is refused.");
                var isDir = fsi is DirectoryInfo;
                items.Add((full, rel, isDir));
                if (!isDir && fsi is FileInfo ff) totalBytes += ff.Length;
                if (items.Count > LocalFilesPolicy.CopyMaxItems || totalBytes > LocalFilesPolicy.CopyMaxBytes)
                    return LocalFileCommandResult.Fail("invalid_params", "That is too large to copy with files.copy (over 2 GiB or 50,000 items).");
                if (isDir) queue.Enqueue(full);
            }
        }

        Directory.CreateDirectory(to);
        foreach (var (src, rel, isDir) in items)
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(to, rel);
            if (isDir) Directory.CreateDirectory(dest);
            else File.Copy(src, dest, overwrite: false);
        }

        return LocalFileCommandResult.Success(
            new JsonObject { ["ok"] = true, ["from_path"] = from, ["to_path"] = to },
            $"已复制文件夹 ({items.Count} 项)");
    }

    // ------------------- files.trash / files.delete / files.restore ------------------- //

    private LocalFileCommandResult ExecuteTrash(JsonObject args) => RunBatchRemoval(args, permanent: false);
    private LocalFileCommandResult ExecuteDelete(JsonObject args) => RunBatchRemoval(args, permanent: true);

    private LocalFileCommandResult RunBatchRemoval(JsonObject args, bool permanent)
    {
        var pathsJson = Str(args, "paths_json");
        if (string.IsNullOrWhiteSpace(pathsJson) || Encoding.UTF8.GetByteCount(pathsJson) > LocalFilesPolicy.PathsJsonMaxBytes)
            return LocalFileCommandResult.Fail("invalid_params", "paths_json must be a JSON array string of 1+ absolute paths, at most 4 KiB.");

        List<string> rawPaths;
        try
        {
            var node = JsonNode.Parse(pathsJson) as JsonArray;
            if (node == null || node.Count == 0)
                return LocalFileCommandResult.Fail("invalid_params", "paths_json must contain at least 1 path.");
            rawPaths = new List<string>(node.Count);
            foreach (var item in node)
            {
                if (item is not JsonValue jv || !jv.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s))
                    return LocalFileCommandResult.Fail("invalid_params", "Every entry in paths_json must be a non-empty string.");
                rawPaths.Add(s);
            }
        }
        catch
        {
            return LocalFileCommandResult.Fail("invalid_params", "paths_json is not a valid JSON array of strings.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = 0;
        var results = new JsonArray();
        var permDeniedPaths = new JsonArray();
        var removedCount = 0;
        var failedCount = 0;

        foreach (var rp in rawPaths)
        {
            var (canonical, errCode, errMsg) = policy.ValidatePath(rp, rejectTopLevelReparsePoint: true);
            if (canonical == null)
            {
                failedCount++;
                results.Add(new JsonObject { ["path"] = rp, ["status"] = "failed", ["message"] = errMsg });
                if (errCode == "permission_denied") permDeniedPaths.Add(rp);
                continue;
            }
            if (!seen.Add(canonical))
            {
                duplicates++;
                continue;
            }
            if (!File.Exists(canonical) && !Directory.Exists(canonical))
            {
                failedCount++;
                results.Add(new JsonObject { ["path"] = canonical, ["status"] = "failed", ["message"] = "No file or folder exists at that path." });
                continue;
            }
            if (Directory.Exists(canonical))
            {
                var subtreeDeny = policy.CheckSubtreeSafeForMutation(canonical);
                if (subtreeDeny != null)
                {
                    failedCount++;
                    results.Add(new JsonObject { ["path"] = canonical, ["status"] = "failed", ["message"] = subtreeDeny.Value.Message });
                    if (subtreeDeny.Value.Code == "permission_denied") permDeniedPaths.Add(canonical);
                    continue;
                }
            }

            try
            {
                if (permanent)
                {
                    if (Directory.Exists(canonical)) Directory.Delete(canonical, recursive: true);
                    else File.Delete(canonical);
                    removedCount++;
                    results.Add(new JsonObject { ["path"] = canonical, ["status"] = "removed" });
                }
                else
                {
                    Directory.CreateDirectory(trashRoot);
                    var stamp = $"{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
                    var slotDir = Path.Combine(trashRoot, stamp);
                    Directory.CreateDirectory(slotDir);
                    var leaf = Path.GetFileName(canonical);
                    if (string.IsNullOrEmpty(leaf)) leaf = "item";
                    var trashedPath = Path.Combine(slotDir, leaf);
                    var isDir = Directory.Exists(canonical);
                    if (isDir) MoveDirectoryAcrossOrSameDrive(canonical, trashedPath, checkSourceDenylist: true);
                    else MoveFileAcrossOrSameDrive(canonical, trashedPath);

                    lock (trashGate)
                        sessionTrash.Add(new TrashedRecord(canonical, trashedPath, isDir, DateTimeOffset.UtcNow));

                    removedCount++;
                    results.Add(new JsonObject
                    {
                        ["path"] = canonical,
                        ["status"] = "removed",
                        ["trashed_path"] = trashedPath,
                    });
                }
            }
            catch (UnauthorizedAccessException)
            {
                failedCount++;
                permDeniedPaths.Add(canonical);
                results.Add(new JsonObject { ["path"] = canonical, ["status"] = "failed", ["message"] = "Windows denied access to that path." });
            }
            catch (Exception ex)
            {
                failedCount++;
                results.Add(new JsonObject { ["path"] = canonical, ["status"] = "failed", ["message"] = ex.Message });
            }
        }

        if (removedCount == 0)
            return LocalFileCommandResult.Fail("invalid_params", $"None of the {results.Count} path(s) could be {(permanent ? "deleted permanently" : "moved to trash")}.");

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["permanent"] = permanent,
            ["requested_count"] = results.Count,
            ["removed_count"] = removedCount,
            ["failed_count"] = failedCount,
            ["results"] = results,
        };
        if (permDeniedPaths.Count > 0) payload["permission_denied_paths"] = permDeniedPaths;
        if (duplicates > 0) payload["duplicates_ignored"] = duplicates;
        return LocalFileCommandResult.Success(payload, $"{(permanent ? "永久删除" : "移入回收站")} {removedCount}/{results.Count} 项");
    }

    private LocalFileCommandResult ExecuteRestore(JsonObject args)
    {
        var (path, errCode, errMsg) = policy.ValidatePath(Str(args, "path"), rejectTopLevelReparsePoint: true);
        if (path == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (File.Exists(path) || Directory.Exists(path))
            return LocalFileCommandResult.Fail("invalid_params", "Something is at that path again, and restoring would overwrite it.");

        TrashedRecord? found = null;
        lock (trashGate)
        {
            for (var i = sessionTrash.Count - 1; i >= 0; i--)
            {
                if (string.Equals(sessionTrash[i].OriginalPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    found = sessionTrash[i];
                    // 原子弹出防止并发 files.restore 重复消费同一条回收站记录；失败时放回
                    sessionTrash.RemoveAt(i);
                    break;
                }
            }
        }
        if (found == null || (!File.Exists(found.TrashedPath) && !Directory.Exists(found.TrashedPath)))
            return LocalFileCommandResult.Fail("permission_denied", "Only items files.trash moved since Muse started can be restored, and none matched that path.");

        try
        {
            if (found.IsDirectory)
            {
                var snap = policy.CaptureSnapshot();
                if (policy.EnclosesProtectedRoot(path, snap))
                    throw new UnauthorizedAccessException("Restore target encloses a protected or blocked folder.");
                // 即使同盘重命名，也要对拟恢复的目标子树重新校验黑名单/用户新增屏蔽目录与软链
                VerifyRestoreSubtreeAllowed(found.TrashedPath, path, snap);
            }

            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            if (found.IsDirectory) MoveDirectoryAcrossOrSameDrive(found.TrashedPath, path, checkSourceDenylist: false);
            else MoveFileAcrossOrSameDrive(found.TrashedPath, path);
        }
        catch
        {
            if (File.Exists(found.TrashedPath) || Directory.Exists(found.TrashedPath))
            {
                lock (trashGate) sessionTrash.Add(found);
            }
            throw;
        }

        try
        {
            var slotDir = Path.GetDirectoryName(found.TrashedPath);
            if (!string.IsNullOrEmpty(slotDir) && Directory.Exists(slotDir) && !Directory.EnumerateFileSystemEntries(slotDir).Any())
                Directory.Delete(slotDir, false);
        }
        catch { }

        return LocalFileCommandResult.Success(new JsonObject { ["ok"] = true, ["path"] = path }, $"已恢复 {path}");
    }

    private void VerifyRestoreSubtreeAllowed(string trashedRoot, string destRoot, LocalFilesPolicy.PolicyConfigSnapshot snap)
    {
        var queue = new Queue<(string Src, string Dst, int Depth)>();
        queue.Enqueue((trashedRoot, destRoot, 0));
        var scanned = 0;
        while (queue.Count > 0)
        {
            var (curSrc, curDst, depth) = queue.Dequeue();
            if (depth > 64)
                throw new UnauthorizedAccessException("Restore folder nesting is too deep.");
            foreach (var fsi in new DirectoryInfo(curSrc).EnumerateFileSystemInfos())
            {
                scanned++;
                if (scanned > LocalFilesPolicy.CopyMaxItems)
                    throw new IOException("Restore folder exceeds maximum item limit.");
                if (IsReparsePoint(fsi))
                    throw new UnauthorizedAccessException("Restore folder contains a symbolic link or junction.");
                var nextDst = LocalFilesPolicy.NormalizeDir(Path.Combine(curDst, fsi.Name));
                if (policy.CheckDenylistOnly(nextDst, snap) != null)
                    throw new UnauthorizedAccessException("Restore target contains a path now blocked or protected.");
                if (fsi is DirectoryInfo)
                {
                    if (policy.EnclosesProtectedRoot(nextDst, snap))
                        throw new UnauthorizedAccessException("Restore target encloses a protected or blocked folder.");
                    queue.Enqueue((fsi.FullName, nextDst, depth + 1));
                }
            }
        }
    }

    // ------------------- files.upload & files.download ------------------- //

    private async Task<LocalFileCommandResult> ExecuteUploadAsync(JsonObject args, IVmFileTransferBridge? vmBridge, CancellationToken ct)
    {
        var (path, errCode, errMsg) = policy.ValidatePath(Str(args, "path"));
        if (path == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (Directory.Exists(path)) return LocalFileCommandResult.Fail("invalid_params", "That path is a folder. Upload the files in it one at a time.");
        if (!File.Exists(path)) return LocalFileCommandResult.Fail("not_found", "No file or folder exists at that path.");

        var fi = new FileInfo(path);
        if (fi.Length > LocalFilesPolicy.MaxFileBytes)
            return LocalFileCommandResult.Fail("invalid_params", "That file is over 50 MB, too large to upload.");
        if (fi.Length > 0)
        {
            var head = new byte[Math.Min(4096, (int)fi.Length)];
            await using (var fs = File.OpenRead(path))
                _ = await fs.ReadAsync(head, ct).ConfigureAwait(false);
            if (LocalFilesPolicy.IsPasswordExportCsv(head))
                return LocalFileCommandResult.Fail("permission_denied", "That file appears to be a password export.");
        }
        if (vmBridge == null)
            return LocalFileCommandResult.Fail("temporarily_unavailable", "This PC is not connected to the VM right now.");

        var (ok, uploadedPath, bytesWritten, err) = await vmBridge.UploadFileToVmAsync(path, Path.GetFileName(path), ct).ConfigureAwait(false);
        if (!ok || string.IsNullOrEmpty(uploadedPath))
            return LocalFileCommandResult.Fail("temporarily_unavailable", err ?? "The VM did not accept the upload.");

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["path"] = path,
            ["uploaded_path"] = uploadedPath,
            ["size_bytes"] = bytesWritten > 0 ? bytesWritten : fi.Length,
        };
        return LocalFileCommandResult.Success(payload, $"已上传至 VM: {uploadedPath}");
    }

    private async Task<LocalFileCommandResult> ExecuteDownloadAsync(JsonObject args, IVmFileTransferBridge? vmBridge, CancellationToken ct)
    {
        var vmPath = NormalizeVmRelativePath(Str(args, "vm_path"));
        if (vmPath == null)
            return LocalFileCommandResult.Fail("invalid_params", "vm_path must name one file relative to the VM home, such as outputs/report.pdf.");

        var (path, errCode, errMsg) = policy.ValidatePath(Str(args, "path"), rejectTopLevelReparsePoint: true);
        if (path == null) return LocalFileCommandResult.Fail(errCode!, errMsg!);
        if (File.Exists(path) || Directory.Exists(path))
            return LocalFileCommandResult.Fail("invalid_params", "Destination already exists. files.download never overwrites.");
        if (LocalFilesPolicy.IsExecutablePath(path))
            return LocalFileCommandResult.Fail("permission_denied", "Programs and scripts can't be saved from the VM to this PC.");

        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            return LocalFileCommandResult.Fail("not_found", "Destination parent folder does not exist.");
        if (vmBridge == null)
            return LocalFileCommandResult.Fail("temporarily_unavailable", "This PC is not connected to the VM right now.");

        var (ok, data, dCode, dErr) = await vmBridge.DownloadFileFromVmAsync(vmPath, LocalFilesPolicy.MaxFileBytes, ct).ConfigureAwait(false);
        if (!ok || data == null)
            return LocalFileCommandResult.Fail(dCode ?? "temporarily_unavailable", dErr ?? "VM download failed.");

        WriteAtomic(path, data, failIfExists: true);
        var quarantined = TryWriteMarkOfTheWeb(path);
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["vm_path"] = vmPath,
            ["path"] = path,
            ["size_bytes"] = data.Length,
            ["quarantined"] = quarantined,
        };
        return LocalFileCommandResult.Success(payload, $"已下载到本地 {Path.GetFileName(path)} ({data.Length} B)");
    }

    // ------------------- 辅助方法 ------------------- //

    private sealed record FileEntryRecord(
        string Name, string Path, long SizeBytes, DateTimeOffset ModifiedUtc, DateTimeOffset CreatedUtc, bool IsDirectory);

    private static bool IsSkippedEntry(FileSystemInfo fsi)
    {
        if (fsi.Name.StartsWith('.')) return true;
        try
        {
            var attrs = fsi.Attributes;
            if ((attrs & FileAttributes.Hidden) != 0 || (attrs & FileAttributes.System) != 0) return true;
            // Windows OneDrive/Cloud-only 占位文件（FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x400000, OFFLINE = 0x1000）
            if (((int)attrs & 0x0040_0000) != 0 || ((int)attrs & 0x0004_0000) != 0) return true;
        }
        catch { }
        return false;
    }

    private static bool IsReparsePoint(FileSystemInfo fsi)
    {
        try { return (fsi.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static FileEntryRecord ToEntryRecord(FileSystemInfo fsi, string canonical)
    {
        var isDir = fsi is DirectoryInfo;
        long size = 0;
        if (!isDir && fsi is FileInfo fi)
        {
            try { size = fi.Length; } catch { }
        }
        DateTimeOffset mod = DateTimeOffset.MinValue;
        DateTimeOffset cre = DateTimeOffset.MinValue;
        try { mod = new DateTimeOffset(fsi.LastWriteTimeUtc, TimeSpan.Zero); } catch { }
        try { cre = new DateTimeOffset(fsi.CreationTimeUtc, TimeSpan.Zero); } catch { }
        return new FileEntryRecord(fsi.Name, canonical, size, mod, cre, isDir);
    }

    private static void SortEntries(List<FileEntryRecord> entries, string sort)
    {
        entries.Sort((a, b) => sort switch
        {
            "size_asc" => a.SizeBytes != b.SizeBytes ? a.SizeBytes.CompareTo(b.SizeBytes) : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path),
            "size_desc" => a.SizeBytes != b.SizeBytes ? b.SizeBytes.CompareTo(a.SizeBytes) : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path),
            "modified_asc" => a.ModifiedUtc != b.ModifiedUtc ? a.ModifiedUtc.CompareTo(b.ModifiedUtc) : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path),
            "modified_desc" => a.ModifiedUtc != b.ModifiedUtc ? b.ModifiedUtc.CompareTo(a.ModifiedUtc) : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path),
            "created_asc" => a.CreatedUtc != b.CreatedUtc ? a.CreatedUtc.CompareTo(b.CreatedUtc) : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path),
            "created_desc" => a.CreatedUtc != b.CreatedUtc ? b.CreatedUtc.CompareTo(a.CreatedUtc) : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path),
            "name_desc" => StringComparer.OrdinalIgnoreCase.Compare(b.Name, a.Name),
            _ => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name),
        });
    }

    private static JsonObject BuildPageJson(
        string path, string sort, int offset, int limit,
        List<FileEntryRecord> matches, int scanned, bool partial, string? partialReason, bool permDenied)
    {
        var page = matches.Skip(offset).Take(limit).ToList();
        var arr = new JsonArray();
        foreach (var e in page)
        {
            var obj = new JsonObject
            {
                ["name"] = e.Name,
                ["path"] = e.Path,
                ["size_bytes"] = e.SizeBytes,
                ["modified_at"] = e.ModifiedUtc == DateTimeOffset.MinValue ? "" : e.ModifiedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["is_directory"] = e.IsDirectory,
            };
            if (e.CreatedUtc != DateTimeOffset.MinValue)
                obj["created_at"] = e.CreatedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            arr.Add(obj);
        }

        var nextOffset = offset + page.Count;
        var hasMore = nextOffset < matches.Count && nextOffset <= LocalFilesPolicy.MaxOffset;
        var truncated = hasMore || partial;

        var res = new JsonObject
        {
            ["path"] = path,
            ["sort"] = sort,
            ["offset"] = offset,
            ["total_count"] = matches.Count,
            ["match_count"] = matches.Count,
            ["scanned_count"] = scanned,
            ["truncated"] = truncated,
            ["partial"] = partial,
            ["entries"] = arr,
        };
        if (hasMore) res["next_offset"] = nextOffset;
        if (permDenied) res["permission_denied"] = true;
        if (partial && !string.IsNullOrEmpty(partialReason)) res["partial_reason"] = partialReason;
        return res;
    }

    public static string? NormalizeVmRelativePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var p = raw.Trim();
        if (p.StartsWith("~/", StringComparison.Ordinal)) p = p[2..];
        if (string.IsNullOrEmpty(p) || p.StartsWith('/') || p.Contains('\\') || p.Contains('\0')) return null;
        if (Encoding.UTF8.GetByteCount(p) > 1024) return null;
        foreach (var ch in p)
        {
            if (char.IsControl(ch)) return null;
        }
        var segs = p.Split('/');
        foreach (var s in segs)
        {
            if (s is "" or "." or "..") return null;
        }
        return string.Join('/', segs);
    }

    private static string? DetectSupportedImageMime(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8'
            && (bytes[4] == '7' || bytes[4] == '9') && bytes[5] == 'a')
            return "image/gif";
        if (bytes.Length >= 12 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return "image/webp";
        return null;
    }

    private static bool TryDetectTextEncoding(byte[] head, long totalLen, out Encoding encoding, out int bomBytes, out bool isUtf8)
    {
        encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        bomBytes = 0;
        isUtf8 = true;

        // 显式拒绝 UTF-32 LE/BE（FF FE 00 00 与 00 00 FE FF），绝不把 UTF-32 误判成 UTF-16 LE
        if (head.Length >= 4 && head[0] == 0xFF && head[1] == 0xFE && head[2] == 0x00 && head[3] == 0x00)
            return false;
        if (head.Length >= 4 && head[0] == 0x00 && head[1] == 0x00 && head[2] == 0xFE && head[3] == 0xFF)
            return false;

        if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE)
        {
            if ((totalLen - 2) % 2 != 0) return false;
            var u16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            if (!LooksValidUtf16Head(head, u16)) return false;
            encoding = u16;
            bomBytes = 2;
            isUtf8 = false;
            return true;
        }
        if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF)
        {
            if ((totalLen - 2) % 2 != 0) return false;
            var u16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            if (!LooksValidUtf16Head(head, u16Be)) return false;
            encoding = u16Be;
            bomBytes = 2;
            isUtf8 = false;
            return true;
        }

        var hasUtf8Bom = head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
        bomBytes = hasUtf8Bom ? 3 : 0;
        if (Array.IndexOf(head, (byte)0, bomBytes) >= 0) return false;
        encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasUtf8Bom, throwOnInvalidBytes: true);
        isUtf8 = true;
        return true;
    }

    private static bool LooksValidUtf16Head(byte[] head, Encoding u16)
    {
        var payloadLen = (head.Length - 2) & ~1;
        if (payloadLen <= 0) return true;
        try
        {
            // 若头部正好落在代理项高半区边界，允许退后 2 字节校验
            var checkLen = payloadLen;
            string sample;
            try { sample = u16.GetString(head, 2, checkLen); }
            catch (DecoderFallbackException) when (checkLen >= 2)
            {
                sample = u16.GetString(head, 2, checkLen - 2);
            }
            var badCtrl = 0;
            foreach (var ch in sample)
            {
                if (ch == '\0') return false;
                if (ch < 0x20 && ch is not ('\r' or '\n' or '\t')) badCtrl++;
            }
            return sample.Length == 0 || badCtrl * 20 <= sample.Length;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecodeText(byte[] raw, out string text, out Encoding encoding, out string newline)
    {
        text = "";
        encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        newline = "\n";

        if (!TryDetectTextEncoding(raw, raw.Length, out var detected, out var bomBytes, out _))
            return false;

        try
        {
            var decoded = detected.GetString(raw, bomBytes, raw.Length - bomBytes);
            if (decoded.IndexOf('\0') >= 0) return false;
            text = decoded;
            encoding = detected;
            newline = DetectNewline(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] EncodeTextWithOriginalEncoding(string text, Encoding encoding)
    {
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(text);
        if (preamble.Length == 0) return body;
        var all = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, all, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, all, preamble.Length, body.Length);
        return all;
    }

    private static string DetectNewline(string s)
    {
        var idx = s.IndexOfAny(new[] { '\r', '\n' });
        if (idx < 0) return "\n";
        if (s[idx] == '\r') return (idx + 1 < s.Length && s[idx + 1] == '\n') ? "\r\n" : "\r";
        return "\n";
    }

    private static string NormalizeNewlines(string s, string target)
        => s.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", target);

    private static List<string> SplitLinesPreserveOrder(string text)
    {
        var lines = new List<string>();
        if (text.Length == 0) return lines;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                lines.Add(text[start..i]);
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }
            else if (text[i] == '\n')
            {
                lines.Add(text[start..i]);
                start = i + 1;
            }
        }
        if (start <= text.Length) lines.Add(text[start..]);
        return lines;
    }

    private static string ClipUtf8(string s, int maxBytes)
    {
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in s.EnumerateRunes())
        {
            var len = rune.Utf8SequenceLength;
            if (used + len > maxBytes) break;
            sb.Append(rune);
            used += len;
        }
        return sb.ToString();
    }

    private static void WriteAtomic(string destPath, byte[] data, bool failIfExists = false)
    {
        if (failIfExists && File.Exists(destPath))
            throw new IOException("Destination file already exists.");
        var dir = Path.GetDirectoryName(destPath)!;
        var tmp = Path.Combine(dir, $".muse-write-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tmp, data);
            File.Move(tmp, destPath, overwrite: !failIfExists);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static bool TryWriteMarkOfTheWeb(string filePath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            File.WriteAllText(filePath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
            return true;
        }
        catch { return false; }
    }

    private const int HResultErrorNotSameDevice = unchecked((int)0x80070011); // Win32 ERROR_NOT_SAME_DEVICE (17)

    private static void MoveFileAcrossOrSameDrive(string src, string dst)
    {
        var sameRoot = string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(dst), StringComparison.OrdinalIgnoreCase);
        if (sameRoot)
        {
            try
            {
                File.Move(src, dst, overwrite: false);
                return;
            }
            catch (IOException ex) when (ex.HResult == HResultErrorNotSameDevice)
            {
                // 同盘符下的独立卷挂载点跨卷场景，继续走受控跨卷回退；同盘锁文件等错误直接抛出不半毁
            }
        }

        // 跨卷移动必须强制校验 2 GiB 上限，杜绝 .NET File.Move (MOVEFILE_COPY_ALLOWED) 绕过上限执行无界跨盘拷贝
        var fi = new FileInfo(src);
        if (fi.Length > LocalFilesPolicy.CopyMaxBytes)
            throw new IOException("File exceeds 2 GiB limit for cross-drive move.");

        File.Copy(src, dst, overwrite: false);
        try
        {
            File.Delete(src);
        }
        catch
        {
            // 单文件删除失败时源完好无损，清理已复制的目标副本以保证事务回滚
            try { if (File.Exists(dst)) File.Delete(dst); } catch { }
            throw;
        }
    }

    private void MoveDirectoryAcrossOrSameDrive(string src, string dst, bool checkSourceDenylist)
    {
        var sameRoot = string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(dst), StringComparison.OrdinalIgnoreCase);
        if (sameRoot)
        {
            try
            {
                Directory.Move(src, dst);
                return;
            }
            catch (IOException ex) when (ex.HResult == HResultErrorNotSameDevice)
            {
                // 同盘符下的独立卷挂载点跨卷场景，继续走受控跨卷回退；同盘锁文件等错误直接抛出
            }
        }

        // 跨卷移动回退：严格拒绝符号链接/联接/循环/黑名单项，并强制上限保护；复制阶段失败自动回滚部分目标目录
        var snap = policy.CaptureSnapshot();
        var items = 0;
        long bytes = 0;
        try
        {
            SafeCopyDirectoryRecursive(src, dst, depth: 0, checkSourceDenylist, snap, ref items, ref bytes);
        }
        catch
        {
            try { if (Directory.Exists(dst)) Directory.Delete(dst, recursive: true); } catch { }
            throw;
        }
        Directory.Delete(src, recursive: true);
    }

    private void SafeCopyDirectoryRecursive(
        string src, string dst, int depth, bool checkSourceDenylist, LocalFilesPolicy.PolicyConfigSnapshot snap, ref int items, ref long bytes)
    {
        if (depth > 64)
            throw new UnauthorizedAccessException("Folder nesting is too deep to move safely.");

        var srcInfo = new DirectoryInfo(src);
        if (IsReparsePoint(srcInfo))
            throw new UnauthorizedAccessException("Refusing to follow symbolic link or junction during directory move.");

        Directory.CreateDirectory(dst);
        foreach (var fsi in srcInfo.EnumerateFileSystemInfos())
        {
            if (IsReparsePoint(fsi))
                throw new UnauthorizedAccessException("Directory contains symbolic link or junction; move refused.");

            var srcFull = LocalFilesPolicy.NormalizeDir(fsi.FullName);
            var dstFull = Path.Combine(dst, fsi.Name);
            if (checkSourceDenylist && policy.CheckDenylistOnly(srcFull, snap) != null)
                throw new UnauthorizedAccessException("Directory contains protected or credential items; move refused.");
            if (!checkSourceDenylist && policy.CheckDenylistOnly(LocalFilesPolicy.NormalizeDir(dstFull), snap) != null)
                throw new UnauthorizedAccessException("Restore target contains protected or credential items; move refused.");

            items++;
            if (items > LocalFilesPolicy.CopyMaxItems)
                throw new IOException("Directory exceeds maximum item limit for cross-drive move.");

            if (fsi is DirectoryInfo)
            {
                SafeCopyDirectoryRecursive(srcFull, dstFull, depth + 1, checkSourceDenylist, snap, ref items, ref bytes);
            }
            else if (fsi is FileInfo fi)
            {
                bytes += fi.Length;
                if (bytes > LocalFilesPolicy.CopyMaxBytes)
                    throw new IOException("Directory exceeds 2 GiB limit for cross-drive move.");
                File.Copy(srcFull, dstFull, overwrite: false);
            }
        }
    }

    private static string CollapseConsecutiveWildcards(string pattern)
    {
        var sb = new StringBuilder(pattern.Length);
        var prevStar = false;
        foreach (var c in pattern)
        {
            if (c == '*')
            {
                if (!prevStar) sb.Append('*');
                prevStar = true;
            }
            else
            {
                sb.Append(c);
                prevStar = false;
            }
        }
        return sb.ToString();
    }

    /// <summary>无回溯 O(N*M) 迭代通配符匹配（支持 * 与 ?，大小写不敏感，100% 免疫 ReDoS）。</summary>
    internal static bool GlobMatchIgnoreCase(string text, string pattern)
    {
        var ti = 0;
        var pi = 0;
        var starIdx = -1;
        var matchIdx = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(text[ti])))
            {
                ti++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = ti;
            }
            else if (starIdx != -1)
            {
                pi = starIdx + 1;
                ti = ++matchIdx;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }

    private static bool TryParseOptionalIsoDate(string raw, out DateTimeOffset? value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = null;
            return true;
        }
        var trimmed = raw.Trim();
        // 支持标准 ISO-8601 带时区（Z 或 +/-HH:mm）与常见日期格式，非法日期直接报 invalid_params
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var dto))
        {
            value = dto.ToUniversalTime();
            return true;
        }
        value = null;
        return false;
    }

    private static string ShortPaths(string rawJson)
    {
        try
        {
            if (JsonNode.Parse(rawJson) is JsonArray arr)
            {
                var list = arr.Select(x => x?.GetValue<string>() ?? "").Where(s => !string.IsNullOrEmpty(s)).Take(3).ToList();
                return string.Join(", ", list) + (arr.Count > 3 ? $" 等 {arr.Count} 项" : "");
            }
        }
        catch { }
        return rawJson;
    }

    private static string Str(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<string>(out var s) ? (s ?? "") : "";

    private static int IntArg(JsonObject obj, string key, int def)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return def;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        return def;
    }

    private static long LongArg(JsonObject obj, string key, long def)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return def;
        if (jv.TryGetValue<long>(out var l)) return l;
        if (jv.TryGetValue<int>(out var i)) return i;
        return def;
    }

    private static long? NullableLongArg(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jv) return null;
        if (jv.TryGetValue<long>(out var l)) return l;
        if (jv.TryGetValue<int>(out var i)) return i;
        return null;
    }

    private static bool BoolArg(JsonObject obj, string key, bool def)
        => obj.TryGetPropertyValue(key, out var node) && node is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : def;
}
