using System.IO.Compression;
using static PCLCS.ModpackPaths;

namespace PCLCS;

// 同卷暂存。发布日志前已完成所有备份，最后替换安装记录。恢复可在任意一步中断后重试。
public static class ModpackStore {
    public const string Folder = "PCL/Modpack/";
    public const string Pending = Folder + "pending.json";
    public const string Last = Folder + "last.json";
    public const string InstanceLast = Folder + "instance-last.json";
    private sealed record Change(string Path, string? Before, string? After);
    private sealed class Journal {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public bool InstanceOnly { get; set; }
        public List<Change> Items { get; set; } = [];
        public Dictionary<string, string> Saves { get; set; } = new();
        public string Work => Folder + "backup-" + Id + "/";
    }

    internal static FileStream Lock(string root, bool firstInstall = false) {
        string path = At(root, Folder + "update.lock");
        if (firstInstall && Directory.Exists(root)) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public static bool InUse(string root) {
        try {
            if (!Directory.Exists(Path.Combine(root, "PCL", "Modpack"))) return false;
            if (File.Exists(At(root, Pending))) return true;
            if (!File.Exists(At(root, Folder + "update.lock"))) return false;
            using var gate = Lock(root);
            return false;
        } catch (IOException) { return true; }
          catch (UnauthorizedAccessException) { return true; }
    }

    private static void Copy(Stream source, string dest, CancellationToken token, Action<int>? report = null) {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        int n;
        var buf = new byte[64 * 1024];
        while ((n = source.Read(buf, 0, buf.Length)) != 0) {
            token.ThrowIfCancellationRequested();
            output.Write(buf, 0, n);
            report?.Invoke(n);
        }
        output.Flush(true);
    }
    internal static void Copy(string source, string dest, CancellationToken token, Action<int>? report = null) {
        using var input = File.OpenRead(source);
        Copy(input, dest, token, report);
        // 游戏组件清单使用文件时间检查归属，备份和恢复必须保留原时间。
        File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source));
    }
    internal static IEnumerable<FileInfo> WorldFiles(string root, CancellationToken token) {
        string saves = At(root, "saves");
        try { _ = File.GetAttributes(saves); }
        catch (DirectoryNotFoundException) { yield break; }
        catch (FileNotFoundException) { yield break; }
        var folders = new Stack<DirectoryInfo>();
        folders.Push(new DirectoryInfo(saves));
        while (folders.Count > 0) {
            foreach (var entry in folders.Pop().EnumerateFileSystemInfos()) {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("存档含有链接，无法完整备份：" + entry.Name);
                if (entry is DirectoryInfo folder) folders.Push(folder);
                else yield return (FileInfo)entry;
            }
        }
    }
    private static void BackupSaves(string root, Journal log, CancellationToken token) {
        foreach (var entry in WorldFiles(root, token)) {
            var relative = entry.FullName.Substring(root.Length + 1).Replace(Path.DirectorySeparatorChar, '/');
            string source = At(root, relative);
            string file = At(root, log.Work + relative);
            Copy(source, file, token);
            string hash = HashFile(source) ?? throw new IOException("存档在备份时被移走：" + relative);
            if (hash != HashFile(file)) throw new IOException("存档备份校验失败：" + relative);
            log.Saves.Add(relative, hash);
        }
    }

    private static void CheckModIds(ModpackPlan plan, Journal log, CancellationToken token) {
        var additions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Enum.TryParse<ModLoaders>(plan.Target.Loader, out var preferred);
        var reader = new ModNode.Reader(preferred, token);
        void Check(string id, string path) {
            if (id.Length > 0 && additions.TryGetValue(id, out var other))
                throw new IOException($"模组 {id} 重复，请先处理冲突：{other}、{path}");
        }
        for (int i = 0; i < plan.Edits.Count; i++) {
            token.ThrowIfCancellationRequested();
            var edit = plan.Edits[i];
            if (edit.Next?.Category != "模组" || !edit.Path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            using var file = File.OpenRead(At(plan.Root, log.Work + i + ".new"));
            var ids = reader.ReadIds(file);
            if (ids.Length == 0) continue;
            edit.Next.ModIds = ids;
            foreach (string id in ids) {
                Check(id, edit.Path);
                additions.Add(id, edit.Path);
            }
        }
        string folder = At(plan.Root, "mods");
        if (additions.Count == 0 || !Directory.Exists(folder)) return;
        var edited = new HashSet<string>(plan.Edits.Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(folder, "*.jar")) {
            token.ThrowIfCancellationRequested();
            string relative = "mods/" + Path.GetFileName(path);
            if (edited.Contains(relative)) continue;
            using var file = File.OpenRead(At(plan.Root, relative));
            foreach (string id in reader.ReadIds(file)) Check(id, relative);
        }
    }

    public static string Apply(ModpackPlan plan, IDictionary<string, string> downloads, string? runtime,
        Action checkTarget, CancellationToken token, string? backupFolder = null, Action<string, long, long>? progress = null) {
        string root = plan.Root;
        checkTarget();
        if (!PathUtils.IsSame(PackDirectory.Resolve(root) ?? "", root)) throw new IOException("目标实例已移走。");
        using var gate = Lock(root, plan.InstanceOnly);
        string pending = At(root, Pending);
        if (File.Exists(pending)) throw new IOException("有未完成的更新，请先恢复。");
        if (plan.RuntimeChanged && string.IsNullOrEmpty(runtime)) throw new IOException("游戏组件尚未准备完成。");
        plan.CheckSpace();
        var log = new Journal { InstanceOnly = plan.InstanceOnly };
        var dir = At(root, log.Work.TrimEnd('/'));
        Directory.CreateDirectory(dir);
        string Stage() => At(root, log.Work + log.Items.Count + ".new");
        try {
            using var file = plan.InstanceOnly ? null : File.OpenRead(plan.Target.Archive);
            if (file != null) {
                if (Hash(file) != plan.Target.ArchiveHash) throw new IOException("预览后整合包已变化。");
                file.Position = 0;
            }
            using var zip = file == null ? null : new ZipArchive(file, ZipArchiveMode.Read);
            progress?.Invoke("暂存并校验资源", 0, plan.Edits.Count);
            foreach (var edit in plan.Edits) {
                token.ThrowIfCancellationRequested();
                if (edit.Next is { } next) {
                    if (next.Entry != null) {
                        using var input = zip?.GetEntry(next.Entry)?.Open() ?? throw new InvalidDataException("整合包缺少文件：" + next.Path);
                        Copy(input, Stage(), token);
                    } else Copy(downloads[next.Path], Stage(), token);
                    if (!Matches(Stage(), next.Hash)) throw new IOException("资源校验失败：" + next.Path);
                }
                log.Items.Add(new Change(edit.Path, edit.Before, edit.Next == null ? null : HashFile(Stage())));
                progress?.Invoke("暂存并校验资源", log.Items.Count, plan.Edits.Count);
            }
            progress?.Invoke("检查 Mod 关系", 0, 0);
            CheckModIds(plan, log, token);
            void Add(string path, Action<string> prepare) {
                prepare(Stage());
                log.Items.Add(new Change(path, HashFile(At(root, path)), HashFile(Stage())));
            }
            if (plan.RuntimeChanged) {
                var name = new DirectoryInfo(root).Name;
                foreach (var ext in new[] { ".jar", ".json" })
                    Add(name + ext, dest => Copy(At(runtime!, name + ext), dest, token));
            }
            if (plan.RuntimeChanged || plan.UpdatedComponents != null) {
                Add("PCL/config.json", dest => {
                    string old = At(root, "PCL/config.json");
                    var config = File.Exists(old) ? JObject.Parse(File.ReadAllText(old)) : new JObject();
                    if (plan.RuntimeChanged) {
                        var built = JObject.Parse(File.ReadAllText(At(runtime!, "PCL/config.json")));
                        config["MinecraftInstallManifest"] = built["MinecraftInstallManifest"] ?? throw new IOException("游戏组件清单缺失。");
                    } else config["MinecraftInstallManifest"] = plan.UpdatedComponents;
                    File.WriteAllText(dest, config.ToString());
                });
            }
            if (!plan.InstanceOnly) {
                plan.Target.InstalledUtc = DateTime.UtcNow;
                Add(ModpackInfo.RecordPath, dest => File.WriteAllText(dest, JsonConvert.SerializeObject(plan.Target)));
            }
            if (plan.InstanceOnly) {
                if (plan.HighRisk) BackupSaves(root, log, token);
            } else if (backupFolder != "" && (plan.HighRisk || backupFolder != null)) {
                ModpackBackup.Save(root, backupFolder ?? ModpackBackup.DefaultFolder(root), plan.BackupSize, token, progress);
            }
            progress?.Invoke("复核本地文件", 0, 0);
            plan.Validate(token);
            for (int i = 0; i < log.Items.Count; i++) {
                token.ThrowIfCancellationRequested();
                progress?.Invoke("准备回滚文件", i, log.Items.Count);
                var change = log.Items[i];
                if (change.Before == null) continue;
                var backup = At(root, log.Work + i + ".old");
                Copy(At(root, change.Path), backup, token);
                if (HashFile(backup) != change.Before) throw new IOException("备份时文件已改变：" + change.Path);
            }
            checkTarget();
            token.ThrowIfCancellationRequested();
            string journal = At(root, log.Work + "journal.json");
            using (var content = new MemoryStream(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(log)))) Copy(content, journal, token);
            Copy(journal, At(root, log.Work + "files.json"), token);
            string last = At(root, plan.InstanceOnly ? InstanceLast : Last);
            string? previous = File.Exists(last) ? File.ReadAllText(last) : null;
            File.Move(journal, pending);
            try {
                for (int i = 0; i < log.Items.Count; i++) {
                    token.ThrowIfCancellationRequested();
                    progress?.Invoke("写入并校验文件", i, log.Items.Count);
                    var change = log.Items[i];
                    string dest = At(root, change.Path);
                    if (HashFile(dest) != change.Before) throw new IOException("提交时文件已改变：" + change.Path);
                    // 只有原子移动实际发生，恢复阶段才有权改回这一项。
                    if (change.After == null) File.Move(dest, At(root, log.Work + i + ".removed"));
                    else {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        string staged = At(root, log.Work + i + ".new");
                        if (change.Before == null) File.Move(staged, dest);
                        else File.Replace(staged, dest, null);
                        if (HashFile(dest) != change.After) throw new IOException("写入校验失败：" + change.Path);
                    }
                }
                token.ThrowIfCancellationRequested();
                progress?.Invoke("提交更新记录", 0, 0);
                if (File.Exists(last)) File.Replace(pending, last, null);
                else File.Move(pending, last);
            } catch {
                void Status(string state) {
                    try { progress?.Invoke(state, 0, 0); } catch { /* 不允许进度监听器阻断还原 */ }
                }
                Status("正在还原");
                try {
                    Undo(root, log);
                    File.Delete(pending);
                    Status("已恢复");
                } catch {
                    Status("恢复受阻");
                    throw;
                }
                throw;
            }
            // 已发布新版本，历史备份清理失败不能触发回滚或误删最新备份。
            if (previous != null) {
                try { Retire(root, previous, log.Id); }
                catch (Exception) { /* 用户更改过、占用或无法读取的备份留在原处。 */ }
            }
            return dir;
        } catch {
            // 只有日志尚未发布或已完整回滚时才可以回收本次暂存。
            if (!File.Exists(pending)) {
                try { DeleteTemporary(dir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    // 只回收上一份记录中逐一列明且内容未变的文件。未知或后来修改的文件不动。
    private static void Retire(string root, string previous, string current) {
        var old = JsonConvert.DeserializeObject<Journal>(previous);
        if (old == null || (!old.InstanceOnly && old.Saves.Count > 0) || !Guid.TryParseExact(old.Id, "N", out _) || old.Id.Equals(current, StringComparison.OrdinalIgnoreCase)) return;
        string index = At(root, old.Work + "files.json");
        if (!File.Exists(index) || File.ReadAllText(index) != previous) return;
        var paths = new Dictionary<string, string>();
        for (int i = 0; i < old.Items.Count; i++) {
            if (old.Items[i].Before is not { } digest) continue;
            paths.Add(At(root, old.Work + i + ".old"), digest);
            if (old.Items[i].After == null) paths.Add(At(root, old.Work + i + ".removed"), digest);
        }
        foreach (var save in old.Saves) {
            if (!save.Key.StartsWith("saves/", StringComparison.Ordinal)) return;
            paths.Add(At(root, old.Work + save.Key), save.Value);
        }
        if (paths.Any(p => !Matches(p.Key, p.Value))) return;
        foreach (var path in paths.Keys) File.Delete(path);
        File.Delete(index);
        string dir = Path.GetDirectoryName(index)!;
        foreach (var path in paths.Keys.Select(Path.GetDirectoryName).Distinct().OrderByDescending(d => d.Length)) {
            string folder = path;
            while (folder.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) {
                Directory.Delete(folder);
                folder = Path.GetDirectoryName(folder)!;
            }
        }
        if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
    }

    internal static void DeleteTemporary(string dir) {
        var folder = new DirectoryInfo(dir);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return;
        foreach (var entry in folder.EnumerateFileSystemInfos()) {
            if (entry is DirectoryInfo) DeleteTemporary(entry.FullName);
            else entry.Delete();
        }
        folder.Delete();
    }

    public static string? BackupId(string root, bool instanceOnly) {
        string file = At(root, Pending);
        if (!File.Exists(file)) file = At(root, instanceOnly ? InstanceLast : Last);
        if (!File.Exists(file)) return null;
        var journal = JsonConvert.DeserializeObject<Journal>(File.ReadAllText(file));
        return journal?.InstanceOnly == instanceOnly ? journal.Id : null;
    }

    public static void Restore(string root, bool instanceOnly = false, string? expected = null) {
        root = PackDirectory.Resolve(root) ?? throw new IOException("实例目录不可用。");
        using var gate = Lock(root);
        string pending = At(root, Pending);
        string last = At(root, instanceOnly ? InstanceLast : Last);
        bool manual = !File.Exists(pending);
        string source = manual ? last : pending;
        var log = JsonConvert.DeserializeObject<Journal>(File.ReadAllText(source));
        if (log == null || !Guid.TryParseExact(log.Id, "N", out _) || log.Items.Count == 0 ||
            (!log.InstanceOnly && log.Items.Last().Path != ModpackInfo.RecordPath) ||
            ((manual || expected != null) && log.InstanceOnly != instanceOnly) || (expected != null && expected != log.Id)) throw new InvalidDataException("整合包备份记录无效。");
        var name = new DirectoryInfo(root).Name;
        for (int i = 0; i < log.Items.Count; i++) {
            var item = log.Items[i];
            if (Protected(item.Path) && item.Path != name + ".jar" && item.Path != name + ".json" &&
                item.Path != "PCL/config.json" && item.Path != ModpackInfo.RecordPath)
                throw new InvalidDataException("备份路径不属于此实例：" + item.Path);
            if (!Applied(root, log, i)) {
                if (manual) throw new IOException("备份提交标记缺失，已保留恢复记录：" + item.Path);
                continue;
            }
            string? now = HashFile(At(root, item.Path));
            if (now != item.After && (manual || now != item.Before))
                throw new IOException("更新后有文件发生变化，已保留备份。请先检查：" + item.Path);
            if (item.Before != null && HashFile(At(root, log.Work + i + ".old")) != item.Before)
                throw new IOException("备份校验失败：" + item.Path);
        }
        if (manual) File.Move(last, pending);
        Undo(root, log);
        File.Delete(pending);
    }

    // 替换/新增由 .new 的原子移走标识，删除由原文件移动到 .removed 标识。
    // 避免将尚未提交但被外部程序写成相同内容的文件当成本次写入。
    private static bool Applied(string root, Journal log, int index) =>
        log.Items[index].After == null ? File.Exists(At(root, log.Work + index + ".removed"))
            : !File.Exists(At(root, log.Work + index + ".new"));

    private static void Undo(string root, Journal log) {
        var errors = new List<Exception>();
        for (int i = log.Items.Count - 1; i >= 0; i--) {
            var item = log.Items[i];
            try {
                if (!Applied(root, log, i)) continue;
                string path = At(root, item.Path);
                string? current = HashFile(path);
                if (current == item.Before) continue;
                if (current != item.After) throw new IOException("文件被其他程序更改：" + path);
                if (item.Before == null) File.Delete(path);
                else {
                    string temp = At(root, log.Work + Guid.NewGuid().ToString("N") + ".restore");
                    Copy(At(root, log.Work + i + ".old"), temp, CancellationToken.None);
                    if (HashFile(temp) != item.Before) throw new IOException("备份损坏：" + path);
                    if (current == null) File.Move(temp, path);
                    else File.Replace(temp, path, null);
                }
            } catch (Exception ex) { errors.Add(ex); }
        }
        if (errors.Count > 0) throw new AggregateException("部分文件未能恢复，请保留备份并重新尝试：" + At(root, log.Work.TrimEnd('/')), errors);
    }
}
