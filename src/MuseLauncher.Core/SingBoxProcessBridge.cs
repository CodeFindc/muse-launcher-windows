using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace MuseLauncher.Core;

/// <summary>
/// 每账号独立的 sing-box 无 VPN 本地回环桥接进程（仅监听 127.0.0.1:&lt;随机空闲端口&gt; mixed，不开系统 VPN/TUN）。
/// 多账号可同时运行各自独立的 sing-box 进程并走不同出口节点，退出或销毁时自动清理子进程与临时配置。
/// </summary>
public sealed class SingBoxProcessBridge : IAsyncDisposable, IDisposable
{
    public const string RecommendedVersion = "1.14.9";
    public const string OfficialArchiveUrl =
        "https://github.com/SagerNet/sing-box/releases/download/v1.14.9/sing-box-1.14.9-windows-amd64.zip";
    /// <summary>GitHub Releases 官方 SagerNet/sing-box v1.14.9 windows-amd64.zip SHA-256 校验值。</summary>
    public const string OfficialArchiveSha256 =
        "51fe912f6b357aca1863a747e9e521603c922fdc1557eecbef5f1271186c76f1";
    private const long MaxArchiveBytes = 128L * 1024 * 1024;
    private const long MaxKernelBytes = 128L * 1024 * 1024;

    private static readonly ConcurrentDictionary<int, Process> LiveProcesses = new();
    private readonly Process? process;
    private readonly string configPath;
    private readonly long nativeHandle;
    private int disposed;

    public static string ManagedKernelDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MuseLauncher");

    public static string ManagedKernelPath => Path.Combine(ManagedKernelDirectory, "sing-box.exe");

    public static string RuntimeConfigDirectory => Path.Combine(ManagedKernelDirectory, "singbox");

