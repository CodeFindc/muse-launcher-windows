using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MuseLauncher.Core;

/// <summary>
/// 每账号独立的 sing-box 无 VPN 本地回环桥接进程（仅监听 127.0.0.1:&lt;随机空闲端口&gt; mixed，不开系统 VPN/TUN）。
/// 多账号可同时运行各自独立的 sing-box 进程并走不同出口节点，退出或销毁时自动清理子进程与临时配置。
/// </summary>
public sealed class SingBoxProcessBridge : IAsyncDisposable, IDisposable
{
    private static readonly ConcurrentDictionary<int, Process> LiveProcesses = new();
    private readonly Process process;
    private readonly string configPath;
    private int disposed;

    static SingBoxProcessBridge()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllLiveProcesses();
    }

    public Uri Address { get; }
    public int Port { get; }

    private SingBoxProcessBridge(Process process, string configPath, int port)
    {
        this.process = process;
        this.configPath = configPath;
        Port = port;
        Address = new Uri($"http://127.0.0.1:{port}/", UriKind.Absolute);
    }

    public static string? FindExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "sing-box.exe"),
            Path.Combine(AppContext.BaseDirectory, "bin", "sing-box.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MuseLauncher", "sing-box.exe"),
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

    public static bool IsKernelAvailable() => FindExecutable() != null;

    public static async Task<SingBoxProcessBridge> StartAsync(string proxyUri, CancellationToken ct = default)
    {
        var exe = FindExecutable()
            ?? throw new InvalidOperationException("未找到内置 sing-box.exe，请将 sing-box.exe 放在程序同目录或使用 CI 构建包。");

        var port = AllocateFreePort();
        var configJson = SingBoxConfigBuilder.BuildJson(proxyUri, port);
        var tempDir = Path.Combine(Path.GetTempPath(), "MuseLauncher", "singbox");
        Directory.CreateDirectory(tempDir);
        var configPath = Path.Combine(tempDir, $"cfg_{port}_{Guid.NewGuid():N}.json");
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
        foreach (var kv in LiveProcesses.ToArray())
        {
            KillProcessSafe(kv.Value);
            LiveProcesses.TryRemove(kv.Key, out _);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        LiveProcesses.TryRemove(SafePid(process), out _);
        KillProcessSafe(process);
        DeleteFileSafe(configPath);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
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
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        try { p.Dispose(); } catch { }
    }

    private static void DeleteFileSafe(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
