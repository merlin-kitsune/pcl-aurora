using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PCLCS;

/// <summary>按需收缩工作集。页面可被重新调入，工作集的下降量不等于系统可用内存的增加量。</summary>
public static class MemoryOptimizer {
    public sealed record Result(int Trimmed, int Skipped, long WorkingSetKiB, long BeforeKiB, long AfterKiB, bool TimedOut) {
        // 保留 --memory 的 KiB 返回约定。不能把无关的系统波动全部算成清理量。
        public int ExitCode => Trimmed == 0 ? -1 :
            (int)Math.Min(int.MaxValue, Math.Min(WorkingSetKiB, Math.Max(0L, AfterKiB - BeforeKiB)));

        public override string ToString() =>
            $"内存优化{(TimedOut ? "达到时间上限" : Trimmed == 0 ? "未执行" : "完成")}，处理 {Trimmed} 个进程，跳过 {Skipped} 个，工作集合计减少 {WorkingSetKiB / 1024} MiB，系统可用 {BeforeKiB / 1024} → {AfterKiB / 1024} MiB";
    }

    private static int running;

    /// <summary>只处理本进程和同一用户在当前桌面已最小化的程序。无需提权，不修改工作集配额。</summary>
    public static Result Optimize(CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref running, 1) != 0) throw new InvalidOperationException("已有内存优化正在进行");
        try {
            var watch = Stopwatch.StartNew();
            var computer = new Microsoft.VisualBasic.Devices.ComputerInfo();
            long before = (long)(computer.AvailablePhysicalMemory / 1024);
            using var self = Process.GetCurrentProcess();
            using var identity = WindowsIdentity.GetCurrent();
            int trimmed = 0, skipped = 0;
            long reduction = 0;
            bool timedOut = false;
            var candidates = MinimizedProcesses();
            candidates.Add(self.Id);
            foreach (int pid in candidates) {
                token.ThrowIfCancellationRequested();
                // 时间上限仅约束额外进程，单次系统调用不可中断。
                if (pid != self.Id && watch.ElapsedMilliseconds >= 3000) {
                    timedOut = true;
                    skipped++;
                    continue;
                }
                using var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetQuota, false, pid);
                if (handle.IsInvalid || (pid != self.Id && !SameUser(handle, identity.User))) {
                    skipped++;
                    continue;
                }
                long initial = WorkingSetBytes(handle);
                // 同进程的其他窗口可能已恢复，操作前重新检查整个进程和前台窗口。
                if (pid != self.Id && !StillMinimized(pid)) {
                    skipped++;
                    continue;
                }
                token.ThrowIfCancellationRequested();
                if (!EmptyWorkingSet(handle)) {
                    skipped++;
                    continue;
                }
                trimmed++;
                long final = WorkingSetBytes(handle);
                if (final >= 0 && initial > final) reduction += initial - final;
            }
            token.ThrowIfCancellationRequested();
            return new(trimmed, skipped, reduction / 1024, before, (long)(computer.AvailablePhysicalMemory / 1024), timedOut);
        } finally {
            Volatile.Write(ref running, 0);
        }
    }

    private static HashSet<int> MinimizedProcesses(int only = 0) {
        HashSet<int> minimized = [];
        HashSet<int> visible = [];
        // 同一进程只要有任一可见窗口未最小化，就不处理。
        if (!EnumWindows((window, _) => {
            if (!IsWindowVisible(window)) return true;
            if (GetWindowThreadProcessId(window, out int pid) == 0 || (only != 0 && pid != only)) return true;
            if (IsIconic(window)) minimized.Add(pid);
            else visible.Add(pid);
            return true;
        }, IntPtr.Zero)) return [];
        foreach (int pid in visible) minimized.Remove(pid);
        return minimized;
    }

    private static bool StillMinimized(int pid) =>
        MinimizedProcesses(pid).Contains(pid) &&
        GetWindowThreadProcessId(GetForegroundWindow(), out int foreground) != 0 && foreground != pid;

    private static bool SameUser(SafeProcessHandle handle, SecurityIdentifier? owner) {
        if (owner is null || !OpenProcessToken(handle, TokenQuery, out var token)) return false;
        using (token) {
            try {
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                return owner.Equals(identity.User);
            } catch (Exception ex) when (ex is System.Security.SecurityException or ArgumentException or Win32Exception) {
                return false;
            }
        }
    }

    private static long WorkingSetBytes(SafeProcessHandle handle) =>
        GetProcessMemoryInfo(handle, out var counters, Marshal.SizeOf<ProcessMemoryCounters>())
            ? (long)counters.WorkingSetSize.ToUInt64() : -1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters {
        public uint Size, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }

    private const uint ProcessSetQuota = 0x0100, ProcessQueryLimitedInformation = 0x1000, TokenQuery = 0x0008;
    private delegate bool EnumWindowsProc(IntPtr window, IntPtr param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, out ProcessMemoryCounters counters, int size);
    [DllImport("psapi.dll")] private static extern bool EmptyWorkingSet(SafeProcessHandle process);
}
