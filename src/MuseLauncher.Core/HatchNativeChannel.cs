using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>
/// 原生 Noise 第二通道池化管理（与 Android HatchNativeChannel.java 并发模型完全一致）：
/// - 按 (edgeHost, vmId, proxy, tokenHash) 分桶复用短连接（空闲 90s 清理，最多 4 条）；
/// - 忙连接（refs > 1）豁免空闲 TTL 判定，彻底杜绝自旋死循环；
/// - 引入 retired 标记并在 decrement 后复查，杜绝并发借出时孤儿 WebSocket 泄漏；
/// - 支持 /fs/list、/fs/upload（带 /fs/write 512KiB 自动回退）、流式 /fs/raw 下载、/fs/rename、/fs/delete。
/// </summary>
public sealed class HatchNativeChannel
{
    public const long PoolIdleTtlMs = 90_000L;
    private const int PoolMaxEntries = 4;

    private static readonly ConcurrentDictionary<string, byte> MultipartUnsupported = new(StringComparer.Ordinal);
    internal static readonly ConcurrentDictionary<string, PooledConn> ConnPool = new(StringComparer.Ordinal);

    internal sealed class PooledConn
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly NativeNoiseClient Client;
        public int InUse;
        public volatile bool Retired;
        public long LastUsedAt;

