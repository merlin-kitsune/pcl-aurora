using static PCLCS.ModpackPaths;

namespace PCLCS;

public sealed record ModpackRow(string Path, string Category, string Status, string Source);

public sealed class ModpackChoice {
    internal record Key(bool Optional, string Path, string? From, string? Before, string? PriorHash, string Hash, string Project);
    internal Key Identity { get; }
    public string Path { get; }
    public string Reason { get; }
    public bool IsOptional => Identity.Optional;
    public bool Selected { get; set; }
    public bool Skipped => !Selected;
    public bool NewlyDetected { get; internal set; }
    internal bool Original { get; }
    public string ActionLabel => IsOptional ? "安装" : "采用新版";

    internal ModpackChoice(Key id, string path, string reason, bool selected) {
        Identity = id;
        Path = path;
        Reason = reason;
        Selected = Original = selected;
    }
}

public sealed class ModpackPlan {
    public string Root { get; }
    public ModpackInfo Current { get; }
    public ModpackInfo Target { get; }
    public bool RuntimeChanged { get; }
    public string Environment { get; }
    public ModpackVersionRelation VersionRelation { get; }
    public bool IsIdenticalArchive { get; }
    public bool HasEffectiveChanges => RuntimeChanged || Edits.Count > 0;
    public bool IsNoOpSameVersion => (IsIdenticalArchive || VersionRelation == ModpackVersionRelation.Same) && !HasEffectiveChanges;
    public List<ModpackRow> Rows { get; } = [];
    public List<ModpackChoice> Choices { get; } = [];
    public bool OfferWorldBackup { get; private set; }
    public bool ChoicesChanged => Choices.Any(x => x.Original != x.Selected);
    public List<string> Risks { get; } = [];
    public bool HighRisk => Risks.Count > 0;
    internal record Edit(string Path, string? Before, ModpackFile? Next, ModpackFile? Previous = null);
    internal List<Edit> Edits { get; } = [];
    internal string? RecordHash { get; }
    internal bool InstanceOnly { get; }

    // 单独修改加载器或资源时只记录本次授权的文件，绝不替换原整合包的归属清单。
    private ModpackPlan(string root, ModpackInfo target, bool runtime) {
        InstanceOnly = true;
        Root = PackDirectory.Resolve(root) ?? throw new IOException("实例目录不存在。");
        Target = Current = target;
        RecordHash = HashFile(At(Root, ModpackInfo.RecordPath));
        RuntimeChanged = runtime;
        Environment = target.EnvironmentName;
        var name = new DirectoryInfo(Root).Name;
        Observe(name + ".json");
        if (runtime) {
            Risks.Add("修改游戏加载器");
            Observe(name + ".jar");
            Observe("PCL/config.json");
        }
    }

