import java.nio.file.Files;
import java.nio.file.Path;
import javax.swing.JFrame;
import javax.swing.SwingUtilities;

// 模拟启动日志与窗口响应，不加载游戏或玩家的 Mod。
public final class TrialClient {
    public static void main(String[] args) throws Exception {
        if (!"test space".equals(args[1]) || System.getenv("PCL_PERF") != null ||
            !Files.isSameFile(Path.of(System.getenv("APPDATA")), Path.of("."))) System.exit(5);
        Files.writeString(Path.of(args[0]), Long.toString(ProcessHandle.current().pid()));
        if ("loader".equals(args[0])) {
            // 模拟加载器退出后，仍然持有临时目录的 Java 崩溃助手。
            new ProcessBuilder(Path.of(System.getProperty("java.home"), "bin", "java.exe").toString(),
                "-cp", System.getProperty("java.class.path"), "TrialClient", "helper", "test space").start();
        }
        if ("timeout".equals(args[0])) System.out.println("optional ClassNotFoundException");
        if ("early".equals(args[0])) {
            // 等启动器开始本轮窗口轮询后再退出，覆盖进程恰好在检查窗口前结束的情况。
            for (int n = 0; !Files.exists(Path.of("poll-started")); n++) {
                if (n >= 500) throw new IllegalStateException("window poll did not start");
                Thread.sleep(10);
            }
            System.err.println("WARN optional: ClassNotFoundException");
            return;
        }
        if ("warning".equals(args[0]))
            net.minecraft.client.Minecraft.getInstance().screen = new net.neoforged.neoforge.client.gui.LoadingErrorScreen(true);
        if ("loader".equals(args[0]) || "closed-report".equals(args[0])) {
            Files.createDirectories(Path.of("crash-reports"));
            Files.writeString(Path.of("crash-reports", "crash-loader.txt"),
                "Failure message: Mod sodium is incompatible with veil below 4.5.3 private-token");
            if ("closed-report".equals(args[0])) return;
            net.minecraft.client.Minecraft.getInstance().screen = new net.neoforged.neoforge.client.gui.LoadingErrorScreen(false);
        }
        if ("init".equals(args[0])) {
            Files.createDirectories(Path.of("crash-reports"));
            Files.writeString(Path.of("crash-reports", "crash-init.txt"),
                "Description: Failed to initialize Support\r\njava.lang.ExceptionInInitializerError: private-token");
            System.err.println("InvalidMixinException: earlier warning");
            System.exit(1);
        }
        if ("dispatch".equals(args[0])) {
            Files.createDirectories(Path.of("crash-reports"));
            Files.writeString(Path.of("crash-reports", "crash-dispatch.txt"),
                "net.neoforged.fml.ModLoadingException: Test (support) encountered an error while dispatching event private-token");
            System.exit(1);
        }
        if (args[0].startsWith("dispatch-")) {
            String id = "dispatch-unmapped".equals(args[0]) ? "unmapped" : "dispatch_primary";
            String error = "java.lang.NoClassDefFoundError";
            if ("dispatch-registry".equals(args[0])) error = "java.util.NoSuchElementException";
            else if ("dispatch-unmapped".equals(args[0])) error = "java.lang.ClassNotFoundException";
            else if ("dispatch-wrapped".equals(args[0])) error = "java.lang.RuntimeException: java.lang.NoSuchMethodError";
            String event = "encountered an error while dispatching the registry event";
            if ("dispatch-registry".equals(args[0])) event = "has failed to load correctly";
            else if ("dispatch-unmapped".equals(args[0])) event = "has class loading errors";
            Files.createDirectories(Path.of("logs"));
            Files.writeString(Path.of("logs", "latest.log"),
                "WARN optional: ClassNotFoundException in port.jar\r\n" +
                ("dispatch-direct".equals(args[0]) ?
                    "net.neoforged.fml.ModLoadingException: First (secondary) encountered an error while dispatching event\r\n" +
                    "x".repeat(3800) + "\r\n" : "") +
                "net.neoforged.fml.ModLoadingException: Mod loading has failed\r\n" +
                "\tSuppressed: net.neoforged.fml.ModLoadingException: Loading errors encountered:\r\n" +
                "\t- Example (" + id + ") " + event + "\r\n" +
                "\t  " + error + ": private-token\r\n\r\n" +
                "\tSuppressed: net.neoforged.fml.ModLoadingException: Loading errors encountered:\r\n" +
                "\t- Other (secondary) encountered an error while dispatching the registry event\r\n" +
                "\t  java.lang.NullPointerException: unbound registry value in port.jar");
            System.exit(1);
        }
        if ("crash".equals(args[0])) {
            Files.createDirectories(Path.of("crash-reports"));
            Files.writeString(Path.of("crash-reports", "crash-test.txt"),
                "private-token " + Path.of(".").toAbsolutePath() + " MixinApplyError from mod support in support.jar");
            System.err.println("warning: example OutOfMemoryError message");
            System.exit(1);
        }
        if ("oom".equals(args[0])) {
            System.err.println("java.lang.OutOfMemoryError: private-token");
            System.exit(1);
        }
        if ("warning".equals(args[0]) || "loader".equals(args[0]) || "ready".equals(args[0]) || "menu".equals(args[0]) || "world".equals(args[0]) || "broken-world".equals(args[0]) ||
                "unknown-dialog".equals(args[0])) {
            if (!"ready".equals(args[0])) net.minecraft.client.Minecraft.getInstance();
            SwingUtilities.invokeAndWait(() -> {
                JFrame frame = new JFrame("PCL MCP test");
                frame.setType(java.awt.Window.Type.UTILITY);
                frame.setUndecorated(true);
                frame.setAutoRequestFocus(false);
                frame.setFocusableWindowState(false);
                frame.setBounds(-16000, -16000, 30, 30);
                frame.setDefaultCloseOperation(JFrame.EXIT_ON_CLOSE);
                frame.setVisible(true);
                System.out.println("Sound engine started");
            });
        }
        Thread.sleep(35000);
        System.exit(6);
    }
}
