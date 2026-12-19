using System.Runtime.InteropServices;
using System.Text;

namespace MuseLauncher.Core;

internal interface IMuseBoxNativeEngine
{
    bool IsAvailable { get; }
    string? LoadedPath { get; }
    string? GetVersion();
    long Start(string configJson);
    void Stop(long handle);
    void StopAll();
}

/// <summary>
/// Windows 进程内精简 sing-box 引擎加载器（对接自编译 Go c-shared muse_box.dll）：
/// - 零外部子进程、零配置文件落盘，进程退出时自动关闭全部活跃回环实例；
/// - 延迟按路径查找 muse_box.dll，缺失时静默返回 IsAvailable=false 并交由外部 sing-box.exe 降级兜底；
/// - 所有 Go 侧分配的 UTF-8 C 字符串均通过 muse_box_free 归还同一 CRT 堆，零内存泄漏。
/// </summary>
public static class MuseBoxNativeBridge
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr VersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long StartDelegate(byte[] configJsonUtf8, out IntPtr errOut);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StopDelegate(long handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StopAllDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FreeDelegate(IntPtr ptr);

    private sealed class DllNativeEngine : IMuseBoxNativeEngine
    {
        private readonly object gate = new();
        private volatile bool probed;
        private volatile bool loaded;
        private string? loadedPath;
        private VersionDelegate? fnVersion;
        private StartDelegate? fnStart;
        private StopDelegate? fnStop;
        private StopAllDelegate? fnStopAll;
        private FreeDelegate? fnFree;

        public bool IsAvailable
        {
            get
            {
                EnsureLoaded();
                return loaded;
            }
        }

        public string? LoadedPath
        {
            get
            {
                EnsureLoaded();
                return loadedPath;
            }
        }

        private void EnsureLoaded()
        {
            if (probed) return;
            lock (gate)
            {
                if (probed) return;
                try
                {
                    if (!OperatingSystem.IsWindows()) return;

                    var candidates = new[]
                    {
                        Path.Combine(AppContext.BaseDirectory, "muse_box.dll"),
                        Path.Combine(AppContext.BaseDirectory, "bin", "muse_box.dll"),
                        Path.Combine(SingBoxProcessBridge.ManagedKernelDirectory, "muse_box.dll"),
                    };
                    foreach (var path in candidates)
                    {
                        if (!File.Exists(path)) continue;
                        if (!NativeLibrary.TryLoad(path, out var lib)) continue;
                        try
                        {
                            fnVersion = Marshal.GetDelegateForFunctionPointer<VersionDelegate>(
                                NativeLibrary.GetExport(lib, "muse_box_version"));
                            fnStart = Marshal.GetDelegateForFunctionPointer<StartDelegate>(
                                NativeLibrary.GetExport(lib, "muse_box_start"));
                            fnStop = Marshal.GetDelegateForFunctionPointer<StopDelegate>(
                                NativeLibrary.GetExport(lib, "muse_box_stop"));
                            fnStopAll = Marshal.GetDelegateForFunctionPointer<StopAllDelegate>(
                                NativeLibrary.GetExport(lib, "muse_box_stop_all"));
                            fnFree = Marshal.GetDelegateForFunctionPointer<FreeDelegate>(
                                NativeLibrary.GetExport(lib, "muse_box_free"));
                            loadedPath = path;
                            loaded = true;
                            return;
                        }
                        catch
                        {
                            fnVersion = null;
                            fnStart = null;
                            fnStop = null;
                            fnStopAll = null;
                            fnFree = null;
                        }
                    }
                }
                finally
                {
                    // 必须在加载与符号绑定完全结束后再发布 probed=true，杜绝并发冷启动线程读到 loaded=false
                    probed = true;
                }
            }
        }

        public string? GetVersion()
        {
            EnsureLoaded();
            if (!loaded || fnVersion == null || fnFree == null) return null;
            var ptr = fnVersion();
            if (ptr == IntPtr.Zero) return null;
            try { return Marshal.PtrToStringUTF8(ptr); }
            finally { fnFree(ptr); }
        }

        public long Start(string configJson)
        {
            EnsureLoaded();
            if (!loaded || fnStart == null || fnFree == null)
                throw new InvalidOperationException("内置进程引擎 muse_box.dll 不可用");

            var utf8 = Encoding.UTF8.GetBytes((configJson ?? "") + "\0");
            var handle = fnStart(utf8, out var errPtr);
            if (handle > 0)
            {
                if (errPtr != IntPtr.Zero) fnFree(errPtr);
                return handle;
            }
            var errMsg = "muse_box 启动失败";
            if (errPtr != IntPtr.Zero)
            {
                try { errMsg = Marshal.PtrToStringUTF8(errPtr) ?? errMsg; }
                finally { fnFree(errPtr); }
            }
            throw new InvalidOperationException(errMsg);
        }

        public void Stop(long handle)
        {
            if (handle <= 0 || !loaded || fnStop == null) return;
            try { fnStop(handle); } catch { }
        }

        public void StopAll()
        {
            if (!loaded || fnStopAll == null) return;
            try { fnStopAll(); } catch { }
        }
    }

    private static readonly DllNativeEngine DefaultEngine = new();
    private static volatile IMuseBoxNativeEngine activeEngine = DefaultEngine;

    public static bool IsAvailable => activeEngine.IsAvailable;
    public static string? LoadedPath => activeEngine.LoadedPath;
    public static string? GetVersion() => activeEngine.GetVersion();
    public static long Start(string configJson) => activeEngine.Start(configJson);
    public static void Stop(long handle) => activeEngine.Stop(handle);
    public static void StopAll() => activeEngine.StopAll();

    internal static void SetEngineForTests(IMuseBoxNativeEngine? customEngine)
    {
        activeEngine = customEngine ?? DefaultEngine;
    }
}
