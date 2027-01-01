using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Codexus.Development.SDK.Utils;
using Codexus.Game.Launcher.Utils;
using Serilog;

namespace RunNEL.Utils;

/// <summary>
/// 用「挂起的官方启动器进程」作为父进程来启动 javaw。
///
/// 背景：客户端的认证库 versions\&lt;ver&gt;\natives\runtime\api-ms-win-crt-utility-l1-1-1.dll 是
/// WinLicense/Themida 加固的，网易改过的 FMLLoader.create 会调 com.netease.mc.mod.network.common.Library.Test()
/// 做自检；父进程不是官方 WPFLauncher.exe 时它会直接把整个 JVM 静默干掉（对外表现为伪退出码
/// 0xC0000005 / 0xFF56752A，shutdown hook 不执行、无 hs_err）。把 javaw 的父进程换成挂起的
/// 官方 WPFLauncher.exe（InitThread 不恢复，等于从未运行过它的代码）即可通过自检，
/// 客户端随后能正常加载模组并进服。
/// </summary>
public static class ParentProcessLauncher
{
    #region Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string? lpApplicationName, string? lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, IntPtr lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount,
        int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute,
        IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint DETACHED_PROCESS = 0x00000008;
    private const int PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = 0x00020000;

    // x64 上 STARTUPINFOEX = STARTUPINFO(104) + lpAttributeList(8)
    private const int StartupInfoExSize = 112;

    #endregion

    private static readonly object Sync = new();
    private static readonly Dictionary<int, IntPtr> Stubs = new();

