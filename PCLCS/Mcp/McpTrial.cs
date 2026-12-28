using System.Diagnostics;
using System.IO.Compression;

namespace PCLCS;

// 只处理本次 PCL 自己生成、摘要不变的离线包。运行时由安装器在另一个目录生成。
public static class McpTrial {
    public static ModpackInfo Extract(string archive, string digest, string root, CancellationToken token) {
        using var stream = File.OpenRead(archive);
        if (!string.Equals(ModpackPaths.Hash(stream, 128), digest, StringComparison.Ordinal))
            throw new IOException("导出包已变化，请重新导出。");
        var info = ModpackArchive.Read(archive, _ => throw new InvalidDataException(), null, token);
        if (info.Format != "Modrinth" || info.Files.Count == 0 || info.Files.Any(f => f.Entry == null))
            throw new InvalidDataException("需要离线整合包。");
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var buffer = new byte[131072];
        foreach (var file in info.Files) {
            token.ThrowIfCancellationRequested();
            if (file.Path.Split('/')[0] is not ("mods" or "resourcepacks" or "datapacks" or "shaderpacks" or "global_data_packs" or "config" or "defaultconfigs") &&
                !McpExport.IsImportantFile(file.Path))
                throw new InvalidDataException("超出测试文件范围。");
            string path = ModpackPaths.At(root, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var input = zip.GetEntry(file.Entry!)!.Open();
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0) {
                    token.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, n);
                }
            }
            if (!ModpackPaths.Matches(path, file.Hash)) throw new IOException("资源还原校验失败。");
        }
        return info;
    }

    // Java 参数只来自 PCL 在独立目录新建的版本，忽略玩家自定义启动命令和身份信息。
    public static JObject Launch(string java, string root, string main, IEnumerable<string> args, string mode,
            ModpackInfo info, CancellationToken token, Action<string>? stage = null) {
        if (mode is not ("launch" or "menu" or "world")) throw new ArgumentOutOfRangeException(nameof(mode));
        bool probe = mode != "launch", world = mode == "world";
        string nonce = Guid.NewGuid().ToString("N");
        var command = new List<string> { "-Duser.home=" + root, "-Djava.io.tmpdir=" + root };
        if (probe) {
            const string file = "PclTrialAgent.jar";
            using var jar = typeof(McpTrial).Assembly.GetManifestResourceStream(@"Launch\McpTrialAgent.jar")
                ?? throw new InvalidDataException("缺少试启动组件。");
            using (var output = new FileStream(ModpackPaths.At(root, file), FileMode.CreateNew, FileAccess.Write)) jar.CopyTo(output);
            command.Add($"-javaagent:{file}={mode}:{nonce}:{info.Game}");
            using var options = new StreamWriter(new FileStream(ModpackPaths.At(root, "options.txt"), FileMode.CreateNew, FileAccess.Write));
            options.WriteLine("onboardAccessibility:false");
            options.WriteLine("pauseOnLostFocus:false");
            options.WriteLine("renderDistance:4");
            options.WriteLine("simulationDistance:5");
            options.WriteLine("maxFps:60");
        }
        command.AddRange(args);
        string Quote(string s) {
            if (s.Contains('"') || s.Any(char.IsControl) || s.Contains("\u0024{")) throw new InvalidDataException("测试版本含有不支持的启动参数。");
            return "\"" + s.TrimEnd(Path.DirectorySeparatorChar) + "\"";
        }
        var start = new ProcessStartInfo(java) {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            Arguments = string.Join(" ", command.Select(Quote)),
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.EnvironmentVariables.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "PATH", "PATHEXT", "COMSPEC", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.EnvironmentVariables[key] = value;
        foreach (var key in new[] { "APPDATA", "LOCALAPPDATA", "USERPROFILE", "TEMP", "TMP" }) start.EnvironmentVariables[key] = root;
        if (string.IsNullOrWhiteSpace(main)) throw new IOException("缺少游戏入口。");
        using var game = new Process { StartInfo = start };
        var diagnostics = new McpTrialDiagnostics();
        string prefix = "PCL/TRIAL/" + nonce + "/";
        int phase = 0, audio = 0, unsupported = 0, clientError = 0, streamsClosed = 0;
        int loaderError = 0, customTitle = 0, experimental = 0;
        var causes = new List<string>();
        void Inspect(object sender, DataReceivedEventArgs e) {
            if (e.Data is not { } line) {
                Interlocked.Increment(ref streamsClosed);
                return;
            }
            if (probe && line.StartsWith(prefix, StringComparison.Ordinal)) {
                var signal = line.Substring(prefix.Length);
                if (signal.StartsWith("CAUSE ", StringComparison.Ordinal)) {
                    lock (causes) {
                        if (causes.Count < 6) causes.Add(signal.Substring(0, Math.Min(signal.Length, 1030)));
                    }
                    return;
                }
                switch (signal) {
                    case "MENU": Interlocked.CompareExchange(ref phase, 1, 0); break;
                    case "CREATING" when world: Interlocked.CompareExchange(ref phase, 2, 1); break;
                    case "GENERATING" when world: Interlocked.CompareExchange(ref phase, 3, 2); break;
                    case "ENTERED" when world: Interlocked.CompareExchange(ref phase, 4, 3); break;
                    case "CUSTOM_TITLE" when phase == 0: Interlocked.Exchange(ref customTitle, 1); break;
                    case "EXPERIMENTAL" when world && phase == 3: Interlocked.Exchange(ref experimental, 1); break;
                    case "LOADER_ERROR": Interlocked.Exchange(ref loaderError, 1); break;
                    case "CLIENT_ERROR": Interlocked.Exchange(ref clientError, 1); break;
                    case "UNSUPPORTED": Interlocked.Exchange(ref unsupported, 1); break;
                }
                return;
            }
            if (line.Contains("Sound engine started") || line.Contains("OpenAL initialized") || line.Contains("atlas.png-atlas"))
                Interlocked.Exchange(ref audio, 1);
            diagnostics.Capture(line);
        }

        game.OutputDataReceived += Inspect;
        game.ErrorDataReceived += Inspect;
        token.ThrowIfCancellationRequested();
        game.Start();
        using var children = McpTrialChildren.Track(game);
        var watch = Stopwatch.StartNew();
        bool responding = false, forced = false;
        string outcome = "exited_early", current = "launch";
        int reached = 0;
        try {
            game.BeginOutputReadLine();
            game.BeginErrorReadLine();
            var stable = Stopwatch.StartNew();
            // 首次进入含 Mod 的实例，加载器可能要下载资源、编译光影或重建缓存。
            bool modded = info.Files.Any(file => file.Category == "模组");
            var deadline = TimeSpan.FromMinutes(!probe ? 3 : modded ? 10 : 5);
            while (!game.WaitForExit(250)) {
                token.ThrowIfCancellationRequested();
                bool window;
                try {
                    game.Refresh();
                    window = game.MainWindowHandle != IntPtr.Zero && game.Responding;
                } catch (InvalidOperationException) when (game.HasExited) {
                    // Java 可能在 WaitForExit 返回后、查询窗口前退出。仍需收尾并分析退出码和日志。
                    break;
                }
                responding |= window;
                int signal = Volatile.Read(ref phase);
                if (window && signal > reached) {
                    if (world && reached < 2 && signal >= 2) deadline = watch.Elapsed + TimeSpan.FromMinutes(5);
                    reached = signal;
                }
                string next = reached switch {
                    >= 3 => "world_enter",
                    >= 1 when world => "world_create",
                    _ when probe && responding => "menu",
                    _ => "launch"
                };
                if (next != current) stage?.Invoke(current = next);
                if (Volatile.Read(ref loaderError) != 0) { outcome = "loader_error"; break; }
                if (Volatile.Read(ref clientError) != 0) { outcome = "client_error"; break; }
                if (Volatile.Read(ref unsupported) != 0) { outcome = "unverified"; break; }
                if (watch.Elapsed >= deadline) { outcome = "timeout"; break; }
                if (probe) {
                    if (window && (world ? reached == 4 : reached == 1)) {
                        outcome = world ? "world_entered" : "menu_ready";
                        break;
                    }
                } else {
                    if (!window || Volatile.Read(ref audio) == 0) stable.Restart();
                    if (stable.Elapsed.TotalSeconds >= 10) { outcome = "window_ready"; break; }
                }
            }
        } finally {
            if (!game.HasExited) {
                try { game.CloseMainWindow(); } catch (InvalidOperationException) { }
                // 多维度整合包在退出时仍需保存区块、关闭地图和渲染线程。取消时保留短暂的退出宽限。
                var shutdown = Stopwatch.StartNew();
                while (!game.WaitForExit(250) && shutdown.ElapsedMilliseconds <
                    (token.IsCancellationRequested ? 5000 : world ? 60000 : 15000)) { }
                if (!game.HasExited) {
                    forced = true;
                    try { game.Kill(); } catch (InvalidOperationException) { }
                    if (!game.WaitForExit(5000)) throw new IOException("未能关闭测试游戏。");
                }
            }
            McpTrialChildren.Stop(children);
            SpinWait.SpinUntil(() => Volatile.Read(ref streamsClosed) == 2, 1500);
        }
        token.ThrowIfCancellationRequested();
        bool created = world && reached >= 3 && File.Exists(ModpackPaths.At(root, $"saves/PCL-{nonce}/level.dat"));
        if (outcome == "world_entered" && !created) outcome = "unverified";
        if (outcome is "window_ready" or "menu_ready" or "world_entered" && (game.ExitCode != 0 || forced))
            outcome = "shutdown_failed";
        bool passed = outcome is "window_ready" or "menu_ready" or "world_entered";
        string reason = outcome == "exited_early" && game.ExitCode == 0 ? "closed" : outcome;
        string causeText;
        lock (causes) causeText = string.Join(Environment.NewLine, causes);
        return JObject.FromObject(new {
            launch = outcome, passed, windowResponded = responding,
            menu = !probe ? "not_requested" : reached >= 1 ? "reached" : "unverified",
            world = !world ? "not_requested" : created && reached == 4 ? "entered" : created ? "created" : "unverified",
            titleScreen = reached < 1 ? "unverified" : customTitle != 0 ? "subclass" : "standard",
            experimentalConfirmed = experimental != 0,
            worldCreated = created, exitCode = game.ExitCode, forcedStop = forced,
            elapsedMs = watch.ElapsedMilliseconds, lastStage = current,
            diagnosis = passed ? null : diagnostics.Analyze(root, reason, game.Id, info, causeText)
        });
    }
}
