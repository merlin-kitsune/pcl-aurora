using System.Security.Cryptography;

namespace PCLCS;

// 安装记录独立于游戏组件清单。平台 ID 是发行记录的标识，不能用包内的 versionId 代替。
public sealed class ModpackSource {
    public string Platform { get; set; } = "";
    public string Project { get; set; } = "";
    public string Release { get; set; } = "";
    public string Version { get; set; } = "";
    public string Title { get; set; } = "";
    public string Website { get; set; } = "";
    [JsonIgnore] public bool Verified => Platform switch {
        "Modrinth" => Valid(Project, false) && Valid(Release, false),
        "CurseForge" => Valid(Project, true) && Valid(Release, true),
        _ => false
    };
    private static bool Valid(string id, bool numeric) => !string.IsNullOrEmpty(id) &&
        Regex.IsMatch(id, numeric ? @"\A[1-9][0-9]{0,15}\z" : @"\A[a-zA-Z0-9]{1,32}\z");
}

public sealed class ModpackFile {
    internal ModpackFile Clone() => (ModpackFile)MemberwiseClone();
    public string Path { get; set; } = "";
    public string Hash { get; set; } = "";
    [JsonIgnore] public string? ExpectedBefore { get; set; }
    public string? DeclaredPath { get; set; }
    public string Project { get; set; } = "";
    public string Release { get; set; } = "";
    public string Origin { get; set; } = "";
    public long Size { get; set; }
    public string[] ModIds { get; set; } = [];
    [JsonIgnore] public string ModId => ModIds.FirstOrDefault() ?? "";
    public bool Optional { get; set; }
    public bool Selected { get; set; } = true;
    // 仅有实际安装、内容与发行版匹配且未被玩家接管的文件才可自动移除。
    public bool Owned { get; set; }
    [JsonIgnore] public string? Entry { get; set; }
    [JsonIgnore] public string[] Urls { get; set; } = [];
    [JsonIgnore] public string Category => ModpackPaths.Category(Path);
    [JsonIgnore] public bool World => Path.StartsWith("saves/", StringComparison.OrdinalIgnoreCase);
}

public sealed class ModpackInfo {
    // 比较会调整落盘名称和归属，不能污染下一轮计算使用的原清单。
    internal ModpackInfo ForPreview() {
        var copy = (ModpackInfo)MemberwiseClone();
        copy.Files = Files.Select(file => file.Clone()).ToList();
        return copy;
    }