        public PooledConn(NativeNoiseClient client)
        {
            Client = client;
            LastUsedAt = Environment.TickCount64;
        }
    }

    private readonly string vmHost;
    private readonly string vmId;
    private readonly string notaryToken;
    private readonly string jwt;
    private readonly string userAgent;
    private readonly string rawProxy;
    private readonly string acceptLanguage;
    private readonly string edgeHost;

    public HatchNativeChannel(
        string? edgeBaseUrl,
        string? vmHost,
        string? jwt,
        string? userAgent,
        string? vmId = null,
        string? notaryToken = null,
        string? rawProxy = null,
        string? acceptLanguage = null)
    {
        var baseUrl = string.IsNullOrWhiteSpace(edgeBaseUrl) ? "https://hatch.metaaivm.com/" : edgeBaseUrl.Trim();
        this.vmHost = (vmHost ?? "").Trim().ToLowerInvariant();
        var vid = (vmId ?? "").Trim();
        if (vid.Length == 0 && this.vmHost.Length > 0)
        {
            var dot = this.vmHost.IndexOf('.');
            if (dot > 0) vid = this.vmHost[..dot];
        }
        this.vmId = vid;
        this.notaryToken = (notaryToken ?? "").Trim();
        this.jwt = (jwt ?? "").Trim();
        this.userAgent = string.IsNullOrWhiteSpace(userAgent) ? JarvisFsClient.DefaultUserAgent : userAgent.Trim();
        this.rawProxy = (rawProxy ?? "").Trim();
        this.acceptLanguage = (acceptLanguage ?? "").Trim();

        var eh = "hatch.metaaivm.com";
        try
        {
            var norm = baseUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)
                ? "https://" + baseUrl[6..] : baseUrl;
            if (Uri.TryCreate(norm, UriKind.Absolute, out var u) && !string.IsNullOrWhiteSpace(u.Host))
                eh = u.Host.ToLowerInvariant();
        }
        catch { }
        this.edgeHost = eh;
    }

    public bool IsConfigured => vmId.Length > 0 && jwt.Length > 0;
    public string EdgeHost => edgeHost;
    public string VmHost => vmHost;

    public static void EvictIdleConnectionsAsync(bool forceAll)
    {
        _ = Task.Run(() => EvictIdleConnections(forceAll));
    }

    public static void EvictIdleConnections(bool forceAll)
    {
        var now = Environment.TickCount64;
        foreach (var kv in ConnPool.ToArray())
        {
            var pc = kv.Value;
            if (!forceAll && Volatile.Read(ref pc.InUse) > 0)
                continue;
            if (forceAll || !pc.Client.IsConnected || (now - Volatile.Read(ref pc.LastUsedAt)) >= PoolIdleTtlMs)
            {
                if (ConnPool.TryRemove(new KeyValuePair<string, PooledConn>(kv.Key, pc)))
                {
                    pc.Retired = true;
                    if (forceAll || Volatile.Read(ref pc.InUse) == 0)
                        pc.Client.Close();
                }
            }
        }
    }

    public static string ComputePoolKey(string? edgeHost, string? vmId, string? rawProxy, string? jwt, string? notaryToken)
    {
        var material = (rawProxy ?? "") + "|" + (jwt ?? "") + "|" + (notaryToken ?? "");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        var hex = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        return $"{edgeHost ?? ""}|{vmId ?? ""}|{hex}";
    }

    internal PooledConn AcquirePooled()
    {
        EvictIdleConnections(false);
        var key = ComputePoolKey(edgeHost, vmId, rawProxy, jwt, notaryToken);
        while (true)
        {
            if (ConnPool.TryGetValue(key, out var existing))
            {
                var refs = Interlocked.Increment(ref existing.InUse);
                var stillInPool = !existing.Retired && ConnPool.TryGetValue(key, out var cur) && ReferenceEquals(cur, existing);
                var usable = stillInPool && (refs > 1
                    || (existing.Client.IsConnected && (Environment.TickCount64 - Volatile.Read(ref existing.LastUsedAt)) < PoolIdleTtlMs));
                if (usable)
                {
                    Volatile.Write(ref existing.LastUsedAt, Environment.TickCount64);
                    return existing;
                }
                var rem = Interlocked.Decrement(ref existing.InUse);
                if (stillInPool && rem == 0)
                {
                    if (ConnPool.TryRemove(new KeyValuePair<string, PooledConn>(key, existing)))
                    {
                        existing.Retired = true;
                        if (Volatile.Read(ref existing.InUse) == 0) existing.Client.Close();
                    }
                }
                else if (existing.Retired && rem <= 0)
                {
                    existing.Client.Close();
                }
            }

            if (ConnPool.Count >= PoolMaxEntries)
            {
                string? oldestKey = null;
                PooledConn? oldestPc = null;
                var oldestTs = long.MaxValue;
                foreach (var kv in ConnPool)
                {
                    if (Volatile.Read(ref kv.Value.InUse) > 0) continue;
                    var ts = Volatile.Read(ref kv.Value.LastUsedAt);
                    if (ts < oldestTs)
                    {
                        oldestTs = ts;
                        oldestKey = kv.Key;
                        oldestPc = kv.Value;
                    }
                }
                if (oldestKey != null && oldestPc != null
                    && ConnPool.TryRemove(new KeyValuePair<string, PooledConn>(oldestKey, oldestPc)))
                {
                    oldestPc.Retired = true;
                    if (Volatile.Read(ref oldestPc.InUse) == 0) oldestPc.Client.Close();
                }
            }

            var fresh = new PooledConn(new NativeNoiseClient(
                EdgeBaseHost(), vmId, jwt, notaryToken, userAgent, rawProxy, acceptLanguage));
            Interlocked.Increment(ref fresh.InUse);
            if (ConnPool.TryAdd(key, fresh))
                return fresh;
            Interlocked.Decrement(ref fresh.InUse);
        }
    }

    internal void ReleasePooled(PooledConn? pc, bool drop)
    {
        if (pc == null) return;
        Volatile.Write(ref pc.LastUsedAt, Environment.TickCount64);
        var shouldRetire = drop || pc.Retired || !pc.Client.IsConnected;
        if (shouldRetire)
        {
            pc.Retired = true;
            var key = ComputePoolKey(edgeHost, vmId, rawProxy, jwt, notaryToken);
            ConnPool.TryRemove(new KeyValuePair<string, PooledConn>(key, pc));
        }
        var rem = Interlocked.Decrement(ref pc.InUse);
        if ((shouldRetire || pc.Retired) && rem <= 0)
        {
            pc.Client.Close();
        }
    }

    public async Task<JarvisFsClient.ListResult> ListDirectoryAsync(
        string? path, IReadOnlyList<string>? extensions = null, CancellationToken ct = default)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(path) ? JarvisFsClient.UploadPathPrefix : path.Trim();
        var pc = AcquirePooled();
        var drop = false;
        try
        {
            await pc.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var nc = pc.Client;
                var payload = new Dictionary<string, object?> { ["path"] = normalizedPath };
                if (extensions is { Count: > 0 }) payload["extensions"] = extensions;
                var bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));

                var reused = nc.IsConnected;
                if (!reused) await nc.ConnectAsync(ct).ConfigureAwait(false);
                var resp = await nc.RequestOnOpenAsync("POST", "/fs/list", "application/json", bodyBytes, ct).ConfigureAwait(false);
                if (reused && !resp.Ok && (resp.Error != null || !nc.IsConnected))
                {
                    await nc.ConnectAsync(ct).ConfigureAwait(false);
                    resp = await nc.RequestOnOpenAsync("POST", "/fs/list", "application/json", bodyBytes, ct).ConfigureAwait(false);
                }
                if (!resp.Ok)
                {
                    return new JarvisFsClient.ListResult(false, normalizedPath, new List<JarvisFsClient.FsEntry>(),
                        $"原生 Noise /fs/list {(resp.Error ?? ("HTTP " + resp.Status))} proxy={nc.ProxyMode} {Snippet(resp.Text())}");
                }
                return JarvisFsClient.ParseListResponse(resp.Text(), normalizedPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                drop = true;
                return new JarvisFsClient.ListResult(false, normalizedPath, new List<JarvisFsClient.FsEntry>(),
                    $"原生 Noise /fs/list 失败 [proxy={pc.Client.ProxyMode}]: {ex.Message}");
            }
            finally
            {
                pc.Gate.Release();
            }
        }
        finally
        {
            ReleasePooled(pc, drop);
        }
    }

    public async Task<bool> DownloadToStreamAsync(
        string remotePath,
        Stream destination,
        long expectedSize = -1L,
        JarvisFsClient.ProgressCallback? progressCallback = null,
        CancellationToken ct = default)
    {
        var pc = AcquirePooled();
        var drop = false;
        JarvisFsClient.ProgressCallback wrapped = (recv, total) =>
        {
            Volatile.Write(ref pc.LastUsedAt, Environment.TickCount64);
            progressCallback?.Invoke(recv, total);
        };
        try
        {
            await pc.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var nc = pc.Client;
                var reused = nc.IsConnected;
                if (!reused) await nc.ConnectAsync(ct).ConfigureAwait(false);
                var apiPath = "/fs/raw/" + JarvisFsClient.QuotePath(remotePath);
                var resp = await nc.DownloadToStreamOnOpenAsync(apiPath, destination, expectedSize, wrapped, ct).ConfigureAwait(false);
                if (reused && !resp.Ok && resp.BytesTransferred == 0 && (resp.Error != null || !nc.IsConnected))
                {
                    await nc.ConnectAsync(ct).ConfigureAwait(false);
                    resp = await nc.DownloadToStreamOnOpenAsync(apiPath, destination, expectedSize, wrapped, ct).ConfigureAwait(false);
                }
                if (!resp.Ok)
                {
                    if (resp.Error != null || !nc.IsConnected) drop = true;
                    return false;
                }
                return true;
            }
            catch
            {
                drop = true;
                throw;
            }
            finally
            {
                pc.Gate.Release();
            }
        }
        finally
        {
            ReleasePooled(pc, drop);
        }
    }

    public async Task<JarvisFsClient.WriteResult> RenameAsync(
        string source, string destination, bool createParent = false, CancellationToken ct = default)
    {
        var pc = AcquirePooled();
        var drop = false;
        try
        {
            await pc.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var nc = pc.Client;
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { source, destination, create_parent = createParent }));
                var reused = nc.IsConnected;
                if (!reused) await nc.ConnectAsync(ct).ConfigureAwait(false);
                var resp = await nc.RequestOnOpenAsync("POST", "/fs/rename", "application/json", bytes, ct).ConfigureAwait(false);
                if (reused && !resp.Ok && (resp.Error != null || !nc.IsConnected))
                {
                    await nc.ConnectAsync(ct).ConfigureAwait(false);
                    resp = await nc.RequestOnOpenAsync("POST", "/fs/rename", "application/json", bytes, ct).ConfigureAwait(false);
                }
                if (resp.Ok) return new JarvisFsClient.WriteResult(true, destination, 0, null, null, resp.Status);
                return new JarvisFsClient.WriteResult(false, null, 0,
                    "原生 Noise /fs/rename 失败: " + (resp.Error ?? ("HTTP " + resp.Status)), "http_status", resp.Status);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                drop = true;
                return new JarvisFsClient.WriteResult(false, null, 0, ex.Message, "transport", 0);
            }
            finally
            {
                pc.Gate.Release();
            }
        }
        finally
        {
            ReleasePooled(pc, drop);
        }
    }

    public async Task<JarvisFsClient.WriteResult> DeleteFileAsync(
        string path, bool recursive = false, CancellationToken ct = default)
    {
        var pc = AcquirePooled();
        var drop = false;
        try
        {
            await pc.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var nc = pc.Client;
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { path, recursive }));
                var reused = nc.IsConnected;
                if (!reused) await nc.ConnectAsync(ct).ConfigureAwait(false);
                var resp = await nc.RequestOnOpenAsync("POST", "/fs/delete", "application/json", bytes, ct).ConfigureAwait(false);
                if (reused && !resp.Ok && (resp.Error != null || !nc.IsConnected))
                {
                    await nc.ConnectAsync(ct).ConfigureAwait(false);
                    resp = await nc.RequestOnOpenAsync("POST", "/fs/delete", "application/json", bytes, ct).ConfigureAwait(false);
                }
                if (resp.Ok) return new JarvisFsClient.WriteResult(true, path, 0, null, null, resp.Status);
                return new JarvisFsClient.WriteResult(false, null, 0,
                    "原生 Noise /fs/delete 失败: " + (resp.Error ?? ("HTTP " + resp.Status)), "http_status", resp.Status);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                drop = true;
                return new JarvisFsClient.WriteResult(false, null, 0, ex.Message, "transport", 0);
            }
            finally
            {
                pc.Gate.Release();
            }
        }
        finally
        {
            ReleasePooled(pc, drop);
        }
    }

    public async Task<JarvisFsClient.WriteResult> UploadFileAsync(
        string localFilePath,
        string targetPath,
        bool overwrite = true,
        bool optimisticForSend = false,
        JarvisFsClient.ProgressCallback? progressCallback = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return new JarvisFsClient.WriteResult(false, null, 0, "Empty or missing file", "empty_or_missing_file", 0);
        var info = new FileInfo(localFilePath);
        var vmKey = edgeHost + "|" + vmId;

        var pc = AcquirePooled();
        var drop = false;
        JarvisFsClient.ProgressCallback wrapped = (sent, total) =>
        {
            Volatile.Write(ref pc.LastUsedAt, Environment.TickCount64);
            progressCallback?.Invoke(sent, total);
        };
        try
        {
            await pc.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var nc = pc.Client;
                if (!nc.IsConnected) await nc.ConnectAsync(ct).ConfigureAwait(false);
                var tryMultipart = !MultipartUnsupported.ContainsKey(vmKey) && info.Length > 0;
                if (tryMultipart)
                {
                    var resp = await nc.UploadMultipartOnOpenAsync(
                        "/fs/upload", targetPath, localFilePath, overwrite, optimisticForSend, wrapped, ct).ConfigureAwait(false);
                    if (resp.Ok)
                    {
                        var wr = JarvisFsClient.ParseUploadResponse(resp.Status, resp.Text(), targetPath);
                        if (wr.Ok) return wr;
                    }
                    var routeUnsupported = resp.Status is 404 or 405 or 415 or 501;
                    var shouldFallback = routeUnsupported || resp.Status == 400 || resp.StreamReset;
                    if (routeUnsupported && MultipartUnsupported.Count < 64)
                        MultipartUnsupported[vmKey] = 1;
                    if (!shouldFallback)
                    {
                        if (resp.Error != null)
                        {
                            return new JarvisFsClient.WriteResult(false, null, 0,
                                $"原生 Noise /fs/upload 失败: {resp.Error} proxy={nc.ProxyMode}", "transport", 0);
                        }
                        var wr = JarvisFsClient.ParseUploadResponse(resp.Status, resp.Text(), targetPath);
                        return new JarvisFsClient.WriteResult(false, null, 0,
                            wr.Message + " body=" + Snippet(resp.Text()), wr.Code, resp.Status);
                    }
                    if (!nc.IsConnected) await nc.ConnectAsync(ct).ConfigureAwait(false);
                }

                var writeResp = await nc.UploadViaFsWriteOnOpenAsync(targetPath, localFilePath, overwrite, wrapped, ct).ConfigureAwait(false);
                if (writeResp.Error != null)
                {
                    return new JarvisFsClient.WriteResult(false, null, 0,
                        $"原生 Noise /fs/write 失败: {writeResp.Error} proxy={nc.ProxyMode}", "transport", 0);
                }
                if (writeResp.Ok)
                    return new JarvisFsClient.WriteResult(true, targetPath, info.Length, null, null, writeResp.Status);
                var fwr = JarvisFsClient.ParseUploadResponse(writeResp.Status, writeResp.Text(), targetPath);
                return new JarvisFsClient.WriteResult(false, null, 0,
                    $"原生 Noise /fs/write HTTP {writeResp.Status} body={Snippet(writeResp.Text())}", fwr.Code, writeResp.Status);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                drop = true;
                return new JarvisFsClient.WriteResult(false, null, 0,
                    $"原生 Noise 上传失败 [proxy={pc.Client.ProxyMode}]: {ex.Message}", "transport", 0);
            }
            finally
            {
                pc.Gate.Release();
            }
        }
        finally
        {
            ReleasePooled(pc, drop);
        }
    }

    private string EdgeBaseHost() => edgeHost.StartsWith("http", StringComparison.OrdinalIgnoreCase)
        ? edgeHost : ("https://" + edgeHost + "/");

    private static string Snippet(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
        return s.Length > 120 ? s[..120] : s;
    }
}
