using Microsoft.Win32.SafeHandles;

namespace PCLCS;

/// <summary>检查 Windows 资源更新目标的目录身份与文件共享状态。</summary>
public static class PackDirectory {
    public static string? Resolve(string? path) {
        if (string.IsNullOrEmpty(path)) return null;
        // 只查询路径，不申请读写权限，也不阻止其他线程访问目录。
        using var handle = CreateFileW(PathUtils.ForApi(path!), 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var result = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(handle, result, result.Capacity, 0);
        if (length >= result.Capacity) {
            result.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, result, result.Capacity, 0);
        }
        return length == 0 || length >= result.Capacity ? null : PathUtils.ForCompare(result.ToString());
    }

    /// <summary>在工作线程检查整批旧文件。短暂的共享冲突先等待读取者退出，避免系统回收站长时间重试。</summary>
    public static void WaitForDeleteSharing(IEnumerable<string> paths, CancellationToken token) {
        const uint deleteAccess = 0x00010000;
        const int sharingViolation = 32, lockViolation = 33;
        const int timeoutMs = 2000;
        var files = paths.ToArray();
        var timer = new System.Diagnostics.Stopwatch();
        while (true) {
            token.ThrowIfCancellationRequested();
            string? blocked = null;
            foreach (string path in files) {
                token.ThrowIfCancellationRequested();
                // OPEN_EXISTING 仅探测 DELETE 共享权限，不修改文件。允许共享删除的读取者无需等待。
                using var handle = CreateFileW(PathUtils.ForApi(path), deleteAccess, FileShare.ReadWrite | FileShare.Delete,
                    IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
                if (handle.IsInvalid && Marshal.GetLastWin32Error() is sharingViolation or lockViolation) {
                    blocked = path;
                    break;
                }
            }
            if (blocked == null) return;
            // 共享一次等待预算。重试时复查整批，避免在后面的文件尚被占用时先回收前面的文件。
            timer.Start();
            long remaining = timeoutMs - timer.ElapsedMilliseconds;
            if (remaining <= 0)
                throw new IOException($"文件 {Path.GetFileName(blocked)} 正被占用，请关闭游戏或占用它的程序后重试。");
            token.WaitHandle.WaitOne((int)Math.Min(100, remaining));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder buffer, int size, uint flags);
}
