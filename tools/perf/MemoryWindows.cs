// 仅在隔离副本中替换 user32 窗口查询。所有模拟 PID 在 OpenProcess 前被移除。
private static int restored, foreground;
private static bool EnumWindows(EnumWindowsProc callback, IntPtr param) =>
    callback((IntPtr)1, param) && callback((IntPtr)2, param) && callback((IntPtr)3, param);
private static bool IsWindowVisible(IntPtr window) => window != (IntPtr)3;
private static bool IsIconic(IntPtr window) => (int)window != restored;
private static IntPtr GetForegroundWindow() => (IntPtr)foreground;
private static uint GetWindowThreadProcessId(IntPtr window, out int pid) {
    pid = window == (IntPtr)4 ? 200 : 100;
    return window == IntPtr.Zero ? 0U : 1U;
}

public static void VerifyEligibility() {
    // 同一程序有两个可见窗口和一个隐藏窗口。
    restored = 3;
    foreground = 4;
    if (!MinimizedProcesses().SetEquals(new[] { 100 }) || !StillMinimized(100)) throw new Exception("minimized");
    restored = 1;
    if (StillMinimized(100) || MinimizedProcesses().Count != 0) throw new Exception("restored");
    restored = 3;
    foreground = 2;
    if (StillMinimized(100)) throw new Exception("foreground");
    foreground = 0;
    if (StillMinimized(100)) throw new Exception("unknown foreground");
    using var self = Process.GetCurrentProcess();
    using var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessSetQuota, false, self.Id);
    using var identity = WindowsIdentity.GetCurrent();
    if (!SameUser(handle, identity.User) || SameUser(handle, new SecurityIdentifier(WellKnownSidType.NullSid, null)))
        throw new Exception("owner");
}
