namespace PCLCS;

// 崩溃报告只在本次试启动目录内读取。返回固定文案，关联的文件名只能来自本次导出的 Mod。
internal sealed class McpTrialDiagnostics {
    private readonly Queue<string> tail = new();
    private int length;

    internal void Capture(string line) {
        if (line.Length == 0) return;
        if (line.Length > 4096) line = line.Substring(0, 4096);
        lock (tail) {
            tail.Enqueue(line);
            length += line.Length;
            while (length > 256 * 1024 || tail.Count > 1500) length -= tail.Dequeue().Length;
        }
    }

    private static string Read(string root, string relative, bool fromEnd) {
        try {
            var file = ModpackPaths.At(root, relative);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] bytes = new byte[Math.Min(input.Length, 512 * 1024)];
            if (fromEnd) input.Position = input.Length - bytes.Length;
            return Encoding.UTF8.GetString(bytes, 0, input.Read(bytes, 0, bytes.Length));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
            return "";
        }
    }

    private static string CrashReport(string root) {
        try {
            var folder = ModpackPaths.At(root, "crash-reports");
            var latest = new DirectoryInfo(folder).EnumerateFiles("crash-*.txt").Take(16)
                .OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
            return latest == null ? "" : Read(root, "crash-reports/" + latest.Name, false);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return "";
        }
    }

    private static readonly (string Code, string Message, string Advice, string[] Markers)[] Rules = [
        ("OUT_OF_MEMORY", "Java 内存不足或无法分配内存。", "关闭其他占用内存的程序，检查 Java 位数和可用内存。",
            ["OutOfMemoryError", "Could not reserve enough space", "There is insufficient memory", "Could not allocate enough memory"]),
        ("JAVA_VERSION", "Java 与游戏或 Mod 的编译版本不匹配。", "检查游戏、加载器和 Mod 要求的 Java 版本。",
            ["UnsupportedClassVersionError", "Unsupported class file major version", "requires Java", "has been compiled by a more recent version"]),
        ("GRAPHICS_INIT", "游戏无法初始化图形环境。", "确认显卡驱动、OpenGL 支持和当前桌面环境。",
            ["Pixel format not accelerated", "does not appear to support OpenGL", "GLFW error 65542", "Couldn't set pixel format", "Failed to create window"]),
        ("MOD_DEPENDENCY", "加载器报告 Mod 缺失或版本冲突。", "检查必需前置和重复的 Mod，核对游戏与加载器版本。",
            ["Incompatible mods found", "Incompatibilities between mods:", " is incompatible with ", " is currently not installed", "Missing or unsupported mandatory dependencies", "ModResolutionException", "DuplicateModsFoundException", "Missing mandatory dependencies"]),
        ("MIXIN_FAILURE", "Mod 的 Mixin 应用失败。", "检查相关 Mod 和加载器版本，排查修改同一功能的 Mod。",
            ["MixinApplyError", "MixinTransformerError", "InjectionError", "InvalidMixinException", "Mixin apply failed"]),
        ("WORLD_GENERATION", "数据包加载、注册表或世界生成失败。", "检查数据包、世界生成 Mod 和整合包配置。",
            ["Failed to load registries", "Failed to load datapacks", "Errors in currently selected datapacks", "Exception generating new chunk", "Feature order cycle found"]),
        ("MOD_ENTRYPOINT", "Mod 初始化失败。", "检查相关 Mod 的配置、前置和版本。",
            ["Could not execute entrypoint", "ModLoadingException", "Failure message:", "Failed to create mod instance"]),
        ("CLASS_LINKAGE", "缺少运行所需的类或成员。", "检查缺失的库、前置及同名 Mod 的版本。",
            ["NoClassDefFoundError", "ClassNotFoundException", "NoSuchMethodError", "NoSuchFieldError"]),
        ("NATIVE_CRASH", "Java 虚拟机或本地库异常退出。", "核对 Java 架构、显卡驱动及本地库。",
            ["EXCEPTION_ACCESS_VIOLATION", "A fatal error has been detected", "UnsatisfiedLinkError"])
    ];

    internal JObject Analyze(string root, string reason, int pid, ModpackInfo info, string causeText) {
        // 加载错误页可以正常关闭并返回 0。此时只采信新目录内的崩溃报告，不能让普通日志警告覆盖终态。
        bool reportOnly = reason is "closed" or "timeout";
        if (!reportOnly && reason is not ("exited_early" or "client_error" or "loader_error")) return Fallback(reason);
        string console;
        lock (tail) console = string.Join("\n", tail);
        var sources = new[] {
            (Kind: "client", Text: causeText),
            (Kind: "crash_report", Text: CrashReport(root)),
            (Kind: "jvm", Text: Read(root, $"hs_err_pid{pid}.log", false)),
            (Kind: "process", Text: console),
            (Kind: "game_log", Text: Read(root, "logs/latest.log", true))
        };
        foreach (var source in sources) {
            if (source.Text.Length == 0 || (reportOnly && source.Kind != "crash_report")) continue;
            // 有的 Mod 在崩溃报告标题中直接给出初始化失败的项目，控制台可能还留有无关的 Mixin 警告。
            var failedId = source.Kind == "crash_report" ? Regex.Match(source.Text,
                @"(?im)^Description: Failed to initialize ([a-z0-9_-]{2,64})[ \t]*\r?$").Groups[1].Value : "";
            foreach (var rule in Rules) {
                int index = -1;
                foreach (var marker in rule.Markers) {
                    index = source.Text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (index >= 0) break;
                }
                if (rule.Code == "MOD_ENTRYPOINT") {
                    // NeoForge 可能先给出直接错误，再列出连锁失败。按出现顺序取第一条带 Mod ID 的明确原因。
                    // 只从该条紧跟的异常行判断是否缺类，跳过早先可选依赖的警告。
                    var entry = index < 0 ? Match.Empty : Regex.Match(source.Text,
                        @"\bModLoadingException:[ \t]+(?:Loading errors encountered:[ \t]*\r?\n[ \t]*-[ \t]+)?" +
                        @"[^\r\n]{0,512}?\(([a-z0-9_-]{2,64})\) " +
                        @"(?:encountered an error while dispatching|has failed to load correctly|has class loading errors)[^\r\n]*" +
                        @"(?:\r?\n[ \t]+(?:java\.lang\.RuntimeException:[ \t]+)?java\.lang\." +
                        @"(NoClassDefFoundError|ClassNotFoundException|NoSuchMethodError|NoSuchFieldError)(?=[:\r\n]|\z))?",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    var id = entry.Success ? entry.Groups[1].Value : index < 0 ? failedId : "";
                    if (id.Length != 0) {
                        var related = info.Files.Where(f => f.Category == "模组" && f.ModIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                            .Select(f => Path.GetFileName(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
                        var cause = entry.Groups[2].Success ? Rules.First(r => r.Code == "CLASS_LINKAGE") : rule;
                        if (entry.Success || related.Length > 0) return JObject.FromObject(new {
                            code = cause.Code, message = cause.Message, suggestion = cause.Advice, source = source.Kind, relatedMods = related
                        });
                    }
                }
                if (index < 0) continue;
                int start = Math.Max(0, index - 1200);
                var nearby = source.Text.Substring(start, Math.Min(3200, source.Text.Length - start));
                var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // 仅在报错附近匹配完整文件名或明确的 Mod 标识，避免把崩溃报告末尾的整个列表当成嫌疑项。
                foreach (var mod in info.Files) {
                    if (mod.Category != "模组") continue;
                    var name = Path.GetFileName(mod.Path);
                    if (MentionsFile(nearby, name) ||
                        mod.ModIds.Any(id => id.Length >= 2 && new[] { "from mod " + id + " ", "Mod ID: " + id + ",", "provided by '" + id + "'",
                            "(" + id + ") encountered an error while dispatching", "Failure message: Mod " + id + " ",
                            " is incompatible with " + id + " " }
                            .Any(tag => nearby.IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0))) files.Add(name);
                    if (files.Count == 5) break;
                }
                return JObject.FromObject(new { code = rule.Code, message = rule.Message, suggestion = rule.Advice, source = source.Kind, relatedMods = files });
            }
        }
        return Fallback(reason);
    }

    private static bool MentionsFile(string text, string name) {
        static bool Word(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '+';
        for (int start = 0; start < text.Length && name.Length > 0;) {
            int match = text.IndexOf(name, start, StringComparison.OrdinalIgnoreCase);
            if (match < 0) break;
            int end = match + name.Length;
            if ((match == 0 || !Word(text[match - 1])) && (end == text.Length || !Word(text[end]))) return true;
            start = end;
        }
        return false;
    }

    private static JObject Fallback(string reason) {
        var (code, message, suggestion) = reason switch {
            "shutdown_failed" => ("SHUTDOWN_FAILED", "游戏关闭时退出异常或未能正常停止。", "检查退出阶段的 Mod、存档写入和资源释放。"),
            "loader_error" => ("MOD_LOADING", "加载器显示了错误界面。", "检查加载器和 Mod 的版本兼容性，核对前置依赖。"),
            "client_error" => ("CLIENT_ERROR", "游戏执行测试操作时发生异常。", "核对加载器、世界配置和相关 Mod。"),
            "timeout" => ("TEST_TIMEOUT", "在时限内未确认目标状态。", "检查是否有加载阻塞、确认对话框或自定义界面。"),
            "unverified" => ("UNVERIFIED", "无法核实当前界面或新世界。", "请在游戏中手动验证，检查版本和自定义界面。"),
            "closed" => ("EARLY_CLOSE", "游戏在完成测试前关闭。", "确认是否手动关闭游戏或有 Mod 阻止启动。"),
            _ => ("UNKNOWN_CRASH", "游戏异常退出，未找到明确原因。", "请在独立实例中复现并检查完整崩溃报告。")
        };
        return JObject.FromObject(new { code, message, suggestion, source = "status", relatedMods = Array.Empty<string>() });
    }
}
