package pcl.trial;

import java.io.FileDescriptor;
import java.io.FileOutputStream;
import java.io.PrintStream;
import java.lang.instrument.Instrumentation;
import java.lang.invoke.MethodHandles;
import java.lang.invoke.MethodType;
import java.lang.reflect.Field;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.nio.file.Files;
import java.nio.file.Paths;
import java.util.concurrent.Executor;
import java.util.concurrent.atomic.AtomicBoolean;

// 只随 PCL 的临时试启动加载。通过客户端执行器读取游戏状态，不改写类或模拟系统输入。
public final class McpTrialAgent {
    // 客户端、标题界面、建世界界面、单例、当前界面、遮罩、世界、玩家、内置服务器、打开、界面状态、命名、创建。
    private static final String[][] NAMES = {
        {"net.minecraft.client.Minecraft", "net.minecraft.client.gui.screens.TitleScreen",
            "net.minecraft.client.gui.screens.worldselection.CreateWorldScreen",
            "getInstance", "screen", "getOverlay", "level", "player", "getSingleplayerServer",
            "openFresh", "getUiState", "setName", "onCreate"},
        {"net.minecraft.class_310", "net.minecraft.class_442", "net.minecraft.class_525",
            "method_1551", "field_1755", "method_18506", "field_1687", "field_1724", "method_1576",
            "method_31130", "method_48657", "method_48710", "method_2736"},
        {"net.minecraft.client.Minecraft", "net.minecraft.client.gui.screens.TitleScreen",
            "net.minecraft.client.gui.screens.worldselection.CreateWorldScreen",
            "m_91087_", "f_91080_", "m_91265_", "f_91073_", "f_91074_", "m_91092_",
            "m_232896_", "m_267748_", "m_267649_", "m_100972_"},
        {"enn", "euw", "eza", "N", "z", "aJ", "s", "t", "S", "a", "l", "a", "C"},
        {"fgo", "fof", "ftc", "Q", "y", "aK", "r", "s", "V", "a", "m", "a", "D"}
    };

    private final PrintStream out = new PrintStream(new FileOutputStream(FileDescriptor.out), true);
    private final String[] names;
    private final Class<?> type;
    private final Executor client;
    private final boolean world;
    private final String key;
    private final AtomicBoolean pending = new AtomicBoolean();
    private volatile boolean done;
    private int step;
    private long since;
    private Object previous;

    private McpTrialAgent(String[] names, Class<?> type, Executor client, String[] args) {
        this.names = names;
        this.type = type;
        this.client = client;
        world = args[0].equals("world");
        key = args[1];
    }

    public static void premain(String parameter, Instrumentation instrumentation) {
        String[] args = parameter.split(":", 3);
        if (args.length != 3 || !args[1].matches("[0-9a-f]{32}")) return;
        Thread watcher = new Thread(() -> {
            try {
                McpTrialAgent agent = null;
                while (agent == null) {
                    Thread.sleep(1000);
                    agent = locate(instrumentation.getAllLoadedClasses(), args);
                }
                while (!agent.done) {
                    agent.sample();
                    Thread.sleep(250);
                }
            } catch (InterruptedException ignored) {
                Thread.currentThread().interrupt();
            } catch (Exception | LinkageError unsupported) {
                System.out.println("PCL/TRIAL/" + args[1] + "/UNSUPPORTED");
            }
        }, "PCL isolated trial");
        watcher.setDaemon(true);
        watcher.start();
    }

    private static McpTrialAgent locate(Class<?>[] loaded, String[] args) throws ReflectiveOperationException {
        for (String[] names : NAMES) {
            if (names[0].equals("enn") && !args[2].equals("1.20.1")) continue;
            if (names[0].equals("fgo") && !args[2].equals("1.21.1")) continue;
            Class<?> type = null;
            boolean title = false;
            for (Class<?> candidate : loaded) {
                if (candidate.getName().equals(names[0])) type = candidate;
                if (candidate.getName().equals(names[1])) title = true;
            }
            if (type == null || !title) continue;
            try {
                // Forge 仍在加载 Mixin。getMethod 会解析所有方法的参数类型，可能提前触发无关类的转换。
                Object instance = MethodHandles.lookup().findStatic(type, names[3], MethodType.methodType(type)).invoke();
                if (instance instanceof Executor) return new McpTrialAgent(names, type, (Executor) instance, args);
            } catch (NoSuchMethodException ignored) {
                // 同名的 Forge 客户端可能使用 SRG 成员名。
            } catch (Throwable error) {
                if (error instanceof Error) throw (Error) error;
                throw new InvocationTargetException(error);
            }
        }
        return null;
    }

    private void sample() {
        if (!pending.compareAndSet(false, true)) return;
        client.execute(() -> {
            try {
                inspect();
            } catch (InvocationTargetException error) {
                // 目标方法确实执行并抛错。经专用输出送交本地诊断，只向客户端返回分类。
                Throwable cause = error.getCause();
                for (int i = 0; i < 6 && cause != null; ++i, cause = cause.getCause()) {
                    String value = cause.getClass().getName() + ": " + cause.getMessage();
                    send("CAUSE " + value.substring(0, Math.min(value.length(), 1024)).replace((char) 13, ' ').replace((char) 10, ' '));
                }
                send("CLIENT_ERROR");
                done = true;
            } catch (Exception | LinkageError unsupported) {
                send("UNSUPPORTED");
                done = true;
            } finally {
                pending.set(false);
            }
        });
    }

