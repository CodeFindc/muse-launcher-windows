using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MuseLauncher.Core;

/// <summary>
/// Jarvis FS HTTP 客户端（镜像 Android JarvisFsClient.java）：
/// - 严格通过 ProxyTransportLease 遵循账号代理（Fail-Closed，绝不静默直连）；
/// - 强制仅接受 https:// / wss://（禁止明文），且禁止将 muse.ai / meta.ai 网页主机误作文件网关；
/// - 64 KiB 流式 multipart 上传与流式下载，带实时进度回调；
/// - 文件名清洗覆盖主名与扩展名，重命名支持中文 Unicode 并严格防路径穿越。
/// </summary>
public sealed class JarvisFsClient
{
    public const string UploadPathPrefix = "workspace/user/files/";
    public const int CopyBuffer = 64 * 1024;
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly Regex UnsafeBaseChars = new("[^a-zA-Z0-9._-]", RegexOptions.Compiled);
    private static readonly Regex UnsafeExtChars = new("[^a-zA-Z0-9.]", RegexOptions.Compiled);
    private static readonly Regex ControlChars = new(@"[\p{C}]", RegexOptions.Compiled);
    private static long seqCounter;

    public delegate void ProgressCallback(long transferredBytes, long totalBytes);

    public sealed record WriteResult(
        bool Ok,
        string? Path,
        long BytesWritten,
        string? Message,
        string? Code,
        int HttpStatus);

    public sealed record FsEntry(
        string Name,
        string Path,
        bool IsDirectory,
        long Size,
        string RawJson);

    public sealed record ListResult(
        bool Ok,
        string Path,
        List<FsEntry> Entries,
        string? Message);

    public sealed record AttachmentResult(
        string UploadedPath,
        string MimeType,
        string FileName,
        long ByteLen);

    private readonly string baseUrl;
    private readonly string jwt;
    private readonly string cookie;
    private readonly string rawProxy;
    private readonly string userAgent;
    private readonly string acceptLanguage;
    private readonly TimeSpan timeout;

    public JarvisFsClient(
        string baseUrl,
        string jwt,
        string? cookie = null,
        string? rawProxy = null,
        string? userAgent = null,
        string? acceptLanguage = null,
        TimeSpan? timeout = null)
    {
        var normalized = NormalizeBaseUrl(baseUrl)
            ?? throw new ArgumentException("baseUrl 必须是有效的 https:// 地址（禁用明文 http://）", nameof(baseUrl));
        this.baseUrl = normalized;
        this.jwt = (jwt ?? "").Trim();
        this.cookie = (cookie ?? "").Trim();
        this.rawProxy = (rawProxy ?? "").Trim();
        this.userAgent = string.IsNullOrWhiteSpace(userAgent) ? DefaultUserAgent : userAgent.Trim();
        this.acceptLanguage = string.IsNullOrWhiteSpace(acceptLanguage) ? "zh-CN,zh;q=0.9,en;q=0.8" : acceptLanguage.Trim();
        this.timeout = timeout ?? TimeSpan.FromMinutes(10);
    }

    public string BaseUrl => baseUrl;

    // ------------------- 路径、文件名与 URL 校验 ------------------- //

    public static string SanitizeFilename(string? rawName)
    {
        var s = (rawName ?? "").Trim();
        var slash = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        if (slash >= 0) s = s[(slash + 1)..];
        if (string.IsNullOrEmpty(s)) return "upload";

        var dot = s.LastIndexOf('.');
        var rawBase = dot > 0 ? s[..dot] : s;
        var rawExt = dot > 0 ? s[dot..] : "";

        var cleanBase = UnsafeBaseChars.Replace(rawBase, "_").Trim('.');
        if (string.IsNullOrEmpty(cleanBase) || cleanBase.Replace("_", "").Length == 0)
            cleanBase = "upload";
        if (cleanBase.Length > 64) cleanBase = cleanBase[..64];

        var cleanExt = "";
        if (!string.IsNullOrEmpty(rawExt))
        {
            var filtered = UnsafeExtChars.Replace(rawExt, "");
            if (filtered.StartsWith('.') && filtered.Length > 1 && !filtered.Contains("..", StringComparison.Ordinal))
            {
                cleanExt = filtered.Length > 16 ? filtered[..16] : filtered;
            }
        }
        return cleanBase + cleanExt;
    }

