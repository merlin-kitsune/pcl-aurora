using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace PCLCS;

// 将测试 JVM 放在独立的匿名作业中。只回收这个作业内仍在运行的 Java 助手，
// 不按窗口标题匹配，也不影响其他实例或通过浏览器打开的链接。
internal static class McpTrialChildren {
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll")]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool member);

    [DllImport("kernel32.dll")]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, [Out] byte[] buffer, int size, IntPtr length);

    internal static SafeFileHandle Track(Process game) {
        var job = CreateJobObject(IntPtr.Zero, IntPtr.Zero);
        // 已在受限制的父作业中时，系统可能不允许嵌套。保留常规清理及占用提示。
        if (!job.IsInvalid && !AssignProcessToJobObject(job, game.SafeHandle)) job.Dispose();
        return job;
    }

    internal static void Stop(SafeFileHandle job) {
        if (job.IsClosed || job.IsInvalid) return;
        // JOBOBJECT_BASIC_PROCESS_ID_LIST 有两个 DWORD 头字段，其后为 ULONG_PTR 列表。
        var buffer = new byte[8 + 128 * IntPtr.Size];
        int count;
        for (int retry = 0; ; retry++) {
            if (!QueryInformationJobObject(job, 3, buffer, buffer.Length, IntPtr.Zero)) return;
            count = BitConverter.ToInt32(buffer, 4);
            if (count == 0) return;
            if (retry == 10) break;
            Thread.Sleep(200);
        }
        for (int i = 0; i < count; i++) {
            try {
                int id = BitConverter.ToInt32(buffer, 8 + i * IntPtr.Size);
                using var child = Process.GetProcessById(id);
                // 持有进程句柄后再次核实作业归属，防止进程退出后 PID 被复用。
                if (!IsProcessInJob(child.SafeHandle, job, out bool member) || !member) continue;
                if (child.ProcessName.ToLowerInvariant() is not ("java" or "javaw")) continue;
                child.Kill();
            } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {
                // 子进程可能在查询后自行退出。最终以测试目录的清理结果为准。
            }
        }
    }
}
