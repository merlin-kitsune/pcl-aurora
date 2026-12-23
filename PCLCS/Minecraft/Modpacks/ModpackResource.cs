using static PCLCS.ModpackPaths;

namespace PCLCS;

/// <summary>整合包管理页的一项资源。文件夹下的配置和素材只参与状态核对，不单独列出。</summary>
public sealed class ModpackResource {
    public string Path { get; }
    public string Category { get; }
    public string Status { get; }
    public string Source { get; }
    public string LocalPath { get; }
    public bool IsFolder { get; }
    public bool PlayerAdded { get; }
    public string? Sha1 { get; }
    public string? ProjectId { get; }
    public string? Platform { get; }
    public string? EmbeddedName { get; }
    public string? IconPath { get; }
    public string? Homepage { get; }

    internal static string? ResourcePath(string path, bool directory) {
        string category = ModpackPaths.Category(path);
        if (category == "模组") {
            if (directory || Protected(path)) return null;
            string name = EnabledName(path);
            return System.IO.Path.GetExtension(name).ToLowerInvariant() is ".jar" or ".zip" or ".litemod" ? path : null;
        }
        if (category is not ("数据包" or "资源包" or "光影包")) return null;
        int start = path.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)
            ? path.IndexOf('/', "saves/".Length) + "/datapacks/".Length
            : path.IndexOf('/') + 1;
        int end = path.IndexOf('/', start);
        if (end >= 0) return path.Substring(0, end);
        return directory || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    // 解压包可能已经被删除，需同时看原始清单和本地目录。缓存目录和设置文件不是资源。
    internal static bool IsResource(string root, string path, List<ModpackFile> files) {
        if (ModpackPaths.Category(path) == "模组") return true;
        if (files.Count > 0 && files[0].Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return true;
        if (files.Count == 0 && !Directory.Exists(At(root, path))) return true;
        if (ModpackPaths.Category(path) == "光影包") {
            string prefix = path + "/shaders/";
            return files.Any(f => f.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                Directory.Exists(At(root, path + "/shaders"));
        }
        string manifest = path + "/pack.mcmeta";
        return files.Any(f => f.Path.Equals(manifest, StringComparison.OrdinalIgnoreCase)) || File.Exists(At(root, manifest));
    }

    internal static string EnabledName(string path) =>
        path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
            ? System.IO.Path.ChangeExtension(path, null) : path;

    public string FileName => System.IO.Path.GetFileName(Path);
    public string Title {
        get {
            if (!string.IsNullOrWhiteSpace(EmbeddedName)) return EmbeddedName!;
            if (IsFolder) return FileName;
            string stem = System.IO.Path.GetFileNameWithoutExtension(Category == "模组" ? EnabledName(FileName) : FileName);
            return string.IsNullOrWhiteSpace(stem) ? FileName : stem;
        }
    }

    // 单项读取失败时仍显示文件名，不为未核实的内容分配项目地址。
    internal ModpackResource(string path, bool playerAdded) {
        Path = path;
        Category = ModpackPaths.Category(path);
        PlayerAdded = playerAdded;
        LocalPath = "";
        Status = "无法读取";
        Source = "本地";
    }

    internal ModpackResource(string root, string path, List<ModpackFile> files, ModNode.Reader reader, CancellationToken token)
        : this(path, files.Count == 0) {
        LocalPath = At(root, path);
        var first = files.FirstOrDefault();
        IsFolder = Directory.Exists(LocalPath) || (first != null && first.Path.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase));
        Source = first == null ? "本地" : first.Origin switch {
            "overrides" => "整合包内置", "client-overrides" => "客户端内置", _ => first.Origin
        };
        if (first?.DeclaredPath != null) Source += " · " + first.DeclaredPath;

        int selected = 0, found = 0;
        bool modified = false;
        foreach (var file in files) {
            token.ThrowIfCancellationRequested();
            // 曾经跳过的可选文件也可能已由玩家自行安装，需要核对实际内容。
            string actual = IsFolder ? At(root, file.Path) : LocalPath;
            bool exists = File.Exists(actual);
            if (!file.Selected && !exists) continue;
            selected++;
            if (!exists) continue;
            string? hash = HashFile(actual, file.Hash.Length);
            if (hash == null) continue;
            found++;
            modified |= !hash.Equals(file.Hash, StringComparison.OrdinalIgnoreCase);
            if (!IsFolder && hash.Length == 40) Sha1 = hash;
        }
        Status = first == null ? "玩家新增" : selected == 0 ? "未选可选项" : found == 0 ? "缺失" :
            modified || found < selected ? "本地修改" :
            Category == "模组" && EnabledName(path) != path ? "已停用" :
            files.All(f => f.Owned) ? "已安装" : "本地保留";
        // 同一路径的本地替换文件可能属于另一个项目，不能继续沿用旧包的项目链接。
        if (!IsFolder && !modified && first != null && first.Project.Length > 0 && first.Origin is "CurseForge" or "Modrinth") {
            Platform = first.Origin;
            ProjectId = first.Project;
            Source += $" · {first.Project} / {first.Release}";
        }
        if (!IsFolder && !File.Exists(LocalPath)) return;
        // 清单也允许仅声明 SHA-512 或 MD5，缓存和项目识别使用实际文件的 SHA-1。
        if (!IsFolder && Sha1 == null) Sha1 = HashFile(LocalPath);
        if (Category == "模组") {
            var node = reader.ReadHeader(LocalPath);
            if (node == null) return;
            if (node.DeclaredName != null) EmbeddedName = PackMetadata.FirstLine(node.DeclaredName);
            IconPath = node.Icon;
            Homepage = node.Homepage;
        } else {
            EmbeddedName = PackMetadata.ReadName(LocalPath, IsFolder);
        }
    }
}
