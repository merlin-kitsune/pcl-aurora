namespace PCLCS;

// 只通过项目发行文件的原始摘要关联本地文件。文件名相似不代表同一个项目。
public sealed class McpChanges {
    public sealed record Local(string Relative, string Sha1, string Md5, string Suffix);
    private readonly Dictionary<string, Local> _mods = new(StringComparer.OrdinalIgnoreCase);
    public string Root { get; }
    public McpChanges(string root) => Root = McpContent.Root(root);
    public static string Folder(string kind) => kind switch {
        "mod" => "mods", "datapack" => "datapacks", "resourcepack" => "resourcepacks", "shader" => "shaderpacks",
        _ => throw new McpToolException("资源类型不支持。")
    };

    public Local Read(string kind, string file) {
        if (file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new McpToolException("请提供资源文件名。");
        string relative = Folder(kind) + "/" + file;
        if (ModpackResource.ResourcePath(relative, false) != relative) throw new McpToolException("请指定受支持的资源文件。");
        if (kind == "datapack" && File.Exists(ModpackPaths.At(Root, "global_data_packs/" + file))) {
            if (File.Exists(ModpackPaths.At(Root, relative))) throw new McpToolException("两个数据包目录均有同名文件，请先消除歧义。");
            relative = "global_data_packs/" + file;
        }
        return Describe(relative);
    }

    private Local Describe(string relative) {
        string file = Path.GetFileName(relative);
        string path = ModpackPaths.At(Root, relative);
        using var stream = File.OpenRead(path);
        string sha = ModpackPaths.Hash(stream);
        stream.Position = 0;
        return new Local(relative, sha, ModpackPaths.Hash(stream, 32), file.Substring(ModpackResource.EnabledName(file).Length));
    }

    public void IndexMods(McVersion version, CancellationToken token) {
        int prefix = new DirectoryInfo(Root).FullName.TrimEnd(Path.DirectorySeparatorChar).Length + 1;
        foreach (string path in McpContent.Mods(Root, version, token)) {
            var file = Describe(path.Substring(prefix).Replace(Path.DirectorySeparatorChar, '/'));
            _mods[file.Sha1] = _mods[file.Md5] = file;
        }
    }
    public Local? Match(string? hash) => hash != null && _mods.TryGetValue(hash, out var file) ? file : null;
    public static bool Matches(Local local, string? hash) => string.Equals(local.Sha1, hash, StringComparison.OrdinalIgnoreCase)
        || string.Equals(local.Md5, hash, StringComparison.OrdinalIgnoreCase);

    // 比较安装前后的必需依赖与冲突。已有的无关警告不会阻止其它 Mod 安装。
    public static void CheckRelations(string root, McVersion game, ModpackInfo info, Dictionary<string, string> staged, CancellationToken token) {
        var installed = McpContent.Mods(root, game, token).ToList();
        var replacing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<string>();
        foreach (var item in info.Files) {
            if (item.Category != "模组" || item.Path != ModpackResource.EnabledName(item.Path)) continue;
            if (item.DeclaredPath != null) replacing.Add(ModpackPaths.At(root, item.DeclaredPath));
            pending.Add(staged[item.Path]);
        }
        if (pending.Count == 0) return;
        IEnumerable<ModRelationRow> Issues(IEnumerable<string> files) =>
            new ModRelationReport(files, game.VanillaName, game.ModLoaders, token, checkDuplicates: true).Rows.Where(r =>
                r.Group == ModRelationGroup.Conflict || (r.Group == ModRelationGroup.Warning && r.FilePath.Length > 0));
        var before = new HashSet<(string, string)>(Issues(installed).Select(r => (r.FilePath, r.Title)));
        var issue = Issues(installed.Where(p => !replacing.Contains(p)).Concat(pending))
            .FirstOrDefault(r => !before.Contains((r.FilePath, r.Title)));
        if (issue != null) throw new McpToolException("安装会引入前置或兼容性问题，请先核对 Mod 关系。", "DEPENDENCY_CONFLICT");
    }

    public static string Relative(string kind, string file, Local? previous = null) {
        if (file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (kind == "mod" ? Path.GetExtension(file).ToLowerInvariant() is not (".jar" or ".litemod") :
             !file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            throw new McpToolException("文件扩展名与资源类别不一致。");
        string folder = previous == null ? Folder(kind) : previous.Relative.Split('/')[0];
        return ModpackPaths.Relative(folder + "/" + file);
    }
}