    /// <summary>允许中文等 Unicode 重命名，严格拒绝路径分隔符、.. 路径穿越、控制字符与非法名称。</summary>
    public static string SanitizeRenameFilename(string? rawName)
    {
        if (rawName == null) return "";
        var trimmed = rawName.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\')) return "";
        var s = ControlChars.Replace(trimmed, "");
        if (s.Length == 0 || s == "." || s == ".." || s.Contains("..", StringComparison.Ordinal))
            return "";
        if (s.Length > 160) s = s[..160];
        return s;
    }

    public static string MakeUploadPath(string? fileName, string prefix = UploadPathPrefix)
    {
        var clean = SanitizeFilename(fileName);
        var dot = clean.LastIndexOf('.');
        var baseName = dot > 0 ? clean[..dot] : clean;
        var ext = dot > 0 ? clean[dot..] : "";
        var seq = Interlocked.Increment(ref seqCounter) - 1;
        var rand = RandomNumberGenerator.GetInt32(256);
        var pfx = string.IsNullOrEmpty(prefix) ? UploadPathPrefix : (prefix.EndsWith('/') ? prefix : prefix + "/");
        return $"{pfx}{baseName}_{seq}_{rand:x2}{ext}";
    }

    public static string QuotePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var trimmed = path.TrimStart('/');
        var parts = trimmed.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = Uri.EscapeDataString(parts[i]);
        }
        return string.Join('/', parts);
    }

    /// <summary>判断是否为 Web 站点主机（muse.ai / meta.ai 等），不能误作为 Jarvis FS 网关。</summary>
    public static bool IsDisallowedFsBaseHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0) return true;
        return h == "muse.ai" || h.EndsWith(".muse.ai", StringComparison.Ordinal)
            || h == "meta.ai" || h.EndsWith(".meta.ai", StringComparison.Ordinal);
    }

    public static bool IsValidFsBaseUrl(string? url)
    {
        var norm = NormalizeBaseUrl(url);
        if (norm == null) return false;
        if (!Uri.TryCreate(norm, UriKind.Absolute, out var uri)) return false;
        return !IsDisallowedFsBaseHost(uri.Host);
    }

    public static string? NormalizeBaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return JarvisHttpBaseUrl(s);
        if (!s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u)) return null;
        if (string.IsNullOrWhiteSpace(u.Host)) return null;
        var authority = u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}";
        var path = u.AbsolutePath ?? "/";
        if (!path.EndsWith('/')) path += "/";
        return $"https://{authority}{path}";
    }

    /// <summary>从 wss:// 网关地址或 https:// 基址推导 Jarvis HTTP Base URL（仅允许 TLS，禁用明文）。</summary>
    public static string? JarvisHttpBaseUrl(string? gatewayUrl)
    {
        if (string.IsNullOrWhiteSpace(gatewayUrl)) return null;
        var s = gatewayUrl.Trim();
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return NormalizeBaseUrl(s);
        if (!s.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return null;

        var httpCandidate = "https://" + s[6..];
        if (!Uri.TryCreate(httpCandidate, UriKind.Absolute, out var u)) return null;
        if (string.IsNullOrWhiteSpace(u.Host)) return null;

        var path = u.AbsolutePath ?? "";
        var hasGateway = path.Contains("/gateway", StringComparison.Ordinal);
        var hasWsSuffix = path.EndsWith("/ws", StringComparison.Ordinal) || path == "/ws";
        var hasNoise = path.StartsWith("/v1/noise", StringComparison.Ordinal);

        if (hasNoise)
        {
            path = "/";
        }
        else if (hasGateway)
        {
            var idx = path.IndexOf("/gateway", StringComparison.Ordinal);
            path = path.Remove(idx, "/gateway".Length);
            if (path.EndsWith("/ws", StringComparison.Ordinal))
                path = path[..^3];
        }
        else if (hasWsSuffix)
        {
            path = path[..^3];
        }
        else
        {
            return null;
        }

        if (string.IsNullOrEmpty(path)) path = "/";
        if (!path.EndsWith('/')) path += "/";
        var authority = u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}";
        return $"https://{authority}{path}";
    }

    public static WriteResult ParseUploadResponse(int statusCode, string? responseBody, string? fallbackPath)
    {
        JsonDocument? doc = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
                doc = JsonDocument.Parse(responseBody);
        }
        catch
        {
            doc = null;
        }

        using (doc)
        {
            if (statusCode >= 200 && statusCode < 300 && doc != null && doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = doc.RootElement;
                var hasOk = root.TryGetProperty("ok", out var okEl);
                var okTrue = !hasOk || (okEl.ValueKind == JsonValueKind.True);
                var path = root.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String
                    ? pathEl.GetString()
                    : null;
                var bytesWritten = root.TryGetProperty("bytes_written", out var bwEl) && bwEl.TryGetInt64(out var bw)
                    ? bw : 0L;

                if (okTrue && (!string.IsNullOrEmpty(path) || (hasOk && !string.IsNullOrEmpty(fallbackPath))))
                {
                    return new WriteResult(true, string.IsNullOrEmpty(path) ? fallbackPath : path, bytesWritten, null, null, statusCode);
                }

                string? errMsg = null;
                if (root.TryGetProperty("error", out var errEl))
                {
                    if (errEl.ValueKind == JsonValueKind.Object && errEl.TryGetProperty("message", out var msgEl))
                        errMsg = msgEl.GetString();
                    else if (errEl.ValueKind == JsonValueKind.String)
                        errMsg = errEl.GetString();
                }
                var code = !okTrue ? "ok_false" : "missing_path";
                var msg = $"Jarvis /fs/upload failed: HTTP {statusCode}" + (string.IsNullOrEmpty(errMsg) ? "" : $" - {errMsg}");
                return new WriteResult(false, null, 0, msg, code, statusCode);
            }

            if (statusCode < 200 || statusCode >= 300)
                return new WriteResult(false, null, 0, $"Jarvis /fs/upload failed: HTTP {statusCode}", "http_status", statusCode);

            return new WriteResult(false, null, 0, $"Jarvis /fs/upload undecodable response (HTTP {statusCode})", "undecodable_response", statusCode);
        }
    }

    public static string BuildChatStreamFrame(
        string? text,
        IReadOnlyList<AttachmentResult>? attachments,
        string? requestId = null,
        string? sessionId = null,
        string? acceptLanguage = null)
    {
        var items = new List<object>();
        if (attachments != null)
        {
            foreach (var a in attachments)
            {
                var item = new Dictionary<string, object?>
                {
                    ["type"] = "file_ref",
                    ["path"] = a.UploadedPath,
                };
                if (!string.IsNullOrEmpty(a.MimeType)) item["mime_type"] = a.MimeType;
                if (!string.IsNullOrEmpty(a.FileName)) item["filename"] = a.FileName;
                items.Add(item);
            }
        }
        var msg = text ?? "";
        if (!string.IsNullOrEmpty(msg))
        {
            items.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = msg });
        }

        var paramsObj = new Dictionary<string, object?> { ["message"] = msg };
        if (!string.IsNullOrEmpty(sessionId))
        {
            paramsObj["metadata"] = new Dictionary<string, object?> { ["mobile_app_session_id"] = sessionId };
        }
        if (items.Count > 0) paramsObj["items"] = items;

        var lang = string.IsNullOrWhiteSpace(acceptLanguage) ? "zh-CN" : acceptLanguage.Trim();
        var env = new Dictionary<string, object?>
        {
            ["type"] = "req",
            ["id"] = string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString() : requestId,
            ["method"] = "chat.stream",
            ["accept_language"] = lang,
            ["params"] = paramsObj,
        };
        return JsonSerializer.Serialize(env, new JsonSerializerOptions { WriteIndented = true });
    }

    // ------------------- 网络操作（全部 Fail-Closed 经由账号代理） ------------------- //

    private void ApplyAuthHeaders(HttpRequestMessage req, string? requestId = null)
    {
        if (!string.IsNullOrEmpty(jwt))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        if (!string.IsNullOrEmpty(cookie))
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        req.Headers.TryAddWithoutValidation("Accept-Language", acceptLanguage);
        if (!string.IsNullOrWhiteSpace(requestId))
            req.Headers.TryAddWithoutValidation("x-request-id", requestId);
    }

    public async Task<ListResult> ListDirectoryAsync(string? path, IReadOnlyList<string>? extensions = null, CancellationToken ct = default)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(path) ? UploadPathPrefix : path.Trim();
        await using var lease = await ProxyTransportLease.AcquireAsync(rawProxy, ct).ConfigureAwait(false);
        using var http = lease.CreateHttpClient(timeout);

        var payload = new Dictionary<string, object?> { ["path"] = normalizedPath };
        if (extensions is { Count: > 0 })
            payload["extensions"] = extensions;

        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "fs/list")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        ApplyAuthHeaders(req);

        try
        {
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new ListResult(false, normalizedPath, new List<FsEntry>(), $"fs/list failed: HTTP {(int)resp.StatusCode}");
            return ParseListResponse(body, normalizedPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ListResult(false, normalizedPath, new List<FsEntry>(), "fs/list transport failed: " + ex.Message);
        }
    }

    public static ListResult ParseListResponse(string body, string normalizedPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind != JsonValueKind.Null)
                return new ListResult(false, normalizedPath, new List<FsEntry>(), "fs/list error: " + errEl.ToString());

            var entries = new List<FsEntry>();
            if (root.TryGetProperty("entries", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var basePrefix = normalizedPath.EndsWith('/') ? normalizedPath : normalizedPath + "/";
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var name = el.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? "") : "";
                    var entryPath = el.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String ? (pEl.GetString() ?? "") : "";
                    if (string.IsNullOrEmpty(entryPath) && !string.IsNullOrEmpty(name))
                        entryPath = basePrefix + name;
                    if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(entryPath))
                    {
                        var slash = entryPath.LastIndexOf('/');
                        name = slash >= 0 ? entryPath[(slash + 1)..] : entryPath;
                    }
                    var isDir = (el.TryGetProperty("is_dir", out var dEl) && dEl.ValueKind == JsonValueKind.True)
                        || (el.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
                            && (string.Equals(tEl.GetString(), "dir", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tEl.GetString(), "directory", StringComparison.OrdinalIgnoreCase)));
                    long size = 0;
                    if (el.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var sv)) size = sv;
                    else if (el.TryGetProperty("bytes", out var bEl) && bEl.TryGetInt64(out var bv)) size = bv;
                    entries.Add(new FsEntry(name, entryPath, isDir, size, el.GetRawText()));
                }
            }
            return new ListResult(true, normalizedPath, entries, null);
        }
        catch (Exception ex)
        {
            return new ListResult(false, normalizedPath, new List<FsEntry>(), "fs/list parse failed: " + ex.Message);
        }
    }

    public async Task<WriteResult> UploadFileAsync(
        string localFilePath,
        string? targetRelativePath,
        bool overwrite = true,
        bool optimisticForSend = false,
        string? requestId = null,
        ProgressCallback? progressCallback = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return new WriteResult(false, null, 0, "Empty or missing file", "empty_or_missing_file", 0);
        var info = new FileInfo(localFilePath);
        if (info.Length <= 0)
            return new WriteResult(false, null, 0, "Empty or missing file", "empty_or_missing_file", 0);

        var relPath = string.IsNullOrWhiteSpace(targetRelativePath)
            ? MakeUploadPath(info.Name)
            : targetRelativePath.Trim();
        var slash = relPath.LastIndexOf('/');
        var partFilename = slash >= 0 ? relPath[(slash + 1)..] : relPath;
        if (string.IsNullOrWhiteSpace(partFilename)) partFilename = SanitizeFilename(info.Name);

        var extraTimeout = TimeSpan.FromSeconds(Math.Max(60, 60 + info.Length / (256.0 * 1024.0)));
        var effTimeout = extraTimeout > timeout ? extraTimeout : timeout;

        await using var lease = await ProxyTransportLease.AcquireAsync(rawProxy, ct).ConfigureAwait(false);
        using var http = lease.CreateHttpClient(effTimeout);

        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(relPath, Encoding.UTF8), "path");
            form.Add(new StringContent("true", Encoding.UTF8), "create_parent");
            form.Add(new StringContent(overwrite ? "true" : "false", Encoding.UTF8), "overwrite");
            if (optimisticForSend)
                form.Add(new StringContent("true", Encoding.UTF8), "optimistic_upload_for_send");

            await using var fs = new FileStream(
                localFilePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, CopyBuffer, useAsync: true);
            var streamContent = new ProgressStreamContent(fs, info.Length, progressCallback, ct);
            streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(streamContent, "file", partFilename);

            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "fs/upload") { Content = form };
            ApplyAuthHeaders(req, requestId);

            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseUploadResponse((int)resp.StatusCode, body, relPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WriteResult(false, null, 0, ex.Message, "transport", 0);
        }
    }

    public async Task<bool> DownloadToStreamAsync(
        string remotePath,
        Stream destination,
        ProgressCallback? progressCallback = null,
        CancellationToken ct = default)
    {
        await using var lease = await ProxyTransportLease.AcquireAsync(rawProxy, ct).ConfigureAwait(false);
        using var http = lease.CreateHttpClient(timeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "fs/raw/" + QuotePath(remotePath));
        ApplyAuthHeaders(req);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return false;

        var total = resp.Content.Headers.ContentLength ?? -1L;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buf = new byte[CopyBuffer];
        long received = 0;
        while (true)
        {
            var n = await src.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            await destination.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            received += n;
            progressCallback?.Invoke(received, total);
        }
        await destination.FlushAsync(ct).ConfigureAwait(false);
        if (received == 0) progressCallback?.Invoke(0, Math.Max(0, total));
        return true;
    }

    public async Task<WriteResult> RenameAsync(string source, string destination, bool createParent = false, CancellationToken ct = default)
    {
        await using var lease = await ProxyTransportLease.AcquireAsync(rawProxy, ct).ConfigureAwait(false);
        using var http = lease.CreateHttpClient(timeout);
        var payload = new { source, destination, create_parent = createParent };
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "fs/rename")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        ApplyAuthHeaders(req);
        try
        {
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                return new WriteResult(true, destination, 0, null, null, (int)resp.StatusCode);
            return new WriteResult(false, null, 0, $"fs/rename failed: HTTP {(int)resp.StatusCode}", "http_status", (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WriteResult(false, null, 0, ex.Message, "transport", 0);
        }
    }

    public async Task<WriteResult> DeleteFileAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        await using var lease = await ProxyTransportLease.AcquireAsync(rawProxy, ct).ConfigureAwait(false);
        using var http = lease.CreateHttpClient(timeout);
        var payload = new { path, recursive };
        using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "fs/delete")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        ApplyAuthHeaders(req);
        try
        {
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                return new WriteResult(true, path, 0, null, null, (int)resp.StatusCode);
            return new WriteResult(false, null, 0, $"fs/delete failed: HTTP {(int)resp.StatusCode}", "http_status", (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WriteResult(false, null, 0, ex.Message, "transport", 0);
        }
    }

    private sealed class ProgressStreamContent : HttpContent
    {
        private readonly Stream source;
        private readonly long totalBytes;
        private readonly ProgressCallback? callback;
        private readonly CancellationToken ct;

        public ProgressStreamContent(Stream source, long totalBytes, ProgressCallback? callback, CancellationToken ct)
        {
            this.source = source;
            this.totalBytes = totalBytes;
            this.callback = callback;
            this.ct = ct;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var buf = new byte[CopyBuffer];
            long sent = 0;
            while (true)
            {
                var n = await source.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                if (n <= 0) break;
                await stream.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                sent += n;
                callback?.Invoke(sent, totalBytes);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = totalBytes;
            return totalBytes >= 0;
        }
    }
}