    /// <summary>父进程伪装是否可用（可用 stub 路径表示）。null 表示找不到官方启动器。</summary>
    public static string? ResolveStub()
    {
        if (Environment.GetEnvironmentVariable("RUNNEL_PARENT_OFF") == "1") return null;

        var explicitPath = Environment.GetEnvironmentVariable("RUNNEL_PARENT_STUB");
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath)) return explicitPath;

        foreach (var candidate in CandidateStubs())
            if (File.Exists(candidate)) return candidate;

        return null;
    }

    private static IEnumerable<string> CandidateStubs()
    {
        // 随程序目录自带的官方启动器（便携版用）：parent\WPFLauncher.exe 优先，
        // 其次程序目录直下。必须是真的官方 exe（>2MB），以便排除被改名成
        // WPFLauncher.exe 的 apptest 之类假壳（约 156KB）。
        foreach (var dir in new[] { Path.Combine(AppContext.BaseDirectory, "parent"), AppContext.BaseDirectory })
        {
            var bundled = Path.Combine(dir, "WPFLauncher.exe");
            var isRealOfficial = false;
            if (File.Exists(bundled))
            {
                try { isRealOfficial = new FileInfo(bundled).Length > 2L * 1024 * 1024; }
                catch { isRealOfficial = false; }
            }

            if (isRealOfficial) yield return bundled;
        }

        yield return Path.Combine(PathUtil.CachePath, "parent", "WPFLauncher.exe");
        // 常见安装位置：官方启动器本体
        yield return @"D:\FeverApps\MC\WPFLauncher.exe";
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "netease", "MCLauncher", "WPFLauncher.exe");
        yield return Path.Combine(local, "Programs", "netease", "MCLauncher", "WPFLauncher.exe");
    }

    /// <summary>把官方启动器做成一个「挂起」的空壳进程（它的 InitThread 永远不恢复，等于不执行任何代码）。</summary>
    private static int StartSuspendedStub(string exePath, out IntPtr handle)
    {
        var si = AllocStartupInfo(IntPtr.Zero);
        try
        {
            var ok = CreateProcess(exePath, null, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED,
                IntPtr.Zero, Path.GetDirectoryName(exePath), si, out var pi);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),
                $"创建挂起父进程失败: {exePath}");
            CloseHandle(pi.hThread);
            handle = pi.hProcess;
            return pi.dwProcessId;
        }
        finally
        {
            Marshal.FreeHGlobal(si);
        }
    }

    /// <summary>以指定挂起进程为父进程启动 javaw，返回 launcher 侧可用的 Process 对象。</summary>
    public static Process Start(ProcessStartInfo psi, string stubPath)
    {
        var stubPid = StartSuspendedStub(stubPath, out var stubHandle);
        Log.Information("父进程伪装: 挂起官方启动器 pid={Pid} ({Stub})", stubPid, stubPath);

        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        var handleBox = Marshal.AllocHGlobal(IntPtr.Size);
        var envBlock = IntPtr.Zero;
        var si = IntPtr.Zero;
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "初始化属性表失败");

            Marshal.WriteIntPtr(handleBox, stubHandle);
            if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_PARENT_PROCESS, handleBox,
                    (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "设置父进程属性失败");

            envBlock = BuildEnvironmentBlock(psi);
            si = AllocStartupInfo(list);

            var commandLine = "\"" + psi.FileName + "\" " + psi.Arguments;
            var ok = CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT | DETACHED_PROCESS,
                envBlock, string.IsNullOrWhiteSpace(psi.WorkingDirectory) ? null : psi.WorkingDirectory,
                si, out var pi);
            if (!ok)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "带父进程启动游戏失败");

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);

            lock (Sync) Stubs[pi.dwProcessId] = stubHandle;

            var process = Process.GetProcessById(pi.dwProcessId);
            Log.Information("游戏进程已创建: pid={Pid}（父进程 = 挂起的官方启动器 {StubPid}）", process.Id, stubPid);
            return process;
        }
        catch
        {
            TerminateProcess(stubHandle, 1);
            CloseHandle(stubHandle);
            throw;
        }
        finally
        {
            if (envBlock != IntPtr.Zero) Marshal.FreeHGlobal(envBlock);
            if (si != IntPtr.Zero) Marshal.FreeHGlobal(si);
            Marshal.FreeHGlobal(handleBox);
            DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
        }
    }

    /// <summary>游戏退出时把配套的挂起父进程一起清掉，避免残留。</summary>
    public static void Release(int gamePid)
    {
        IntPtr handle;
        lock (Sync)
        {
            if (!Stubs.TryGetValue(gamePid, out handle)) return;
            Stubs.Remove(gamePid);
        }
        try
        {
            TerminateProcess(handle, 0);
            CloseHandle(handle);
            Log.Information("已清理父进程占位: gamePid={Pid}", gamePid);
        }
        catch { }
    }

    public static void ReleaseAll()
    {
        int[] pids;
        lock (Sync) pids = Stubs.Keys.ToArray();
        foreach (var pid in pids) Release(pid);
    }

    private static IntPtr AllocStartupInfo(IntPtr attributeList)
    {
        var p = Marshal.AllocHGlobal(StartupInfoExSize);
        for (var i = 0; i < StartupInfoExSize; i++) Marshal.WriteByte(p, i, 0);
        Marshal.WriteInt32(p, 0, StartupInfoExSize);
        if (attributeList != IntPtr.Zero) Marshal.WriteIntPtr(p, 104, attributeList);
        return p;
    }

    /// <summary>CreateProcessW 需要一块 KEY=VALUE\0KEY=VALUE\0\0 的内存块（Unicode，按名排序）。</summary>
    private static IntPtr BuildEnvironmentBlock(ProcessStartInfo psi)
    {
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in psi.Environment)
            vars[entry.Key] = entry.Value ?? string.Empty;

        var sb = new StringBuilder();
        foreach (var kv in vars) sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        sb.Append('\0');

        var bytes = Encoding.Unicode.GetBytes(sb.ToString());
        var ptr = Marshal.AllocHGlobal(bytes.Length + 2);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteInt16(ptr, bytes.Length, 0);
        return ptr;
    }
}