    private void send(String event) {
        out.println("PCL/TRIAL/" + key + "/" + event);
    }

    private boolean stable(Object value, int seconds) {
        if (value == null || value != previous) {
            previous = value;
            since = System.nanoTime();
            return false;
        }
        return System.nanoTime() - since >= seconds * 1000000000L;
    }

    private static boolean translation(Object component, String key) throws ReflectiveOperationException {
        Object content = component.getClass().getMethod("getContents").invoke(component);
        return content.getClass().getName().equals("net.minecraft.network.chat.contents.TranslatableContents")
            && key.equals(content.getClass().getMethod("getKey").invoke(content));
    }

    // 仅限本次新世界的原版实验性设置提示。校验标题、正文和回调来源，不模拟点击其他弹窗。
    private void confirmExperiment(Object screen) throws ReflectiveOperationException {
        Class<?> dialog = screen.getClass();
        if (!translation(dialog.getMethod("getTitle").invoke(screen), "selectWorld.warning.experimental.title")) return;
        Field message = dialog.getDeclaredField("message");
        message.setAccessible(true);
        if (!translation(message.get(screen), "selectWorld.warning.experimental.question")) return;
        Field callback = dialog.getDeclaredField("callback");
        callback.setAccessible(true);
        Object handler = callback.get(screen);
        if (!handler.getClass().getName().startsWith("net.minecraft.client.gui.screens.worldselection.WorldOpenFlows$$Lambda")) return;
        callback.getType().getMethod("accept", boolean.class).invoke(handler, true);
        send("EXPERIMENTAL");
    }

    private void inspect() throws Exception {
        Object screen = type.getField(names[4]).get(client);
        if (step == 0 && screen == null) {
            stable(null, 0);
            return;
        }
        Object level = type.getField(names[6]).get(client);
        Object player = type.getField(names[7]).get(client);
        if (type.getMethod(names[5]).invoke(client) != null) {
            stable(null, 0);
            return;
        }
        if (screen != null && (screen.getClass().getName().equals("net.neoforged.neoforge.client.gui.LoadingErrorScreen")
                || screen.getClass().getName().equals("net.minecraftforge.client.gui.LoadingErrorScreen"))) {
            if (stable(screen, 2)) {
                // Forge 和 NeoForge 共用同一界面显示可继续的警告与阻止加载的错误。
                Field errors = screen.getClass().getDeclaredField("modLoadErrors");
                errors.setAccessible(true);
                Object issues = errors.get(screen);
                send(issues instanceof java.util.List && !((java.util.List<?>) issues).isEmpty()
                    ? "LOADER_ERROR" : "UNSUPPORTED");
                done = true;
            }
            return;
        }
        if (step == 2) {
            boolean playing = screen == null && player != null && level != null &&
                type.getMethod(names[8]).invoke(client) != null;
            if (stable(playing ? player : null, 5)) {
                send("ENTERED");
                done = true;
            }
            return;
        }
        if (level != null || player != null || screen == null) {
            stable(null, 0);
            return;
        }
        if (step == 0) {
            Class<?> title = Class.forName(names[1], false, type.getClassLoader());
            if (!stable(title.isInstance(screen) ? screen : null, 2)) return;
            if (screen.getClass() != title) send("CUSTOM_TITLE");
            send("MENU");
            if (!world) {
                done = true;
                return;
            }
            // 只允许游戏在本次新建的临时目录中创建新世界，不从列表选择已有世界。
            if (Files.exists(Paths.get("saves", "PCL-" + key))) throw new IllegalStateException();
            Class<?> create = Class.forName(names[2], false, type.getClassLoader());
            Method open;
            Object back = screen;
            try {
                open = create.getMethod(names[9], type, type.getField(names[4]).getType());
            } catch (NoSuchMethodException legacy) {
                // 26.1 的第二个参数改为返回回调。用户返回时停止本次验证，不重新打开建世界界面。
                open = create.getMethod(names[9], type, Runnable.class);
                back = (Runnable) () -> {
                    done = true;
                    send("UNSUPPORTED");
                };
            }
            step = 1;
            send("CREATING");
            open.invoke(null, client, back);
        } else if (step == 1 && stable(screen.getClass().getName().equals(names[2]) ? screen : null, 2)) {
            Object state = screen.getClass().getMethod(names[10]).invoke(screen);
            state.getClass().getMethod(names[11], String.class).invoke(state, "PCL-" + key);
            Method create = screen.getClass().getDeclaredMethod(names[12]);
            create.setAccessible(true);
            step = 2;
            send("GENERATING");
            create.invoke(screen);
            // 仅检查 onCreate 在当前客户端调用中同步打开的一个弹窗。返回后手动创建的世界不参与确认。
            Object dialog = type.getField(names[4]).get(client);
            if (dialog != null && names[3].equals("getInstance")
                    && dialog.getClass().getName().equals("net.minecraft.client.gui.screens.ConfirmScreen"))
                confirmExperiment(dialog);
        }
    }
}