    static SingBoxProcessBridge()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllLiveProcesses();
    }

    public Uri Address { get; }
    public int Port { get; }
    public bool IsInProcess => nativeHandle > 0;

    private SingBoxProcessBridge(Process process, string configPath, int port)
    {
        this.process = process;
        this.configPath = configPath;
        Port = port;
        Address = new Uri($"http://127.0.0.1:{port}/", UriKind.Absolute);
    }

    private SingBoxProcessBridge(long nativeHandle, int port)
    {
        this.nativeHandle = nativeHandle;
        configPath = "";
        Port = port;
        Address = new Uri($"http://127.0.0.1:{port}/", UriKind.Absolute);
    }

    public static string? FindExecutable()
    {
        var candidates = new[]
        {
            ManagedKernelPath,
            Path.Combine(AppContext.BaseDirectory, "sing-box.exe"),
            Path.Combine(AppContext.BaseDirectory, "bin", "sing-box.exe"),
        };
        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "sing-box.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    public static bool IsKernelAvailable() => MuseBoxNativeBridge.IsAvailable || FindExecutable() != null;

    /// <summary>
    /// 按需从官方 GitHub Releases 下载 sing-box.exe 并做强制 SHA-256 校验，原子落盘至 %LocalAppData%\MuseLauncher\sing-box.exe。
    /// 若提供了 HTTP/HTTPS/SOCKS5 代理则优先经代理下载，不可用时回退直连。
    /// </summary>
    public static async Task<string> DownloadAndInstallOfficialKernelAsync(
        string? rawProxy = null,
        IProgress<(long Downloaded, long Total)>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(RuntimeConfigDirectory);
        var tempZip = Path.Combine(RuntimeConfigDirectory, $"dl_{Guid.NewGuid():N}.zip");
        try
        {
            var downloaded = false;
            var trimmedProxy = (rawProxy ?? "").Trim();
            if (trimmedProxy.Length > 0 && !ProxyUriParser.IsBridgeProtocol(trimmedProxy))
            {
                try
                {
                    await using var lease = await ProxyTransportLease.AcquireAsync(trimmedProxy, ct).ConfigureAwait(false);
                    using var http = lease.CreateHttpClient(TimeSpan.FromMinutes(5));
                    await DownloadArchiveFileAsync(http, OfficialArchiveUrl, tempZip, progress, ct).ConfigureAwait(false);
                    downloaded = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    DeleteFileSafe(tempZip);
                }
            }

            if (!downloaded)
            {
                using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
                await DownloadArchiveFileAsync(http, OfficialArchiveUrl, tempZip, progress, ct).ConfigureAwait(false);
            }

            await using var fs = new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await InstallFromArchiveAsync(fs, OfficialArchiveSha256, ManagedKernelPath, ct).ConfigureAwait(false);
        }
        finally
        {
            DeleteFileSafe(tempZip);
        }
    }

    /// <summary>
    /// 校验官方 ZIP 压缩包 SHA-256 并安全提取 sing-box.exe（防 Zip-Slip、校验 PE MZ 头、原子替换目标文件）。
    /// </summary>
    public static async Task<string> InstallFromArchiveAsync(
        Stream zipStream,
        string expectedSha256Hex,
        string destinationExePath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        if (string.IsNullOrWhiteSpace(expectedSha256Hex))
            throw new ArgumentException("必须提供 SHA-256 校验值", nameof(expectedSha256Hex));
        if (string.IsNullOrWhiteSpace(destinationExePath))
            throw new ArgumentException("目标路径无效", nameof(destinationExePath));

        var destFull = Path.GetFullPath(destinationExePath);
        var destDir = Path.GetDirectoryName(destFull)
            ?? throw new InvalidOperationException("目标目录无效");
        Directory.CreateDirectory(destDir);

        var stagedZip = Path.Combine(destDir, $".singbox_pkg_{Guid.NewGuid():N}.tmp");
        var stagedExe = Path.Combine(destDir, $".singbox_exe_{Guid.NewGuid():N}.tmp");
        try
        {
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var outZip = new FileStream(stagedZip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buf = new byte[65536];
                long total = 0;
                while (true)
                {
                    var n = await zipStream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    total += n;
                    if (total > MaxArchiveBytes)
                        throw new InvalidDataException("sing-box 安装包体积超出安全上限");
                    hasher.AppendData(buf, 0, n);
                    await outZip.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                var actualHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                var expectedNorm = expectedSha256Hex.Trim().ToLowerInvariant();
                if (!string.Equals(actualHex, expectedNorm, StringComparison.Ordinal))
                {
                    var expPrefix = expectedNorm[..Math.Min(12, expectedNorm.Length)];
                    var actPrefix = actualHex[..Math.Min(12, actualHex.Length)];
                    throw new InvalidDataException($"sing-box 安装包 SHA-256 校验不匹配（期望 {expPrefix}…，实际 {actPrefix}…）");
                }
            }

            using (var archive = ZipFile.OpenRead(stagedZip))
            {
                var entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), "sing-box.exe", StringComparison.OrdinalIgnoreCase)
                    && !e.FullName.EndsWith('/')
                    && !e.FullName.EndsWith('\\'))
                    ?? throw new InvalidDataException("压缩包中未找到 sing-box.exe");

                if (entry.Length <= 0 || entry.Length > MaxKernelBytes)
                    throw new InvalidDataException("sing-box.exe 体积异常");

                await using var entryStream = entry.Open();
                await using var outExe = new FileStream(stagedExe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                var buf = new byte[65536];
                long copied = 0;
                var checkedMagic = false;
                while (true)
                {
                    var n = await entryStream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    if (!checkedMagic)
                    {
                        if (n < 2 || buf[0] != (byte)'M' || buf[1] != (byte)'Z')
                            throw new InvalidDataException("提取的文件不是有效的 Windows PE 可执行文件");
                        checkedMagic = true;
                    }
                    copied += n;
                    if (copied > MaxKernelBytes)
                        throw new InvalidDataException("sing-box.exe 解压体积超出安全上限");
                    await outExe.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                }
                if (!checkedMagic)
                    throw new InvalidDataException("sing-box.exe 为空文件");
            }

            ReplaceExecutableSafely(stagedExe, destFull);
            return destFull;
        }
        finally
        {
            DeleteFileSafe(stagedZip);
            DeleteFileSafe(stagedExe);
        }
    }

    /// <summary>手动导入本地 sing-box.exe 至托管目录（校验 PE MZ 头后原子复制）。</summary>
    public static string ImportLocalKernel(string sourceExePath)
    {
        if (string.IsNullOrWhiteSpace(sourceExePath) || !File.Exists(sourceExePath))
            throw new FileNotFoundException("未找到指定的 sing-box.exe 文件", sourceExePath);
        var info = new FileInfo(sourceExePath);
        if (info.Length <= 64 || info.Length > MaxKernelBytes)
            throw new InvalidDataException("sing-box.exe 体积异常");
        Span<byte> magic = stackalloc byte[2];
        using (var probe = File.OpenRead(sourceExePath))
        {
            if (probe.Read(magic) < 2 || magic[0] != (byte)'M' || magic[1] != (byte)'Z')
                throw new InvalidDataException("所选文件不是有效的 Windows 可执行文件");
        }
        Directory.CreateDirectory(ManagedKernelDirectory);
        var dest = ManagedKernelPath;
        if (string.Equals(Path.GetFullPath(sourceExePath), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            return dest;
        var tmp = dest + ".import-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(sourceExePath, tmp, overwrite: true);
            ReplaceExecutableSafely(tmp, dest);
            return dest;
        }
        finally
        {
            DeleteFileSafe(tmp);
        }
    }

    private static async Task DownloadArchiveFileAsync(
        HttpClient http,
        string url,
        string destinationZip,
        IProgress<(long Downloaded, long Total)>? progress,
        CancellationToken ct)
    {
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MuseLauncher/1.3");
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1L;
        if (total > MaxArchiveBytes)
            throw new InvalidDataException("远端安装包体积超出限制");

        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destinationZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        var buf = new byte[65536];
        long downloaded = 0;
        long lastReport = 0;
        while (true)
        {
            var n = await src.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            downloaded += n;
            if (downloaded > MaxArchiveBytes)
                throw new InvalidDataException("下载体积超出安全上限");
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            var now = Environment.TickCount64;
            if (progress != null && (now - lastReport >= 120 || (total > 0 && downloaded == total)))
            {
                lastReport = now;
                progress.Report((downloaded, total));
            }
        }
    }

    public static async Task<SingBoxProcessBridge> StartAsync(string proxyUri, CancellationToken ct = default)
    {
        SweepLeftoverBackupFiles(ManagedKernelPath);
        var port = AllocateFreePort();
        var configJson = SingBoxConfigBuilder.BuildJson(proxyUri, port);

        // 优先使用进程内自编译 muse_box.dll（零子进程、零临时配置文件、与 Android libbox 同构）
        if (MuseBoxNativeBridge.IsAvailable)
        {
            long handle = 0;
            try
            {
                handle = await Task.Run(() => MuseBoxNativeBridge.Start(configJson), ct).ConfigureAwait(false);
                var deadline = Environment.TickCount64 + 3500;
                while (Environment.TickCount64 < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await TryProbeLoopbackAsync(port, ct).ConfigureAwait(false))
                        return new SingBoxProcessBridge(handle, port);
                    await Task.Delay(30, ct).ConfigureAwait(false);
                }
                throw new TimeoutException("内置 muse_box 本地端口启动超时");
            }
            catch
            {
                if (handle > 0) MuseBoxNativeBridge.Stop(handle);
                throw;
            }
        }

        // 降级回退外部 sing-box.exe（无 muse_box.dll 时的开发或手动内核模式）
        var exe = FindExecutable()
            ?? throw new InvalidOperationException("未检测到内置 muse_box.dll 或 sing-box.exe。请使用正式构建包，或在「全局设置 → 代理订阅管理」下载官方内核。");

        var cfgDir = RuntimeConfigDirectory;
        Directory.CreateDirectory(cfgDir);
        var configPath = Path.Combine(cfgDir, $"cfg_{port}_{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configPath, configJson, new UTF8Encoding(false), ct);

        var stderr = new StringBuilder();
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"run -c \"{configPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null && stderr.Length < 1024) stderr.AppendLine(e.Data);
        };
        proc.OutputDataReceived += (_, _) => { };

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException("无法启动 sing-box.exe 进程");
            LiveProcesses[proc.Id] = proc;
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();

            var deadline = Environment.TickCount64 + 3500;
            while (Environment.TickCount64 < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                {
                    var errText = stderr.ToString().Trim();
                    throw new InvalidOperationException(
                        string.IsNullOrEmpty(errText) ? $"sing-box 异常退出 (code={proc.ExitCode})" : errText);
                }
                if (await TryProbeLoopbackAsync(port, ct))
                    return new SingBoxProcessBridge(proc, configPath, port);
                await Task.Delay(50, ct);
            }
            throw new TimeoutException("sing-box 本地端口启动超时");
        }
        catch
        {
            KillProcessSafe(proc);
            DeleteFileSafe(configPath);
            throw;
        }
    }

    public static void KillAllLiveProcesses()
    {
        MuseBoxNativeBridge.StopAll();
        foreach (var kv in LiveProcesses.ToArray())
        {
            KillProcessSafe(kv.Value);
            LiveProcesses.TryRemove(kv.Key, out _);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (nativeHandle > 0)
        {
            MuseBoxNativeBridge.Stop(nativeHandle);
            return;
        }
        if (process != null)
        {
            LiveProcesses.TryRemove(SafePid(process), out _);
            KillProcessSafe(process);
        }
        DeleteFileSafe(configPath);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return ValueTask.CompletedTask;
        if (nativeHandle > 0)
        {
            var handle = nativeHandle;
            return new ValueTask(Task.Run(() => MuseBoxNativeBridge.Stop(handle)));
        }
        return new ValueTask(Task.Run(() =>
        {
            if (process != null)
            {
                LiveProcesses.TryRemove(SafePid(process), out _);
                KillProcessSafe(process);
            }
            DeleteFileSafe(configPath);
        }));
    }

    /// <summary>
    /// 在 Windows 上安全替换可能正被运行中进程占用的 sing-box.exe：先尝试直接覆盖，若被锁则终止托管子进程并将旧文件改名退位后原子迁入。
    /// </summary>
    private static void ReplaceExecutableSafely(string stagedPath, string destFull)
    {
        var destNorm = Path.GetFullPath(destFull);
        SweepLeftoverBackupFiles(destNorm);
        try
        {
            File.Move(stagedPath, destNorm, overwrite: true);
            return;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // 仅终止运行于同一路径 destNorm 的托管子进程释放文件锁，绝不误杀其他路径的 sing-box 实例
            foreach (var kv in LiveProcesses.ToArray())
            {
                if (!IsSameExecutablePath(kv.Value, destNorm)) continue;
                KillProcessSafe(kv.Value);
                LiveProcesses.TryRemove(kv.Key, out _);
            }
            try
            {
                File.Move(stagedPath, destNorm, overwrite: true);
                return;
            }
            catch (Exception ex2) when (ex2 is UnauthorizedAccessException or IOException)
            {
                // Windows 允许重命名运行中的可执行镜像，将其迁至 .old 后再迁入新文件；若第二次迁入失败立即回滚 .old
                var backup = destNorm + $".old_{Guid.NewGuid():N}";
                var movedToBackup = false;
                if (File.Exists(destNorm))
                {
                    File.Move(destNorm, backup, overwrite: true);
                    movedToBackup = true;
                }
                try
                {
                    File.Move(stagedPath, destNorm, overwrite: true);
                }
                catch
                {
                    if (movedToBackup && File.Exists(backup) && !File.Exists(destNorm))
                    {
                        try { File.Move(backup, destNorm, overwrite: true); } catch { }
                    }
                    throw;
                }
                DeleteFileSafe(backup);
            }
        }
    }

    private static bool IsSameExecutablePath(Process p, string destNorm)
    {
        try
        {
            var fn = p.StartInfo?.FileName;
            if (string.IsNullOrWhiteSpace(fn)) return false;
            return string.Equals(Path.GetFullPath(fn), destNorm, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static int AllocateFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<bool> TryProbeLoopbackAsync(int port, CancellationToken ct)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(150);
            await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cts.Token);
            return socket.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static int SafePid(Process p) { try { return p.Id; } catch { return -1; } }

    private static void KillProcessSafe(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(1500);
            }
        }
        catch { }
        try { p.Dispose(); } catch { }
    }

    private static void SweepLeftoverBackupFiles(string destFull)
    {
        try
        {
            var dir = Path.GetDirectoryName(destFull);
            var name = Path.GetFileName(destFull);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name) || !Directory.Exists(dir)) return;
            foreach (var stale in Directory.EnumerateFiles(dir, name + ".old_*"))
            {
                DeleteFileSafe(stale);
            }
        }
        catch { }
    }

    private static void DeleteFileSafe(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
