namespace PCLCS;

public enum ModRelationGroup { Warning, Conflict, Dependency, Bundled, Impact }
public sealed record ModRelationRow(ModRelationGroup Group, string Title, string Detail, string FilePath, string SearchText);

/// <summary>从本地文件构建快照。解析、索引与文本整理都在工作线程完成。</summary>
public sealed class ModRelationReport {
    private readonly List<ModNode> _hosts = [];
    private readonly ModJarInJarIndex _index;
    private readonly List<ModRelationRow> _rows = [];
    public IReadOnlyList<ModRelationRow> Rows => _rows;
    public int FileCount => _hosts.Count;
    public int SkippedCount { get; }

    public ModRelationReport(IEnumerable<string> paths, string minecraft, ModLoaders loader, CancellationToken token,
            bool checkDuplicates = false) {
        var reader = new ModNode.Reader(loader, token);
        foreach (string path in paths) {
            if (reader.Read(path) is { } node) _hosts.Add(node);
        }
        token.ThrowIfCancellationRequested();
        SkippedCount = reader.Skipped.Count;
        _index = new ModJarInJarIndex(_hosts, minecraft);
        foreach (var name in reader.Skipped.Distinct()) {
            _rows.Add(new(ModRelationGroup.Warning, "无法完整解析", name, "", name));
        }
        if (checkDuplicates) {
            var declared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var host in _hosts.Where(h => h.State == ModNode.LocalFileStatus.Enabled)) {
                foreach (var id in host.DeclaredIds()) {
                    if (declared.TryGetValue(id, out var prior)) {
                        _rows.Add(new(ModRelationGroup.Conflict, "重复的 Mod ID · " + id, prior + " / " + host.FileName, host.FilePath, id));
                    } else declared[id] = host.FileName;
                }
            }
        }
        var providers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in _hosts) {
            foreach (var node in _index.GetLoadableEmbedded(host).Prepend(host)) {
                if (node.ModId != "") providers[node.ModId] = node.Display;
                foreach (var id in node.ProvidedIds) providers[id] = node.Display;
            }
        }
        foreach (var host in _hosts) {
            token.ThrowIfCancellationRequested();
            var active = new HashSet<ModNode>(_index.GetLoadableEmbedded(host));
            bool enabled = host.State == ModNode.LocalFileStatus.Enabled;
            string context = enabled ? host.FileName : "已禁用 · " + host.FileName;
            foreach (var mod in active.Prepend(host)) {
                string label = mod == host ? context : $"{context} › {mod.FileName}";
                foreach (var dep in ModJarInJarIndex.BuildOwnDependencies(mod, mod.DetectedLoader)) {
                    if (ModDependencyIds.IsPlatform(dep.DepId)) continue;
                    var status = _index.Analyze(mod, dep);
                    string state = status switch {
                        JijDepStatus.Installed => "已安装",
                        JijDepStatus.Disabled => "前置已禁用",
                        JijDepStatus.Bundled => "内嵌提供",
                        JijDepStatus.VersionMismatch => "版本不符",
                        _ => "缺少前置"
                    };
                    string versions = string.Join("、", _index.GetProviderVersions(mod, dep.DepId));
                    string detected = status == JijDepStatus.VersionMismatch && versions != "" ? $"（检测到 {versions}）" : "";
                    string title = $"{mod.Display} → {dep.DepId} {dep.Raw}".TrimEnd();
                    string detail = $"{(dep.Optional ? "可选 · " : "")}{state}{detected} · {label}";
                    providers.TryGetValue(dep.DepId, out var provider);
                    string search = $"{host.ModId} {host.Display} {mod.ModId} {mod.Version} {title} {detail} {provider}";
                    var row = new ModRelationRow(ModRelationGroup.Dependency, title, detail, host.FilePath, search);
                    _rows.Add(row);
                    if (enabled && !dep.Optional && status is JijDepStatus.Disabled or JijDepStatus.VersionMismatch or JijDepStatus.Missing) {
                        _rows.Add(row with { Group = ModRelationGroup.Warning });
                    }
                }
            }

            void Embedded(ModNode parent, string path) {
                foreach (var child in parent.EmbeddedMods) {
                    string location = $"{path} › {child.FileName}";
                    string state = child.ServerOnly ? "仅限服务端" : !enabled ? "宿主已禁用" : !active.Contains(child) ? "未选用或版本不符" :
                        _index.FabricVersionConflicts.ContainsKey(child.ModId) ? "内嵌版本要求冲突" : "当前实例使用";
                    string title = $"{parent.Display} › {child.Display} {child.Version}".TrimEnd();
                    string detail = $"{state} · {location}";
                    _rows.Add(new(ModRelationGroup.Bundled, title, detail, host.FilePath, $"{host.ModId} {parent.ModId} {child.ModId} {title} {detail}"));
                    Embedded(child, location);
                }
            }
            Embedded(host, host.FileName);
            if (enabled) {
                string title = $"{host.Display} {host.Version}".TrimEnd();
                string ids = string.Join(" ", active.Prepend(host).SelectMany(m => m.ProvidedIds.Prepend(m.ModId)));
                _rows.Add(new(ModRelationGroup.Impact, title, host.FileName, host.FilePath, $"{title} {host.FileName} {ids}"));
            }
        }
        foreach (var pair in _index.ForgeVersionConflicts) {
            string title = $"JarJar 版本要求冲突 · {pair.Key}";
            string detail = $"没有满足全部版本区间的内嵌文件。{string.Join("、", pair.Value)}";
            _rows.Add(new(ModRelationGroup.Conflict, title, detail, "", $"{title} {detail}"));
        }
        foreach (var pair in _index.FabricVersionConflicts) {
            string title = $"内嵌 {pair.Key} 的版本要求冲突";
            string detail = $"可用版本 {string.Join("、", pair.Value)} 均无法同时满足全部必需依赖。";
            _rows.Add(new(ModRelationGroup.Conflict, title, detail, "", $"{title} {detail}"));
        }
        foreach (var (a, b, hard) in _index.FindActiveConflicts()) {
            string title = $"{a.Display} 与 {b.Display}";
            string detail = $"{(hard ? "不兼容" : "不建议共存")} · {a.ModId} {a.Version} / {b.ModId} {b.Version}";
            _rows.Add(new(ModRelationGroup.Conflict, title, detail, a.FilePath.Split(new[] { "!/" }, StringSplitOptions.None)[0],
                $"{title} {detail} {a.FileName} {b.FileName}"));
        }
    }

    /// <summary>仅返回因本次移除而失去最后一个可用必需前置的文件。</summary>
    public string[] FindAffectedFiles(IEnumerable<string> removing) {
        var selected = new HashSet<string>(removing.Select(PathUtils.ForCompare), StringComparer.OrdinalIgnoreCase);
        return _index.FindAffected(_hosts.Where(m => selected.Contains(PathUtils.ForCompare(m.FilePath)))).Select(m => m.FilePath).ToArray();
    }
}
