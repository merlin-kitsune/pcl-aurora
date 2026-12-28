using System.IO.Compression;

namespace PCLCS;

/// <summary>服务只接受目录白名单和平台文件名。每次提交前重新检查实例和文件夹。</summary>
public static class McpContent {
    public static string Root(string folder) {
        var info = new DirectoryInfo(folder);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            info.Parent is null || (info.Parent.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new McpToolException("实例目录不可用或包含目录链接。");
        return PackDirectory.Resolve(folder) ?? throw new McpToolException("无法确认实例目录。");
    }

    public static string Destination(string root, string kind, string file) {
        string dir = kind switch {
            "mod" => "mods", "resourcepack" => "resourcepacks",
            "shader" => "shaderpacks", "datapack" => "datapacks",
            _ => throw new McpToolException("资源类型不支持直装。")
        };
        if (file.Length > 255 || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (kind == "mod" ? Path.GetExtension(file).ToLowerInvariant() is not (".jar" or ".litemod") :
                !file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            throw new McpToolException("文件扩展名与资源类别不一致。");
        string target = ModpackPaths.At(root, dir + "/" + file);
        if (File.Exists(target) || Directory.Exists(target) ||
            kind == "mod" && (File.Exists(target + ".disabled") || File.Exists(target + ".old")))
            throw new McpToolException("已有同名文件或停用的 Mod，请先在实例中处理。");
        return target;
    }

    // 与管理页一致，只查顶层和旧版 Forge 的版本子目录，不跟随目录联接。
    public static IEnumerable<string> Mods(string root, McVersion version, CancellationToken token) {
        var folders = new List<string> { "mods" };
        if (version.ModLoaders.HasFlag(ModLoaders.Forge) && version.Vanilla.Major < 13)
            folders.Add($"mods/1.{version.Vanilla.Major}.{version.Vanilla.Build}");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string dir in folders) {
            string path = ModpackPaths.At(root, dir);
            if (!Directory.Exists(path)) continue;
            foreach (var item in new DirectoryInfo(path).EnumerateFiles()) {
                token.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    ModpackResource.ResourcePath(dir + "/" + item.Name, false) == null) continue;
                string name = ModpackResource.EnabledName(item.Name);
                string key = dir + "/" + name;
                if (item.Name == name || !files.ContainsKey(key)) files[key] = item.FullName;
            }
        }
        return files.Values.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>在工作线程收集预览清单。仅发布确认时已存在的资源，排除账户、存档及启动器本身。</summary>
public sealed class McpExport {
    private enum FolderKind { Resource, Config, Important, KubeJs }
    private sealed record Source(string Relative, long Length, DateTime Modified);
    private readonly List<Source> _files = [];
    private readonly string _folder;
    private readonly string _physical;
    public int Count => _files.Count;
    public int SkippedKubeJs { get; private set; }
    public long Bytes => _files.Sum(f => f.Length);
    public string Summary => string.Join("、", _files.GroupBy(f => f.Relative.Split('/')[0])
        .Select(g => $"{g.Key} × {g.Count()}"));

    public McpExport(string folder, McVersion version, string preset, CancellationToken token) {
        _folder = folder;
        _physical = McpContent.Root(folder);
        foreach (string path in McpContent.Mods(folder, version, token)) {
            string relative = path.Substring(new DirectoryInfo(folder).FullName.TrimEnd(Path.DirectorySeparatorChar).Length + 1).Replace(Path.DirectorySeparatorChar, '/');
            if (ModpackResource.EnabledName(relative) == relative) Add(relative);
        }
        if (preset == "mods") return;
        if (preset == "configured") {
            IncludeFolder("config", FolderKind.Config, token);
            IncludeFolder("defaultconfigs", FolderKind.Config, token);
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos()) {
                token.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo) {
                    string name = entry.Name.ToLowerInvariant();
                    // 同时属于“重要数据”和“资源”的目录只枚举一次，保留解压数据包的标准目录和文件类型。
                    if (name is "datapacks" or "global_data_packs" || !ModpackExportRules.IsImportant(name + "/") ||
                        IsBackup(name) || name.Contains("backup") || name.Contains("cache")) continue;
                    IncludeFolder(entry.Name, entry.Name.StartsWith("kubejs", StringComparison.OrdinalIgnoreCase)
                        ? FolderKind.KubeJs : FolderKind.Important, token);
                } else if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden)) == 0 &&
                           ModpackExportRules.IsImportant(entry.Name)) {
                    IncludeData((FileInfo)entry, entry.Name, false);
                }
            }
        }
        foreach (string dir in new[] { "resourcepacks", "shaderpacks", "datapacks", "global_data_packs" }) {
            string path = ModpackPaths.At(folder, dir);
            if (!Directory.Exists(path)) continue;
            var directory = new DirectoryInfo(path);
            if ((directory.Attributes & FileAttributes.Hidden) != 0 || ModpackBackup.IsSnapshot(path)) continue;
            foreach (var item in directory.EnumerateFiles()) {
                token.ThrowIfCancellationRequested();
                if (!item.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
                    item.Name.Equals("PCL2 Skin.zip", StringComparison.OrdinalIgnoreCase) ||
                    item.Name.Equals("Quark Programmer Art.zip", StringComparison.OrdinalIgnoreCase) ||
                    item.Name.StartsWith("+ EuphoriaPatches_", StringComparison.OrdinalIgnoreCase) ||
                    (item.Attributes & (FileAttributes.Hidden | FileAttributes.ReparsePoint)) != 0) continue;
                Add(dir + "/" + item.Name);
            }
            foreach (var sub in directory.EnumerateDirectories()) {
                token.ThrowIfCancellationRequested();
                string pack = dir + "/" + sub.Name;
                if ((sub.Attributes & FileAttributes.ReparsePoint) == 0 && ModpackResource.IsResource(folder, pack, []))
                    IncludeFolder(pack, FolderKind.Resource, token);
            }
        }
    }

    private static bool SensitiveName(string name) => Regex.IsMatch(name,
        "account|secret|session|token|passw|credential|private|apikey|api[-_]key|webhook|passwd|pwd");

    private static bool IsBackup(string name) =>
        Regex.IsMatch(name, @"(?:^|[._ -])backups?(?:$|[._ -]|[0-9])|\.(?:old|bak|disabled)$");

    // 重要数据和配置的入口由手动页默认规则决定。MCP 只允许包内资源和配置，不分发可执行程序。
    private static bool BinaryAsset(string ext) => ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or
        ".ogg" or ".wav" or ".ttf" or ".otf" or ".nbt" or ".zip";

    private static bool DataExtension(string ext) => BinaryAsset(ext) || ext is
        ".json" or ".json5" or ".jsonc" or ".toml" or ".cfg" or ".properties" or ".yml" or ".yaml" or ".ini" or
        ".snbt" or ".mcmeta" or ".mcfunction" or ".lang" or ".js" or ".zs" or ".txt" or ".md" or ".xml" or
        ".vsh" or ".fsh" or ".glsl" or ".obj" or ".mtl" or ".csv";

    internal static bool IsImportantFile(string path) => ModpackExportRules.IsImportant(path) &&
        DataExtension(Path.GetExtension(path).ToLowerInvariant());

    // kubejs* 允许带后缀的目录。保护规则判断时按相同的子目录处理，不改变归档中的原路径。
    private static string KubePath(string child) => "kubejs" + child.Substring(child.IndexOf('/'));

    private void IncludeData(FileInfo entry, string child, bool kube) {
        string ext = entry.Extension.ToLowerInvariant();
        if (!DataExtension(ext)) return;
        if (!BinaryAsset(ext) && (entry.Length > 4 * 1024 * 1024 || SensitiveText(child, kube))) {
            if (kube) SkippedKubeJs++;
            return;
        }
        Add(child);
    }

    private void IncludeFolder(string relative, FolderKind kind, CancellationToken token) {
        string path = ModpackPaths.At(_folder, relative);
        var directory = new DirectoryInfo(path);
        if (!directory.Exists || ModpackBackup.IsSnapshot(path)) return;
        if ((directory.Attributes & FileAttributes.Hidden) != 0) return;
        // 通配规则匹配的入口与子目录使用相同的隐私筛选和提示，隐藏目录和快照不参与计数。
        if (!relative.Contains('/') && SensitiveName(relative.ToLowerInvariant())) {
            if (kind == FolderKind.KubeJs) SkippedKubeJs++;
            return;
        }
        foreach (var entry in directory.EnumerateFileSystemInfos()) {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden)) != 0 ||
                entry.Name.StartsWith(".", StringComparison.Ordinal)) continue;
            string child = relative + "/" + entry.Name;
            if (kind == FolderKind.Resource && relative.Count(c => c == '/') == 1 && entry.Name.ToLowerInvariant() is not
                    ("assets" or "data" or "shaders" or "pack.mcmeta" or "pack.png")) continue;
            string name = entry.Name.ToLowerInvariant();
            bool kube = kind == FolderKind.KubeJs;
            if (name is "saves" or "backups" or "screenshots" or "logs" or "pcl" or "level.dat") continue;
            if (kind != FolderKind.Resource && (IsBackup(name) || name is "node_modules" or "cache" or "web_server.json"
                or "jsconfig.json" or "tsconfig.json" or "log4j2.xml" or "hmclversion.cfg" ||
                entry is FileInfo && !DataExtension(entry.Extension.ToLowerInvariant()))) continue;
            if (kind is (FolderKind.KubeJs or FolderKind.Important) &&
                !ModpackExportRules.IsImportant(child + (entry is DirectoryInfo ? "/" : ""))) continue;
            if (kind == FolderKind.Config && entry is FileInfo && !ModpackExportRules.IsSetting(child)) continue;
            if (entry.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
                kind is (FolderKind.Config or FolderKind.KubeJs) &&
                !child.StartsWith("config/openloader/packs/", StringComparison.OrdinalIgnoreCase)) continue;
            string policyPath = kube ? KubePath(child) : child;
            bool config = kind == FolderKind.Config || policyPath.StartsWith("kubejs/config/", StringComparison.OrdinalIgnoreCase);
            // NeoForge/Forge 的 <modid>-server.toml 等属于 Mod 默认值；服务器列表等个人文件仍排除。
            bool serverDefaults = config && entry is FileInfo && Regex.IsMatch(name, @"-server\.(toml|snbt|json5?|jsonc|cfg|properties|yaml|yml)$");
            if (SensitiveName(name) || entry.Extension.ToLowerInvariant() is ".key" or ".pfx" or ".pem" or ".p12" or ".kdbx" ||
                config && (ModpackPaths.Protected(policyPath) || Regex.IsMatch(name,
                    "auth|profile|chat|user|mapcache|backup|cache|history|keybind|options|journeymap|xaero|worldedit|^essential(?:$|[._-])") ||
                    !serverDefaults && name.Contains("server"))) {
                if (kube) SkippedKubeJs++;
                continue;
            }
            if (entry is DirectoryInfo) {
                IncludeFolder(child, kind, token);
            } else if (kind != FolderKind.Resource) {
                IncludeData((FileInfo)entry, child, kube);
            } else if (entry.Extension.ToLowerInvariant() is not (".exe" or ".bat" or ".cmd" or ".ps1" or ".dll" or ".jar" or ".lnk"))
                Add(child);
        }
    }

    private bool SensitiveText(string child, bool kube) {
        string text = File.ReadAllText(ModpackPaths.At(_folder, child));
        if (Regex.IsMatch(text, @"\bauth\b", RegexOptions.IgnoreCase)) return true;
        // 脚本中的完整物品 ID（如 'example:gold_token'）不代表登录令牌。配置文件仍做全文筛选。
        bool gameContent = kube
            ? !KubePath(child).StartsWith("kubejs/config/", StringComparison.OrdinalIgnoreCase) &&
              !KubePath(child).Equals("kubejs/package.json", StringComparison.OrdinalIgnoreCase)
            : ModpackExportRules.IsImportant(child) || child.StartsWith("config/openloader/packs/", StringComparison.OrdinalIgnoreCase);
        if (gameContent)
            text = Regex.Replace(text, @"(['""])([a-z0-9_.-]+:[a-z0-9_./-]+_)token\1", "$1$2$1");
        return Regex.IsMatch(text, "bearer |token|api.?key|passw|pwd|credential|account|secret|webhook|private.key|authorization|sessionid", RegexOptions.IgnoreCase);
    }

    private void Add(string relative) {
        var info = new FileInfo(ModpackPaths.At(_folder, relative));
        _files.Add(new(relative, info.Length, info.LastWriteTimeUtc));
    }

    public string Save(string target, JObject index, CancellationToken token, Action<double> progress) {
        string temp = Path.Combine(Path.GetDirectoryName(target)!, Guid.NewGuid().ToString("N") + ".pcltmp");
        bool created = false;
        try {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                created = true;
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, false, Encoding.UTF8);
                using (var writer = new StreamWriter(archive.CreateEntry("modrinth.index.json").Open(), new UTF8Encoding(false)))
                    writer.Write(index.ToString(Formatting.Indented));
                byte[] buffer = new byte[131072];
                long total = Math.Max(1, Bytes), written = 0;
                foreach (Source file in _files) {
                    token.ThrowIfCancellationRequested();
                    if (_physical != McpContent.Root(_folder)) throw new IOException("实例目录已变化。");
                    var path = ModpackPaths.At(_folder, file.Relative);
                    using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (source.Length != file.Length || File.GetLastWriteTimeUtc(path) != file.Modified)
                        throw new IOException("资源已变化，请重新导出。");
                    using var entry = archive.CreateEntry("overrides/" + file.Relative, CompressionLevel.Fastest).Open();
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0) {
                        token.ThrowIfCancellationRequested();
                        entry.Write(buffer, 0, read);
                        written += read;
                        progress((double)written / total);
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            string digest = ModpackPaths.HashFile(temp, 128) ?? throw new IOException("导出文件丢失。");
            token.ThrowIfCancellationRequested();
            File.Move(temp, target);
            created = false;
            return digest;
        } finally {
            if (created) File.Delete(temp);
        }
    }
}