    public static ModpackPlan ForInstance(string root, ModpackInfo target, bool runtime, CancellationToken token) {
        var plan = new ModpackPlan(root, target, runtime);
        if (runtime && target.Files.Count > 0) throw new InvalidOperationException();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in target.Files) {
            token.ThrowIfCancellationRequested();
            string path = Relative(item.Path);
            if (path.Split('/').Length != 2 || !seen.Add(path) || !IsDigest(item.Hash) ||
                ModpackResource.ResourcePath(path, false) != path || item.Entry != null)
                throw new InvalidDataException("资源清单含重复项或无效项。");
            string? before = null;
            if (item.DeclaredPath != null) {
                var old = Relative(item.DeclaredPath);
                if (old.Split('/').Length != 2 || !old.Split('/')[0].Equals(path.Split('/')[0], StringComparison.OrdinalIgnoreCase) ||
                    ModpackResource.ResourcePath(old, false) != old) throw new InvalidDataException("无效的更新目标。");
                before = plan.Observe(old) ?? throw new IOException("待更新文件不存在。");
                if (before != item.ExpectedBefore) throw new IOException("更新目标已改变。");
                if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase)) {
                    if (!seen.Add(old)) throw new IOException("重复的更新目标。");
                    plan.Edits.Add(new Edit(old, before, null));
                    before = null;
                }
                if (item.Category is "模组" or "数据包" && plan.Risks.Count == 0) plan.Risks.Add("游戏内容发生变化");
            }
            if (plan.Observe(path) != before) throw new IOException("已有同名文件。");
            if (item.Category == "模组") {
                var enabled = ModpackResource.EnabledName(path);
                foreach (var ext in new[] { "", ".disabled", ".old" }) {
                    var other = enabled + ext;
                    if (!plan.comparer.Equals(other, path) && plan.Observe(other) != null)
                        throw new IOException("目标存在启用或停用的同名 Mod。");
                }
            }
            plan.Edits.Add(new Edit(path, before, item));
        }
        if (plan.HighRisk) plan.WorldSize = ModpackStore.WorldFiles(plan.Root, token).Sum(f => f.Length);
        foreach (var path in plan.observed.Where(x => x.Value != null).Select(x => x.Key))
            plan.BackupSize += new FileInfo(At(plan.Root, path)).Length;
        return plan;
    }
    internal JObject? UpdatedComponents { get; private set; }
    private readonly Dictionary<string, int> counts = new();
    private readonly Dictionary<string, string?> observed = new(StringComparer.OrdinalIgnoreCase);
    private readonly StringComparer comparer = StringComparer.OrdinalIgnoreCase;

    private ModpackPlan(string root, ModpackInfo target, string environment, string? expectedVersion = null) {
        Root = PackDirectory.Resolve(root) ?? throw new IOException("实例目录不存在。");
        RecordHash = HashFile(At(Root, ModpackInfo.RecordPath)) ?? throw new InvalidOperationException("请先关联已安装的旧版整合包。");
        Current = ModpackInfo.Load(Root) ?? throw new InvalidOperationException("缺少旧版安装清单。");
        Target = target;
        if (Current.Format != "Custom" && Current.Format != target.Format || (Current.Source != null && target.Source != null &&
            Current.Source.Project != target.Source.Project)) throw new InvalidDataException("所选整合包来源与当前实例不同。");
        if (string.IsNullOrWhiteSpace(target.CustomUpdateUrl) && !string.IsNullOrWhiteSpace(Current.CustomUpdateUrl))
            target.CustomUpdateUrl = Current.CustomUpdateUrl;
        if (string.IsNullOrWhiteSpace(target.Author) && !string.IsNullOrWhiteSpace(Current.Author))
            target.Author = Current.Author;
        IsIdenticalArchive = !string.IsNullOrEmpty(Current.ArchiveHash) && !string.IsNullOrEmpty(target.ArchiveHash) &&
            string.Equals(Current.ArchiveHash, target.ArchiveHash, StringComparison.OrdinalIgnoreCase);
        VersionRelation = ModpackUpdateFeed.CompareVersion(target.DisplayVersion, Current.DisplayVersion, target.Game);
        if (VersionRelation == ModpackVersionRelation.Downgrade)
            Risks.Add($"整合包版本将降级：{Current.DisplayVersion} → {target.DisplayVersion}");
        string actualVersion = !string.IsNullOrWhiteSpace(target.Version) ? target.Version : target.DisplayVersion;
        if (!string.IsNullOrWhiteSpace(expectedVersion) &&
            !ModpackUpdateFeed.IsSameVersion(actualVersion, expectedVersion, target.Game))
            Risks.Add($"更新源声明版本（{expectedVersion}）与包内实际版本（{actualVersion}）不一致");
        if ((target.Source == null || Current.Source == null) && !string.Equals(Current.Name, target.Name, StringComparison.OrdinalIgnoreCase))
            Risks.Add("本地整合包名称不同，请确认这是同一项目的新版");
        Environment = environment;
        RuntimeChanged = !string.Equals(environment, Target.EnvironmentName, StringComparison.OrdinalIgnoreCase);
        if (RuntimeChanged) {
            Risks.Add("游戏或加载器变化：" + environment + " → " + target.EnvironmentName);
            var name = new DirectoryInfo(Root).Name;
            Observe(name + ".json");
            Observe(name + ".jar");
            Observe("PCL/config.json");
        }
    }

    public static ModpackPlan Create(string root, ModpackInfo target, string environment,
        Func<string, bool> optional, Func<string, bool> useNew, CancellationToken token,
        string? expectedVersion = null) {
        var plan = new ModpackPlan(root, target, environment, expectedVersion);
        plan.Compare(optional, useNew, token);
        return plan;
    }

    // UI 决定仅在本次更新内有效。键包含新旧映射和本地状态，不能把旧授权套在改名后的另一份文件上。
    public static ModpackPlan Review(string root, ModpackInfo archive, string environment,
        CancellationToken token, string? expectedVersion, ModpackPlan? previous) {
        previous?.Validate(token);
        var answers = previous?.Choices.ToDictionary(c => c.Identity, c => c.Selected) ?? new();
        var plan = new ModpackPlan(root, archive.ForPreview(), environment, expectedVersion);
        if (previous != null && plan.RecordHash != previous.RecordHash) throw new IOException("预览后整合包记录已改变。");
        plan.Compare(null, null, token, answers);
        if (previous != null)
            foreach (var choice in plan.Choices) choice.NewlyDetected = !answers.ContainsKey(choice.Identity);
        plan.OfferWorldBackup = plan.HighRisk && ModpackBackup.HasWorlds(plan.Root);
        previous?.Validate(token);
        return plan;
    }

    public bool RequiresConfirmationAfter(ModpackPlan previous) =>
        !Risks.SequenceEqual(previous.Risks) ||
        !Rows.SequenceEqual(previous.Rows) ||
        !Choices.Select(c => c.Identity).SequenceEqual(previous.Choices.Select(c => c.Identity));

    public long DownloadSize => Downloads.Sum(f => f.Size);
    public long BackupSize { get; private set; }
    public long WorldSize { get; private set; }
    public long StageSize => Edits.Sum(e => e.Next?.Size ?? 0);

    public void CheckSpace() {
        var volume = Path.GetPathRoot(Root)!;
        if (volume.Length != 3) return;
        long required = StageSize + BackupSize + (InstanceOnly ? WorldSize : 0);
        if (new DriveInfo(volume).AvailableFreeSpace < required)
            throw new IOException($"暂存与备份空间不足，至少需要 {required / (1024 * 1024) + 1} MB。");
    }

    private string? Observe(string path) {
        if (!observed.TryGetValue(path, out var hash)) observed[path] = hash = HashFile(At(Root, path));
        return hash;
    }
    public void RequireFile(string relative, string hash) {
        if (Observe(relative) != hash) throw new IOException("所需的本地前置已变化。");
    }
    internal void Validate(CancellationToken token) {
        if (RecordHash != HashFile(At(Root, ModpackInfo.RecordPath))) throw new IOException("整合包记录已改变，请重新预览。");
        foreach (var pair in observed) {
            token.ThrowIfCancellationRequested();
            if (pair.Value != HashFile(At(Root, pair.Key))) throw new IOException("预览后文件已变化：" + pair.Key);
        }
    }
    private bool Same(string path, string hash) => hash.Length == 40 ? Observe(path) == hash : Matches(At(Root, path), hash);

    private static string Disabled(string root, string path) {
        if (Category(path) != "模组") return "";
        foreach (var ext in new[] { ".disabled", ".old" })
            if (File.Exists(At(root, path + ext))) return ext;
        return "";
    }
    private void Changed(ModpackFile f, string status, string path) {
        string type = f.Category;
        counts.TryGetValue(type, out int count);
        counts[type] = count + 1;
        Rows.Add(new ModpackRow(path, type, status, f.Origin));
        if (f.World && !Risks.Contains("变更已有世界的数据包")) Risks.Add("变更已有世界的数据包");
        if (type == "模组" && status == "移除" && !Risks.Contains("移除旧版模组")) Risks.Add("移除旧版模组");
        if ((type is "数据包" or "脚本与内容" || Regex.IsMatch(path, "worldgen|world_generation|registry|dimension", RegexOptions.IgnoreCase))
            && !Risks.Contains("变更游戏内容、脚本或世界生成规则")) Risks.Add("变更游戏内容、脚本或世界生成规则");
    }
    private void Preserve(ModpackFile file, string reason) =>
        Rows.Add(new ModpackRow(file.Path, file.Category, "保留 · " + reason, file.Origin));

    private void Compare(Func<string, bool>? optional, Func<string, bool>? useNew, CancellationToken token,
        Dictionary<ModpackChoice.Key, bool>? decisions = null) {
        bool Choose(ModpackChoice.Key key, string path, string reason) {
            if (decisions == null) return (key.Optional ? optional! : useNew!)(path);
            decisions.TryGetValue(key, out bool selected);
            Choices.Add(new ModpackChoice(key, path, reason, selected));
            return selected;
        }
        // 其他实例可能把世界副本放到本实例的配置目录。旧清单也不能取得快照的所有权。
        // 同一轮比较仅检查每个目录一次，避免为每个文件重复探测祖先。
        var snapshots = new Dictionary<string, bool>(comparer);
        bool InSnapshot(string path) {
            int end = path.LastIndexOf('/');
            if (end < 0) return false;
            string folder = path.Substring(0, end);
            if (snapshots.TryGetValue(folder, out bool result)) return result;
            return snapshots[folder] = InSnapshot(folder) || ModpackBackup.IsSnapshot(At(Root, folder));
        }
        bool Excluded(string path) => Protected(path) || InSnapshot(path);

        var old = Current.Files.ToDictionary(f => f.Path, comparer);
        var targets = new HashSet<string>(Target.Files.Select(f => f.Path), comparer);
        static string Identity(ModpackFile f) {
            if (f.Project.Length > 0) return $"{f.Category}:{f.Origin}:{f.Project}";
            if (!string.IsNullOrWhiteSpace(f.ModId)) return "mod:" + f.ModId;
            return f.Category + ":hash:" + f.Hash;
        }
        var projects = Current.Files.Where(f => f.Category is "模组" or "资源包" or "光影包" &&
            !targets.Contains(f.Path) && !Excluded(f.Path)).ToLookup(Identity);
        var incoming = Target.Files.ToLookup(Identity);
        var previousMods = Current.Files.Where(f => !targets.Contains(f.Path) && f.Category == "模组" && !Excluded(f.Path))
            .ToLookup(f => f.ModId, comparer);
        var newMods = Target.Files.Where(f => f.Category == "模组").ToLookup(f => f.ModId, comparer);
        foreach (var next in Target.Files) {
            token.ThrowIfCancellationRequested();
            next.Owned = false;
            if (Protected(next.Path)) { Preserve(next, "个人设置或范围外"); continue; }
            old.TryGetValue(next.Path, out var prior);
            var key = Identity(next);
            if (prior == null && !next.World && next.Category is "模组" or "资源包" or "光影包" && incoming[key].Count() == 1 &&
                projects[key].Count() == 1) prior = projects[key].Single();
            if (prior == null && next.Category == "模组" && !string.IsNullOrEmpty(next.ModId) &&
                newMods[next.ModId].Count() == 1 && previousMods[next.ModId].Count() == 1)
                prior = previousMods[next.ModId].Single();
            if (prior != null) {
                if (!old.Remove(prior.Path)) throw new InvalidDataException("新版有多个文件与同一旧项匹配：" + prior.Path);
                if (prior.Hash == next.Hash && next.ModId == "") next.ModIds = prior.ModIds;
            }
            if (next.World && prior?.Owned != true) { Preserve(next, "未关联的世界"); continue; }
            if (next.Optional && !(prior?.Selected ?? Choose(
                new(true, next.Path, null, null, null, next.Hash, next.Project), next.Path, "新增可选文件"))) {
                next.Selected = false;
                continue;
            }
            // 未关联世界和未选可选项无需探测磁盘，尤其不能触碰共享存档联接。
            if (InSnapshot(next.Path)) { Preserve(next, "存档备份"); continue; }
            // 游戏选中状态引用原 ZIP 文件名，升级内容时保持磁盘名称不变。
            if (prior?.Owned == true && next.Category is "资源包" or "光影包" && !comparer.Equals(prior.Path, next.Path) &&
                prior.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && next.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                Observe(prior.Path) != null && Observe(next.Path) == null) {
                next.DeclaredPath = next.Path;
                next.Path = prior.Path;
            }
            var previousPath = prior?.Path ?? next.Path;
            string suffix = Disabled(Root, previousPath);
            if (suffix != "" && Observe(previousPath) != null)
                throw new IOException("存在启用及停用的同名模组，请先处理：" + previousPath);
            string from = previousPath + suffix, to = next.Path + suffix;
            bool moved = !comparer.Equals(from, to);
            var before = Observe(from);
            if (moved) {
                string local = next.Path + Disabled(Root, next.Path);
                if (Observe(local) != null || Observe(next.Path) != null || Observe(to) != null) {
                    if (before == null && Same(local, next.Hash) && (local == next.Path || Observe(next.Path) == null)) {
                        Preserve(next, "已由玩家更新");
                        continue;
                    }
                    throw new IOException("改名目标已被其他文件占用：" + next.Path);
                }
            }
            bool owned = prior?.Owned == true && Same(from, prior.Hash);
            if (!moved && before != null && Same(to, next.Hash)) {
                next.Owned = owned;
                continue;
            }
            if (!moved && prior?.Hash == next.Hash && prior.Selected) {
                Preserve(next, before == null ? "本地已删除" : "本地修改");
                continue;
            }
            bool conflict = !owned && (before != null || prior?.Selected == true);
            if (conflict && !Choose(new(false, to, from, before, prior?.Hash, next.Hash, next.Project),
                moved ? from + " → " + to : to, before == null ? "本地已删除" : prior == null ? "同名本地文件" : "本地已修改")) {
                if (moved && prior != null) {
                    next.DeclaredPath = next.Path;
                    next.Path = prior.Path;
                }
                Preserve(next, "玩家选择保留");
                continue;
            }
            if (prior != null && next.Category == "模组" && DifferentMod(prior, next))
                Risks.Add("替换为不同的模组：" + next.Path);
            next.Owned = true;
            if (moved && before != null) Edits.Add(new Edit(from, before, null));
            Edits.Add(new Edit(to, moved ? null : before, next, prior));
            Changed(next, before == null ? "新增" : "替换", moved ? from + " → " + to : to);
        }
        foreach (var prior in old.Values) {
            token.ThrowIfCancellationRequested();
            if (!prior.Selected || Protected(prior.Path)) continue;
            // 清单可记载未取得所有权的世界文件。它们不参与移除，不能探测共享存档。
            if (prior.Owned && InSnapshot(prior.Path)) continue;
            if (!prior.Owned || Disabled(Root, prior.Path) != "" || !Same(prior.Path, prior.Hash)) {
                Preserve(prior, "新版已移除，本地保留");
                continue;
            }
            Edits.Add(new Edit(prior.Path, Observe(prior.Path), null));
            Changed(prior, "移除", prior.Path);
        }
        if (Edits.Select(e => e.Path).Distinct(comparer).Count() != Edits.Count)
            throw new InvalidDataException("更新包含重复的文件变更。");
        int combined = 0;
        foreach (var type in new[] { "模组", "配置" }) {
            int total = Current.Files.Count(f => f.Selected && f.Category == type && !Excluded(f.Path));
            counts.TryGetValue(type, out int count);
            combined += count;
            if (count >= 15 || (count >= 3 && total > 0 && count * 10 >= total * 3)) Risks.Add($"变更 {count} 项{type}");
        }
        if (combined >= 20) Risks.Add($"模组与配置合计变更 {combined} 项");
        CheckComponents();
        var backups = Edits.Where(e => e.Before != null).Select(e => e.Path).Append(ModpackInfo.RecordPath);
        if (RuntimeChanged) {
            string name = new DirectoryInfo(Root).Name;
            backups = backups.Concat(new[] { name + ".json", name + ".jar", "PCL/config.json" });
        }
        if (!RuntimeChanged && UpdatedComponents != null) backups = backups.Append("PCL/config.json");
        foreach (string path in backups) {
            var file = new FileInfo(At(Root, path));
            if (file.Exists) BackupSize += file.Length;
        }
        if (decisions == null && HighRisk) WorldSize = ModpackStore.WorldFiles(Root, token).Sum(f => f.Length);
    }

    private static bool DifferentMod(ModpackFile previous, ModpackFile next) =>
        (previous.Project.Length > 0 && next.Project.Length > 0 && previous.Origin == next.Origin && previous.Project != next.Project) ||
        (next.ModIds.Length > 0 && previous.ModIds.Except(next.ModIds, StringComparer.OrdinalIgnoreCase).Any());

    // 远程条目有时只有文件哈希。下载后再读真实 ID，遇到跨来源改名必须重新预览。
    public bool IdentifyDownloads(IDictionary<string, string> downloads, CancellationToken token, ModpackInfo? original = null) {
        var declared = original?.Files.ToDictionary(f => f.Path, comparer);
        var byId = Current.Files.ToLookup(f => f.ModId, comparer);
        Enum.TryParse<ModLoaders>(Target.Loader, out var preferred);
        var reader = new ModNode.Reader(preferred, token);
        bool recheck = false;
        foreach (var edit in Edits) {
            if (edit.Next is not { Entry: null, Category: "模组" } file || !file.Path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;
            token.ThrowIfCancellationRequested();
            using var jar = File.OpenRead(downloads[file.Path]);
            file.ModIds = reader.ReadIds(jar);
            if (declared != null) declared[file.DeclaredPath ?? file.Path].ModIds = file.ModIds;
            if (edit.Previous != null && DifferentMod(edit.Previous, file)) recheck = true;
            if (file.ModId.Length > 0 && byId.Contains(file.ModId)) {
                var previous = byId[file.ModId].ToList();
                if (previous.Count == 1 && !comparer.Equals(previous[0].Path, file.Path) &&
                    (previous[0].Project.Length == 0 || previous[0].Project != file.Project || previous[0].Origin != file.Origin))
                    recheck = true;
            }
        }
        return recheck;
    }

    // 同一个文件只能有一个管理方。更新后由整合包接管的文件要从组件清单中移除。
    private void CheckComponents() {
        if (Observe("PCL/config.json") == null) return;
        var manifest = JObject.Parse(File.ReadAllText(At(Root, "PCL/config.json")))["MinecraftInstallManifest"] as JObject;
        if ((int?)manifest?["SchemaVersion"] > Versions.McInstallManifestVersion)
            throw new IOException("游戏组件记录来自更新的 PCL 版本，请先升级启动器。");
        if (manifest?["ManagedFiles"] is not JArray managed) return;
        var changed = new HashSet<string>(Edits.Select(e => e.Path), comparer);
        var claimed = new HashSet<string>(Target.Files.Where(f => f.Owned).Select(f => f.Path), comparer);
        foreach (var entry in managed.OfType<JObject>().ToList()) {
            string path = Relative((string?)entry["RelativePath"] ?? "");
            if (!changed.Contains(path) && !claimed.Contains(path)) {
                if (RuntimeChanged && (Observe(path) != null || Disabled(Root, path) != ""))
                    throw new IOException($"此实例另装了游戏组件 {path}，请先在「修改」中处理该组件，再迁移游戏或加载器。");
                continue;
            }
            if (RuntimeChanged) continue;
            var property = (string?)entry["Component"] switch {
                "OptiFine" => "OptiFineEntry", "OptiFabric" => "OptiFabricVersion", "FabricApi" => "FabricApiVersion", _ => ""
            };
            if (property != "" && manifest["Components"] is JObject components) components.Remove(property);
            entry.Remove();
            UpdatedComponents = manifest;
        }
    }

    public string Summary => string.Join("，", Rows.GroupBy(r => r.Status.Split(' ')[0]).Select(g => g.Key + " " + g.Count() + " 项"));
    public string Breakdown => string.Join("，", counts.Select(pair => $"{pair.Key} {pair.Value} 项"));
    public IEnumerable<ModpackFile> Downloads => Edits.Where(e => e.Next != null && e.Next.Entry == null).Select(e => e.Next!);

    // 展示清单以一个可安装资源为单位。升级、冲突处理和还原仍以完整文件清单为准。
    public static List<ModpackResource> Inventory(string root, ModpackInfo info, CancellationToken token) {
        var groups = new Dictionary<string, List<ModpackFile>>(StringComparer.OrdinalIgnoreCase);
        var declared = new HashSet<string>(info.Files.Select(f => f.Path), groups.Comparer);
        bool Exists(string path) {
            try { return File.Exists(At(root, path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
        foreach (var file in info.Files) {
            token.ThrowIfCancellationRequested();
            var path = ModpackResource.ResourcePath(file.Path, false);
            if (path == null) continue;
            // 启用文件优先。同名的 .old 可能是备份，清单明确列出的停用文件也不能合并。
            if (file.Category == "模组" && !Exists(path)) {
                string enabled = ModpackResource.EnabledName(path);
                foreach (var alternative in new[] { enabled, enabled + ".disabled", enabled + ".old" }) {
                    if (declared.Contains(alternative) || groups.ContainsKey(alternative) || !Exists(alternative)) continue;
                    path = alternative;
                    break;
                }
            }
            if (!groups.TryGetValue(path, out var files)) groups[path] = files = [];
            files.Add(file);
        }
        foreach (string folder in new[] { "mods", "resourcepacks", "shaderpacks", "datapacks", "global_data_packs" }) {
            string dir = At(root, folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos()) {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var path = ModpackResource.ResourcePath(folder + "/" + entry.Name, entry is DirectoryInfo);
                if (path == null || groups.ContainsKey(path)) continue;
                if (folder == "mods") {
                    string enabled = ModpackResource.EnabledName(path);
                    if (enabled != path && Exists(enabled)) continue;
                }
                groups[path] = [];
            }
        }
        Enum.TryParse<ModLoaders>(info.Loader, out var preferred);
        var reader = new ModNode.Reader(preferred, token);
        var result = new List<ModpackResource>();
        foreach (var pair in groups) {
            token.ThrowIfCancellationRequested();
            try {
                if (ModpackResource.IsResource(root, pair.Key, pair.Value))
                    result.Add(new ModpackResource(root, pair.Key, pair.Value, reader, token));
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                result.Add(new ModpackResource(pair.Key, pair.Value.Count == 0));
            }
        }
        return result;
    }
}