    public int Schema { get; set; } = 1;
    public string Format { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Author { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Game { get; set; } = "";
    public string Loader { get; set; } = "";
    public string LoaderVersion { get; set; } = "";
    public string ArchiveHash { get; set; } = "";
    public string? OriginHost { get; set; }
    public string? CustomUpdateUrl { get; set; }
    public string? RemoteETag { get; set; }
    public DateTime? RemoteLastModifiedUtc { get; set; }
    public DateTime InstalledUtc { get; set; } = DateTime.UtcNow;
    public ModpackSource? Source { get; set; }
    public List<ModpackFile> Files { get; set; } = [];
    [JsonIgnore] public bool HasCustomUpdateUrl => !string.IsNullOrWhiteSpace(CustomUpdateUrl);
    [JsonIgnore] public string FormatDisplay => Format == "Custom" ? "自建整合包" : Format;
    [JsonIgnore] public string DisplayVersion => Source?.Verified == true && !string.IsNullOrWhiteSpace(Source.Version) ? Source.Version : Version;
    [JsonIgnore] public string EnvironmentName => Game + (Loader.Length == 0 ? " · 原版" : $" · {Loader} {LoaderVersion}");
    [JsonIgnore] public string Archive { get; set; } = "";

    public const string RecordPath = "PCL/Modpack/manifest.json";
    public const string MetadataFileName = "pcl.modpack.json";
    private static readonly string[] CustomScanFolders = [
        "mods", "resourcepacks", "shaderpacks", "datapacks", "global_data_packs",
        "config", "defaultconfigs", "kubejs", "scripts", "openloader", "global_packs",
        "patchouli_books", "structures"
    ];
    public static ModpackInfo? Load(string root) {
        string file = ModpackPaths.At(root, RecordPath);
        if (!File.Exists(file)) return null;
        if (new FileInfo(file).Length > 64 * 1024 * 1024) throw new InvalidDataException("整合包安装记录过大。");
        var info = JsonConvert.DeserializeObject<ModpackInfo>(File.ReadAllText(file));
        if (info?.Schema != 1 || info.Format is not ("Modrinth" or "CurseForge" or "Custom") || info.Files == null || info.Loader == null || info.Game == null ||
            info.Files.Count > 170000 || info.Files.Any(f => f is { Project: null } or { Origin: null } or { ModIds: null }) ||
            info.Files.Any(f => f == null || ModpackPaths.Relative(f.Path) != f.Path || !ModpackPaths.IsDigest(f.Hash)) ||
            info.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != info.Files.Count)
            throw new InvalidDataException("无法读取整合包安装记录，请重新关联原包。");
        if (info.Format == "Custom" || info.Source?.Platform != info.Format || info.Source?.Verified != true) info.Source = null;
        string? url = info.CustomUpdateUrl?.Trim();
        info.CustomUpdateUrl = !string.IsNullOrEmpty(url) && ModpackArchive.ValidUrl(url) ? url : null;
        return info;
    }

    private void WriteAtomic(string root, bool replace) {
        string path = ModpackPaths.At(root, RecordPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try {
            File.WriteAllText(temp, JsonConvert.SerializeObject(this));
            if (replace && File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        } finally { File.Delete(temp); }
    }

    private static string? NormalizeUpdateUrl(string? raw) {
        string trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0) return null;
        if (!ModpackArchive.ValidUrl(trimmed)) throw new InvalidDataException("请输入不含账号密码的 HTTP 或 HTTPS 更新地址。");
        return trimmed;
    }

    public void Save(string root) {
        using var gate = ModpackStore.Lock(root, true);
        if (File.Exists(ModpackPaths.At(root, ModpackStore.Pending))) throw new IOException("请先恢复中断的整合包更新。");
        CustomUpdateUrl = NormalizeUpdateUrl(CustomUpdateUrl);
        WriteAtomic(root, replace: true);
    }

    /// <summary>将玩家自建实例转换为 Format="Custom" 的受托管整合包清单。</summary>
    public static ModpackInfo CreateFromInstance(string root, string name, string version, string game, string loader, string loaderVersion,
        string? author, string? summary, string? customUpdateUrl, CancellationToken token) {
        string trimmedName = (name ?? "").Trim();
        if (trimmedName.Length == 0) throw new InvalidDataException("请输入整合包名称。");
        string trimmedVersion = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
        string trimmedGame = (game ?? "").Trim();
        if (trimmedGame.Length == 0) throw new InvalidDataException("无法识别实例的 Minecraft 版本。");
        string normalizedLoader = (loader ?? "").Trim();
        if (normalizedLoader is not ("" or "Fabric" or "Forge" or "NeoForge")) throw new InvalidDataException("不支持的加载器类型：" + normalizedLoader);
        string? normalizedUrl = NormalizeUpdateUrl(customUpdateUrl);

        using var gate = ModpackStore.Lock(root, true);
        if (File.Exists(ModpackPaths.At(root, ModpackStore.Pending))) throw new IOException("请先恢复中断的整合包更新。");

        string fullRoot = Path.GetFullPath(root);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString())) fullRoot += Path.DirectorySeparatorChar;
        Enum.TryParse<ModLoaders>(normalizedLoader, out var preferred);
        var reader = new ModNode.Reader(preferred, token);
        var files = new List<ModpackFile>();

        foreach (string folder in CustomScanFolders) {
            token.ThrowIfCancellationRequested();
            string dirPath = ModpackPaths.At(root, folder);
            if (!Directory.Exists(dirPath)) continue;
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(dirPath));
            while (stack.Count > 0) {
                var currentDir = stack.Pop();
                if ((currentDir.Attributes & FileAttributes.ReparsePoint) != 0 || ModpackBackup.IsSnapshot(currentDir.FullName)) continue;
                IEnumerable<FileSystemInfo> entries;
                try { entries = currentDir.EnumerateFileSystemInfos(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (var entry in entries) {
                    token.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (entry is DirectoryInfo subDir) {
                        stack.Push(subDir);
                        continue;
                    }
                    var fileInfo = (FileInfo)entry;
                    if (!fileInfo.FullName.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    string relative = fileInfo.FullName.Substring(fullRoot.Length).Replace(Path.DirectorySeparatorChar, '/');
                    if (relative.StartsWith("PCL/", StringComparison.OrdinalIgnoreCase) ||
                        relative.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (ModpackPaths.Protected(relative)) continue;
                    if (relative.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) &&
                        (relative.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ||
                         relative.EndsWith(".old", StringComparison.OrdinalIgnoreCase))) continue;
                    string validated = ModpackPaths.Relative(relative);
                    string? hash;
                    try { hash = ModpackPaths.HashFile(fileInfo.FullName); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                    if (hash == null) continue;
                    if (files.Count >= 170000) throw new InvalidDataException("整合包文件数量超出上限。");
                    string[] modIds = [];
                    if (ModpackPaths.Category(validated) == "模组" &&
                        validated.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) {
                        try {
                            using var jar = File.OpenRead(fileInfo.FullName);
                            modIds = reader.ReadIds(jar);
                        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
                    }
                    files.Add(new ModpackFile {
                        Path = validated,
                        Hash = hash,
                        Size = fileInfo.Length,
                        Origin = "Custom",
                        Owned = true,
                        Selected = true,
                        ModIds = modIds
                    });
                }
            }
        }

        var info = new ModpackInfo {
            Schema = 1,
            Format = "Custom",
            Name = trimmedName,
            Version = trimmedVersion,
            Author = (author ?? "").Trim(),
            Summary = (summary ?? "").Trim(),
            Game = trimmedGame,
            Loader = normalizedLoader,
            LoaderVersion = normalizedLoader.Length == 0 ? "" : (loaderVersion ?? "").Trim(),
            CustomUpdateUrl = normalizedUrl,
            InstalledUtc = DateTime.UtcNow,
            Files = files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList()
        };
        info.WriteAtomic(root, replace: true);
        return info;
    }

    public static void Unlink(string root) {
        if (!Directory.Exists(Path.Combine(root, "PCL", "Modpack"))) return;
        using var gate = ModpackStore.Lock(root, false);
        if (File.Exists(ModpackPaths.At(root, ModpackStore.Pending))) throw new IOException("请先恢复中断的整合包更新。");
        string path = ModpackPaths.At(root, RecordPath);
        if (File.Exists(path)) File.Delete(path);
    }

    // 对导入旧包和首次安装逐项核实。不能把实例中恰好同名的其他文件认作发行版原件。
    public void Associate(string root, bool replace, CancellationToken token) => Associate(root, replace, token, null);

    internal void Associate(string root, bool replace, CancellationToken token, Action<int, int>? progress) {
        using var gate = ModpackStore.Lock(root, true);
        if (File.Exists(ModpackPaths.At(root, ModpackStore.Pending))) throw new IOException("请先恢复中断的整合包更新。");
        Enum.TryParse<ModLoaders>(Loader, out var preferred);
        var reader = new ModNode.Reader(preferred, token);
        int checkedCount = 0;
        progress?.Invoke(0, Files.Count);
        foreach (var f in Files) {
            token.ThrowIfCancellationRequested();
            var actual = ModpackPaths.At(root, f.Path);
            if (f.Category == "模组" && !File.Exists(actual)) {
                foreach (var suffix in new[] { ".disabled", ".old" }) {
                    var disabled = ModpackPaths.At(root, f.Path + suffix);
                    if (File.Exists(disabled)) { actual = disabled; break; }
                }
            }
            bool exists = File.Exists(actual);
            if (f.Optional) f.Selected = exists;
            f.Owned = exists && ModpackPaths.Matches(actual, f.Hash);
            if (f.Owned && f.Category == "模组" && f.ModId == "" && f.Path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) {
                using var jar = File.OpenRead(actual);
                f.ModIds = reader.ReadIds(jar);
            }
            progress?.Invoke(++checkedCount, Files.Count);
        }
        token.ThrowIfCancellationRequested();
        WriteAtomic(root, replace);
    }
}

internal static class ModpackPaths {
    internal static string Relative(string value) {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 1000 || value.Contains('\\') ||
            value.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith(" ") || p.EndsWith(".") ||
                p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(p, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("整合包路径无效：" + value);
        return value;
    }

    // 每次读写重新检查父级。不能顺着实例内部的目录联接向别的世界或实例写入。
    internal static string At(string root, string relative) {
        string path = Path.GetFullPath(root);
        foreach (string part in Relative(relative).Split('/')) {
            path = Path.Combine(path, part);
            try {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("整合包路径包含链接：" + relative);
            } catch (FileNotFoundException) { }
              catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    internal static bool IsDigest(string hash) => hash != null && hash.Length is 32 or 40 or 128 && hash.All(Uri.IsHexDigit);
    internal static string Hash(Stream input, int length = 40) {
        using HashAlgorithm h = length switch { 32 => MD5.Create(), 128 => SHA512.Create(), _ => SHA1.Create() };
        return BitConverter.ToString(h.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
    }
    internal static string? HashFile(string file, int length = 40) {
        try {
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Hash(stream, length);
        } catch (FileNotFoundException) { return null; }
          catch (DirectoryNotFoundException) { return null; }
    }
    internal static bool Matches(string path, string hash) => IsDigest(hash) &&
        string.Equals(HashFile(path, hash.Length), hash, StringComparison.OrdinalIgnoreCase);

    internal static string Category(string value) {
        string path = value.ToLowerInvariant();
        string[] parts = path.Split('/');
        if (parts.Length < 2) return "其他";
        return parts[0] switch {
            "mods" or "coremods" => "模组",
            "shaderpacks" => "光影包",
            "resourcepacks" or "texturepacks" or "global_resource_packs" => "资源包",
            "datapacks" or "global_data_packs" or "optional_data_packs" or "moonlight-global-datapacks" => "数据包",
            "saves" when parts.Length >= 4 && parts[2] == "datapacks" => "数据包",
            "saves" => "地图",
            "config" or "defaultconfigs" => "配置",
            "kubejs" or "scripts" or "openloader" or "global_packs" or "patchouli_books" or "structures" => "脚本与内容",
            _ => "其他"
        };
    }

    internal static bool Protected(string value) {
        if (Category(value) is "其他" or "地图") return true;
        string p = value.ToLowerInvariant();
        if (p.StartsWith("config/")) {
            // YOSBR 的 config 子目录是包内默认模板，仍按旧包哈希和冲突选择更新。
            // 启动器会直接修改 config/yosbr/options.txt，继续保护该文件和其他个人设置。
            if (p.StartsWith("config/yosbr/")) return !p.StartsWith("config/yosbr/config/");
            if (p.StartsWith("config/jei/world/") || p.StartsWith("config/worldedit/") ||
                p.StartsWith("config/spark/") || p.StartsWith("config/essential/") || p.StartsWith("config/xaero") ||
                p.StartsWith("config/journeymap/") || p.StartsWith("config/iris") || p.StartsWith("config/sodium") ||
                p.Contains("keybind") || p.Contains("keymap") || p.Contains("controls") || p.Contains("options") ||
                p.Contains("hotkey") || p.Contains("account") || p.Contains("favorite")) return true;
        }
        return p.StartsWith("shaderpacks/") && p.EndsWith(".zip.txt") ||
            p.StartsWith("kubejs/exported/") || p.StartsWith("kubejs/probe/") || p.StartsWith("mods/.connector/");
    }
}
