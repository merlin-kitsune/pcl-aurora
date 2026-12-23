using System.IO.Compression;

namespace PCLCS;

// 只读取清单，不加载 Mod 的程序集，不使用压缩包内的路径写文件。
internal sealed partial class ModNode(string filePath) {
    internal enum LocalFileStatus { Enabled, Disabled }
    public LocalFileStatus State { get; init; }
    public bool ServerOnly { get; private set; }
    public string FilePath => filePath;
    public string FileName => filePath.Substring(Math.Max(filePath.LastIndexOf('/'), filePath.LastIndexOf('\\')) + 1);
    public string Name = "", ModId = "", Version = "", DetectedLoader = "";
    internal string? DeclaredName, Icon, Homepage;
    public string Display => string.IsNullOrWhiteSpace(Name) ? (ModId.Length > 0 ? ModId : FileName) : Name;
    public string? JijIdentifier, JijVersionRange, JijArtifactVersion;
    public readonly List<ModNode> EmbeddedMods = [];
    public readonly List<EmbeddedDependency> DependencyDeclarations = [];
    public readonly List<EmbeddedConflict> ConflictDeclarations = [];
    public readonly HashSet<string> ProvidedIds = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, string> ProvidedVersions = new(StringComparer.OrdinalIgnoreCase);

    private void AddRequirement(string? id, string? range, bool optional = false) {
        if (!string.IsNullOrWhiteSpace(id)) DependencyDeclarations.Add(new(id!, Constraint(range), optional));
    }

    private static string? Constraint(string? range) => string.IsNullOrWhiteSpace(range) || range == "*" ? null : range!.Trim();

    private void Provide(string? id, string? version = null) {
        if (string.IsNullOrWhiteSpace(id) || id == ModId) return;
        ProvidedIds.Add(id!);
        if (!string.IsNullOrWhiteSpace(version)) ProvidedVersions[id!] = version!;
    }

    // Forge 同一顶层文件可声明多个独立 Mod，Fabric 的 provides 是别名。
    internal string[] DeclaredIds() => string.IsNullOrEmpty(ModId) ? [] :
        DetectedLoader is "Forge" or "NeoForge" ? [ModId, ..ProvidedIds] : [ModId];

    private bool HasModInfo() => !string.IsNullOrWhiteSpace(ModId) || ProvidedIds.Count > 0 ||
        EmbeddedMods.Any(child => child.HasModInfo());

    internal sealed class Reader(ModLoaders preferred, CancellationToken token) {
        private const int MaxMetadata = 2 * 1024 * 1024;
        private long _scanBytes = 2L * 1024 * 1024 * 1024;
        private long _hostBytes;
        private int _remaining;
        public List<string> Skipped { get; } = [];

        public ModNode? Read(string path) {
            token.ThrowIfCancellationRequested();
            _hostBytes = 512L * 1024 * 1024;
            _remaining = 512;
            try {
                var node = new ModNode(path) {
                    State = path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".old", StringComparison.OrdinalIgnoreCase)
                        ? LocalFileStatus.Disabled : LocalFileStatus.Enabled
                };
                using var input = new FileStream(PathUtils.ForApi(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                Parse(node, input, 0);
                if (node.ServerOnly) return null;
                // 顶层文件必须提供 Mod 信息或包含可分析的 Mod。普通内嵌库无需自行声明 ID。
                if (!node.HasModInfo()) {
                    Skipped.Add(node.FileName);
                    return null;
                }
                return node;
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                Skipped.Add(Path.GetFileName(path));
                Logger.Warn(ex, $"读取 Mod 关系失败：{path}");
                return null;
            }
        }

        private void CopyEntry(ZipArchiveEntry entry, Stream destination, long limit) {
            if (entry.Length > Math.Min(limit, Math.Min(_hostBytes, _scanBytes))) throw new InvalidDataException("内嵌文件过大。");
            using var stream = entry.Open();
            var buffer = new byte[16384];
            long remaining = entry.Length;
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) > 0) {
                token.ThrowIfCancellationRequested();
                if ((remaining -= count) < 0) throw new InvalidDataException("压缩条目长度异常。");
                destination.Write(buffer, 0, count);
                _hostBytes -= count;
                _scanBytes -= count;
            }
            if (remaining != 0) throw new InvalidDataException("压缩条目不完整。");
            destination.Position = 0;
        }

