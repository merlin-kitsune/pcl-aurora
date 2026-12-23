namespace PCLCS;

public static class McpInventory {
    // 列表只读取顶层名称。完整性检查由另一个工具按需执行，不为翻页计算所有 Mod 的哈希。
    public static IEnumerable<JObject> List(string root, string? kind, CancellationToken token) {
        (string kind, string folder)[] locations = [
            ("mod", "mods"), ("datapack", "datapacks"), ("datapack", "global_data_packs"),
            ("resourcepack", "resourcepacks"), ("shader", "shaderpacks")
        ];
        foreach (var location in locations) {
            if (kind != null && kind != location.kind) continue;
            string dir = ModpackPaths.At(root, location.folder);
            if (!Directory.Exists(dir)) continue;
            var entries = new List<FileSystemInfo>();
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos()) {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) entries.Add(entry);
            }
            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)) {
                token.ThrowIfCancellationRequested();
                bool folder = entry is DirectoryInfo;
                var path = ModpackResource.ResourcePath(location.folder + "/" + entry.Name, folder);
                if (path == null || folder && !ModpackResource.IsResource(root, path, [])) continue;
                yield return JObject.FromObject(new {
                    kind = location.kind, file = entry.Name, directory = folder,
                    disabled = location.kind == "mod" && ModpackResource.EnabledName(path) != path
                });
            }
        }
    }
}
