using System.Security.Cryptography;

namespace PCLCS;

/// <summary>
/// MC 版本安装清单及 PCL 管理文件清单。
/// </summary>
/// <param name="SchemaVersion"> 清单格式版本；无版本的旧清单为 0。</param>
/// <param name="Components"> 安装目标及受管理组件版本。</param>
/// <param name="LastModifiedUtc"> 最后修改时间（UTC）。</param>
/// <param name="ManagedFiles"> 受管理文件；没有文件时为空列表。</param>
public record McInstallManifest(int SchemaVersion, McComponents Components, DateTime LastModifiedUtc, IReadOnlyList<McInstallManifest.ManagedFile> ManagedFiles) {
    private static readonly Lazy<Dictionary<string, string>> OptiFineHashMap = new(LoadOptiFineHashes, isThreadSafe: true);

    public static int OptiFineHashCount => OptiFineHashMap.Value.Count;

    private static Dictionary<string, string> LoadOptiFineHashes() {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var assembly = typeof(McInstallManifest).Assembly;
        string? resName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.Equals(@"Minecraft\OptiFineHashes.json", StringComparison.OrdinalIgnoreCase) ||
                                 n.EndsWith("OptiFineHashes.json", StringComparison.OrdinalIgnoreCase));
        if (resName == null) return map;
        using var stream = assembly.GetManifestResourceStream(resName);
        if (stream == null) return map;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var json = JObject.Parse(reader.ReadToEnd());
        foreach (var prop in json.Properties()) {
            if (prop.Value.Type == JTokenType.String) {
                map[prop.Name] = prop.Value.ToString();
            }
        }
        return map;
    }

    private static string? ComputeSha1Safe(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sha1 = SHA1.Create();
            return BitConverter.ToString(sha1.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>
    /// 从 OptiFine 原始文件名（如 OptiFine_1.12.2_HD_U_G5.jar）中校验 MC 版本并提取 OptiFine 版本号（如 G5）。
    /// </summary>
    public static string? ParseOptiFineOriginalName(string? originalName, string? vanillaName) {
        if (string.IsNullOrWhiteSpace(originalName) || string.IsNullOrWhiteSpace(vanillaName)) return null;
        string stem = originalName!.Trim();
        if (stem.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - 4);
        string withoutPrefix = stem;
        if (withoutPrefix.StartsWith("preview_", StringComparison.OrdinalIgnoreCase)) withoutPrefix = withoutPrefix.Substring(8);
        if (!withoutPrefix.StartsWith("OptiFine_", StringComparison.OrdinalIgnoreCase)) return null;
        withoutPrefix = withoutPrefix.Substring(9);
        int hdIndex = withoutPrefix.IndexOf("_HD_", StringComparison.OrdinalIgnoreCase);
        if (hdIndex <= 0) return null;
        string mcPart = withoutPrefix.Substring(0, hdIndex);
        bool matchesMc = string.Equals(mcPart, vanillaName, StringComparison.OrdinalIgnoreCase) ||
                         (mcPart.EndsWith(".0", StringComparison.Ordinal) &&
                          string.Equals(mcPart.Substring(0, mcPart.Length - 2), vanillaName, StringComparison.OrdinalIgnoreCase));
        if (!matchesMc) return null;
        string extracted = stem.AfterLast("HD_").AfterFirst("_");
        return string.IsNullOrWhiteSpace(extracted) ? null : extracted;
    }

    /// <summary>
    /// 通过内置 OptiFineHashes.json SHA-1 在 mods 目录（及可选的版本子目录）中自动识别 OptiFine Mod。
    /// 大型整合包优先扫描文件名含 optifine 的 JAR，避免无谓全盘哈希开销。
    /// </summary>
    public static string? DetectOptiFineMod(string? gameFolder, string? vanillaName, bool checkVersionSubfolder) {
        if (string.IsNullOrWhiteSpace(gameFolder) || string.IsNullOrWhiteSpace(vanillaName)) return null;
        var hashes = OptiFineHashMap.Value;
        if (hashes.Count == 0) return null;

        var folders = new List<string> { Path.Combine(gameFolder!, "mods") };
        if (checkVersionSubfolder) folders.Add(Path.Combine(gameFolder!, "mods", vanillaName!));

        var candidates = new List<FileInfo>();
        foreach (string folder in folders) {
            try {
                if (!Directory.Exists(folder)) continue;
                var dir = new DirectoryInfo(folder);
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                foreach (var fi in dir.EnumerateFiles("*.jar")) {
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    candidates.Add(fi);
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            }
        }
        if (candidates.Count == 0) return null;

        var prioritized = candidates.Where(f => f.Name.IndexOf("optifine", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        foreach (var fi in prioritized) {
            string? sha1 = ComputeSha1Safe(fi.FullName);
            if (sha1 != null && hashes.TryGetValue(sha1, out string? originalName)) {
                string? parsed = ParseOptiFineOriginalName(originalName, vanillaName);
                if (parsed != null) return parsed;
            }
        }

        if (candidates.Count <= 16) {
            foreach (var fi in candidates) {
                if (fi.Name.IndexOf("optifine", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                string? sha1 = ComputeSha1Safe(fi.FullName);
                if (sha1 != null && hashes.TryGetValue(sha1, out string? originalName)) {
                    string? parsed = ParseOptiFineOriginalName(originalName, vanillaName);
                    if (parsed != null) return parsed;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 清理以 Mod 形式安装的、已删除或修改的组件的记录，并更新清单。
    /// 若仅时间戳变更但 SHA-1 仍匹配，保留组件并刷新记录时间戳。
    /// </summary>
    public McInstallManifest RefreshModComponents(string gameFolder) {
        List<ManagedFile> invalidFiles = [];
        List<ManagedFile>? updatedFiles = null;
        for (int i = 0; i < ManagedFiles.Count; i++) {
            ManagedFile entry = ManagedFiles[i];
            if (entry.Component is null) continue; // 不检查非组件文件
            FileInfo file = new(Path.Combine(gameFolder, entry.RelativePath));
            if (!file.Exists) {
                invalidFiles.Add(entry);
                continue;
            }
            if (file.LastWriteTimeUtc == entry.LastWriteTimeUtc.ToUniversalTime()) continue;
            string? actualSha1 = ComputeSha1Safe(file.FullName);
            if (actualSha1 == null) continue; // 临时占用或权限异常时不误删组件记录
            if (string.Equals(actualSha1, entry.Sha1, StringComparison.OrdinalIgnoreCase)) {
                updatedFiles ??= new List<ManagedFile>(ManagedFiles);
                updatedFiles[i] = entry with { LastWriteTimeUtc = file.LastWriteTimeUtc };
            } else {
                invalidFiles.Add(entry);
            }
        }
        if (invalidFiles.Count == 0 && updatedFiles == null) return this;
        var sourceList = updatedFiles ?? ManagedFiles;
        return this with {
            Components = Components with {
                OptiFineEntry = invalidFiles.Any(file => file.Component == "OptiFine") ? null : Components.OptiFineEntry,
                FabricApiVersion = invalidFiles.Any(file => file.Component == "FabricApi") ? null : Components.FabricApiVersion,
                OptiFabricVersion = invalidFiles.Any(file => file.Component == "OptiFabric") ? null : Components.OptiFabricVersion
            },
            ManagedFiles = invalidFiles.Count == 0 ? sourceList : sourceList.Where(file => !invalidFiles.Contains(file)).ToList(),
            LastModifiedUtc = DateTime.UtcNow
        };
    }

    /// <summary>
    /// 由 PCL 管理并记录的版本内文件。
    /// </summary>
    /// <param name="RelativePath"> 相对于游戏目录的文件路径。确保路径为全小写且可比较。</param>
    /// <param name="Sha1"> 小写的 SHA1。</param>
    /// <param name="LastWriteTimeUtc"> 目标文件的最后修改时间（UTC）。</param>
    /// <param name="Component"> 安装器组件名；为空时表示文件由整合包管理。</param>
    public record ManagedFile(string RelativePath, string Sha1, DateTime LastWriteTimeUtc,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? Component = null);
}

/// <param name="MinecraftVersion"> 目标 Minecraft 版本。</param>
/// <param name="ModLoaderVersions"> 目标中各个 Mod Loader 的版本；原版为空字典。</param>
/// <param name="OptiFineEntry"> OptiFine 条目信息，不安装时为 <see langword="null"/>。</param>
/// <param name="FabricApiVersion"> 由 PCL 管理的 Fabric API 版本；不安装时为 <see langword="null"/>。</param>
/// <param name="OptiFabricVersion"> 由 PCL 管理的 OptiFabric 版本；不安装时为 <see langword="null"/>。</param>
[method: JsonConstructor]
public record McComponents(string MinecraftVersion, Dictionary<ModLoaders, string> ModLoaderVersions,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] JObject? OptiFineEntry = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? FabricApiVersion = null,
        [property: JsonProperty(NullValueHandling = NullValueHandling.Ignore)] string? OptiFabricVersion = null) {
    [JsonIgnore]
    public string? OptiFineVersion => OptiFineEntry?["InstanceName"]?.Value<string>()?.AfterLast("-OptiFine_");
    public McComponents(string minecraftVersion, JObject? optiFineEntry, string? forgeVersion,
        string? neoForgeVersion, string? fabricVersion, string? fabricApiVersion, string? optiFabricVersion, string? liteLoaderVersion)
        : this(minecraftVersion, [], optiFineEntry, fabricApiVersion, optiFabricVersion) {
        if (forgeVersion is not null) ModLoaderVersions[ModLoaders.Forge] = forgeVersion;
        if (neoForgeVersion is not null) ModLoaderVersions[ModLoaders.NeoForge] = neoForgeVersion;
        if (fabricVersion is not null) ModLoaderVersions[ModLoaders.Fabric] = fabricVersion;
        if (liteLoaderVersion is not null) ModLoaderVersions[ModLoaders.LiteLoader] = liteLoaderVersion;
    }
    public bool IsEquivalentTo(McComponents other) =>
        MinecraftVersion == other.MinecraftVersion &&
        OptiFineVersion == other.OptiFineVersion &&
        FabricApiVersion == other.FabricApiVersion &&
        OptiFabricVersion == other.OptiFabricVersion &&
        ModLoaderVersions.Count == other.ModLoaderVersions.Count &&
        ModLoaderVersions.All(entry => other.ModLoaderVersions.TryGetValue(entry.Key, out string? version) && version == entry.Value);
}