        // 展示清单不扫描内嵌依赖，也不加载任何游戏代码。
        internal ModNode? ReadHeader(string path) {
            _hostBytes = 16 * 1024 * 1024;
            var node = new ModNode(path);
            try {
                using var input = new FileStream(PathUtils.ForApi(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                Parse(node, input, 0, true, readIcon: true);
                return node;
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                return null;
            }
        }

        // 只匹配声明的图标或约定的图标名，避免把物品材质当作 Mod 的标志。
        private static string? FindIcon(ZipArchive jar, string? declared, string id) {
            string? path = declared?.Trim().Replace('\\', '/').TrimStart('/');
            if (!string.IsNullOrEmpty(path) && path!.Length <= 1024) {
                if (path.StartsWith("./", StringComparison.Ordinal)) path = path.Substring(2);
                if (jar.GetEntry(path) != null) return path;
                var entry = jar.Entries.FirstOrDefault(e => e.FullName.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (entry != null) return entry.FullName;
            }
            string[] names = [$"assets/{id}/icon.png", $"assets/{id}/logo.png", "icon.png", "logo.png"];
            foreach (string name in names)
                if (jar.GetEntry(name) != null) return name;
            return null;
        }

        // 整合包只需要顶层身份来匹配改名和检测重复，不展开内嵌依赖。
        internal string[] ReadIds(Stream input) {
            _hostBytes = 16 * 1024 * 1024;
            var node = new ModNode("");
            try {
                Parse(node, input, 0, true);
                return node.DeclaredIds();
            } catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException or ArgumentException) {
                return [];
            }
        }

        private void Parse(ModNode node, Stream input, int depth, bool idOnly = false, bool readIcon = false) {
            using var jar = new ZipArchive(input, ZipArchiveMode.Read, true);
            string? Text(string path) {
                if (jar.GetEntry(path) is not { } entry) return null;
                using var buffer = new MemoryStream();
                CopyEntry(entry, buffer, MaxMetadata);
                using var reader = new StreamReader(buffer);
                return reader.ReadToEnd();
            }

            var manifest = (Text("META-INF/MANIFEST.MF") ?? "").Replace("\r\n ", "").Replace("\n ", "").Split('\n');
            string Value(string key) => manifest.FirstOrDefault(s => s.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))?.Substring(key.Length + 1).Trim() ?? "";
            var nested = new Dictionary<string, ModNode>(StringComparer.Ordinal);
            ModNode? AddNested(string? name) {
                if (string.IsNullOrWhiteSpace(name)) return null;
                if (nested.TryGetValue(name!, out var existing)) return existing;
                if (nested.Count >= 512 || depth >= 5) {
                    if (Skipped.LastOrDefault() != node.FileName) Skipped.Add(node.FileName);
                    return null;
                }
                return nested[name!] = new ModNode(node.FilePath + "!/" + name);
            }

            var types = new[] {
                ("Fabric", "fabric.mod.json", ModLoaders.Fabric),
                ("Quilt", "quilt.mod.json", ModLoaders.None),
                ("NeoForge", "META-INF/neoforge.mods.toml", ModLoaders.NeoForge),
                ("Forge", "META-INF/mods.toml", ModLoaders.Forge),
                ("Forge", "mcmod.info", ModLoaders.Forge)
            };
            var (loader, metadata, _) = types.OrderByDescending(t => (preferred & t.Item3) != 0)
                .FirstOrDefault(t => jar.GetEntry(t.Item2) != null);
            node.DetectedLoader = loader ?? "";
            if (metadata != null && Text(metadata) is { } description) {
                switch (metadata) {
                    case "fabric.mod.json":
                    case "quilt.mod.json":
                        var root = JObject.Parse(description);
                        var json = root["quilt_loader"] as JObject ?? root;
                        node.ReadJson(json);
                        if (string.Equals((string?)root["minecraft"]?["environment"], "server", StringComparison.OrdinalIgnoreCase))
                            node.ServerOnly = true;
                        if (node.ServerOnly) return;
                        if (json["jars"] is JArray entries) {
                            foreach (var j in entries) AddNested(j is JObject obj ? (string?)obj["file"] : (string?)j);
                        }
                        break;
                    case "mcmod.info":
                        node.ReadLegacy(JToken.Parse(description));
                        break;
                    default:
                        node.ReadToml(description, Value("Implementation-Version"));
                        break;
                }
            }
            if (idOnly) {
                if (readIcon) node.Icon = FindIcon(jar, node.Icon, node.ModId);
                return;
            }
            if (Text("META-INF/jarjar/metadata.json") is { } raw && JObject.Parse(raw)["jars"] is JArray jars) {
                foreach (var j in jars.OfType<JObject>()) {
                    if (AddNested((string?)j["path"]) is not { } child) continue;
                    if (j["identifier"]?["group"] is { } group && j["identifier"]?["artifact"] is { } artifact) child.JijIdentifier = $"{group}:{artifact}";
                    child.JijVersionRange = (string?)j["version"]?["range"];
                    child.JijArtifactVersion = (string?)j["version"]?["artifactVersion"];
                }
            }
            AddNested(Value("Embedded-Dependencies-Mod"));
            // Mixin Transmogrifier 系列以 Forge IModLocator 加载根目录下的独立清单包。
            if (metadata == null && (preferred & ModLoaders.Forge) != 0 && jar.GetEntry("transmog-mod.jar") != null &&
                jar.GetEntry("META-INF/services/net.minecraftforge.forgespi.locating.IModLocator") != null)
                AddNested("transmog-mod.jar");
            foreach (var pair in nested) {
                token.ThrowIfCancellationRequested();
                if (--_remaining < 0) { Skipped.Add(node.FileName); break; }
                var child = pair.Value;
                try {
                    var entry = jar.GetEntry(pair.Key) ?? throw new InvalidDataException("找不到声明的内嵌文件。");
                    using Stream temp = entry.Length <= 4 * 1024 * 1024 ? new MemoryStream() :
                        new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
                    CopyEntry(entry, temp, 256L * 1024 * 1024);
                    Parse(child, temp, depth + 1);
                    node.EmbeddedMods.Add(child);
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    Skipped.Add(child.FilePath);
                    Logger.Warn(ex, $"读取内嵌 Mod 失败：{child.FilePath}");
                }
            }
        }
    }
}

internal sealed record EmbeddedDependency(string Id, string? Raw, bool Optional);
internal sealed record EmbeddedConflict(string DeclarerId, string Target, string? Raw, bool Hard);
