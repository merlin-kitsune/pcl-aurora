using System.IO.Compression;
using static PCLCS.ModpackPaths;

namespace PCLCS;

public static class ModpackArchive {
    // 下载清单和覆盖目录都可能包含模组。生成最终的单一路径清单，再同旧版及磁盘比较。
    public static ModpackInfo Read(string path, Func<int[], JArray> resolve, ModpackSource? source, CancellationToken token) {
        using var stream = File.OpenRead(path);
        var info = new ModpackInfo { Archive = path, ArchiveHash = Hash(stream) };
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        if (zip.Entries.Count > 120000) throw new InvalidDataException("整合包条目过多。");
        foreach (var entry in zip.Entries) {
            token.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith("/")) continue;
            string name = Relative(entry.FullName);
            if (!names.Add(name) || entry.Length > 2L << 30 || (total += entry.Length) > 32L << 30)
                throw new InvalidDataException("整合包条目重复或体积过大：" + name);
        }
        var candidates = zip.Entries.Where(e => e.Name is "modrinth.index.json" or "manifest.json" &&
            e.FullName.Count(c => c == '/') <= 1).ToList();
        var index = candidates.FirstOrDefault(e => e.FullName == "modrinth.index.json") ??
                    candidates.FirstOrDefault(e => e.FullName == "manifest.json") ??
                    (candidates.Count == 1 ? candidates[0] : null);
        if (index == null || index.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("请选择包含 Modrinth 或 CurseForge 清单的整合包。");
        JObject doc;
        using (var reader = new StreamReader(index.Open()))
        using (var json = new JsonTextReader(reader) { MaxDepth = 48, DateParseHandling = DateParseHandling.None })
            doc = JObject.Load(json);
        bool mr = index.Name == "modrinth.index.json";
        string prefix = index.FullName.Substring(0, index.FullName.Length - index.Name.Length);
        info.Format = mr ? "Modrinth" : "CurseForge";
        if (source != null && (!source.Verified || source.Platform != info.Format))
            throw new InvalidDataException("整合包与所选平台信息不一致。");
        info.Source = source;
        info.Name = (string?)doc["name"] ?? source?.Title ?? Path.GetFileNameWithoutExtension(path);
        info.Version = (string?)doc[mr ? "versionId" : "version"] ?? "";
        info.Author = (string?)doc["author"] ?? "";
        info.Summary = (string?)doc["summary"] ?? "";
        var metaEntry = zip.Entries.FirstOrDefault(e => e.FullName.Equals(prefix + ModpackInfo.MetadataFileName, StringComparison.OrdinalIgnoreCase));
        if (metaEntry != null && metaEntry.Length <= 1024 * 1024) {
            try {
                const int maxMetaBytes = 1024 * 1024;
                using var metaStream = metaEntry.Open();
                using var metaBuffer = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = metaStream.Read(chunk, 0, chunk.Length)) > 0) {
                    token.ThrowIfCancellationRequested();
                    if (metaBuffer.Length + read > maxMetaBytes) { metaBuffer.SetLength(0); break; }
                    metaBuffer.Write(chunk, 0, read);
                }
                if (metaBuffer.Length > 0) {
                    metaBuffer.Position = 0;
                    using var metaReader = new StreamReader(metaBuffer);
                    using var metaJson = new JsonTextReader(metaReader) { MaxDepth = 16, DateParseHandling = DateParseHandling.None };
                    var meta = JObject.Load(metaJson);
                    string? metaUrl = ReadOptionalString(meta, "updateUrl");
                    if (!string.IsNullOrEmpty(metaUrl) && ValidUrl(metaUrl)) info.CustomUpdateUrl = metaUrl;
                    string? metaAuthor = ReadOptionalString(meta, "author");
                    if (string.IsNullOrWhiteSpace(info.Author) && !string.IsNullOrWhiteSpace(metaAuthor)) info.Author = metaAuthor!;
                    string? metaSummary = ReadOptionalString(meta, "summary");
                    if (string.IsNullOrWhiteSpace(info.Summary) && !string.IsNullOrWhiteSpace(metaSummary)) info.Summary = metaSummary!;
                }
            } catch (JsonException) { }
        }
        if (info.CustomUpdateUrl == null) {
            string? fallbackUrl = ReadOptionalString(doc, "updateUrl") ?? ReadOptionalString(doc, "x-pcl-update-url");
            if (!string.IsNullOrEmpty(fallbackUrl) && ValidUrl(fallbackUrl)) info.CustomUpdateUrl = fallbackUrl;
        }
        var files = new Dictionary<string, ModpackFile>(StringComparer.OrdinalIgnoreCase);
        var list = doc["files"] as JArray ?? throw new InvalidDataException("缺少整合包文件列表。");
        if (list.Count > 50000) throw new InvalidDataException("整合包文件列表过长。");
        if (mr) {
            if ((int?)doc["formatVersion"] != 1 || (string?)doc["game"] != "minecraft")
                throw new InvalidDataException("不支持的 Modrinth 整合包格式。");
            var deps = doc["dependencies"] as JObject ?? throw new InvalidDataException("整合包缺少游戏信息。");
            info.Game = (string?)deps["minecraft"] ?? "";
            foreach (var pair in deps.Properties().Where(p => p.Name != "minecraft"))
                SetLoader(info, pair.Name, pair.Value.ToString());
            foreach (var item in list) {
                var env = (string?)item["env"]?["client"];
                if (env == "unsupported") continue;
                var file = new ModpackFile {
                    Path = Relative((string?)item["path"] ?? ""),
                    Hash = ((string?)item["hashes"]?["sha1"] ?? (string?)item["hashes"]?["sha512"] ?? "").ToLowerInvariant(),
                    Origin = info.Format, Optional = env == "optional", Size = (long?)item["fileSize"] ?? 0,
                    Urls = item["downloads"]?.Values<string>().Where(ValidUrl).Select(s => s!).ToArray() ?? []
                };
                foreach (var url in file.Urls) {
                    var match = Regex.Match(url, @"^https://cdn\.modrinth\.com/data/([a-zA-Z0-9]+)/versions/([^/]+)/");
                    if (!match.Success) continue;
                    file.Project = match.Groups[1].Value;
                    file.Release = match.Groups[2].Value;
                    break;
                }
                Add(files, file);
            }
        } else {
            if (doc["addons"] != null || doc["minecraft"] == null || (int?)doc["manifestVersion"] is not (null or 1) ||
                (doc["manifestType"] != null && (string?)doc["manifestType"] != "minecraftModpack"))
                throw new InvalidDataException("不支持的 CurseForge 整合包格式。");
            info.Game = (string?)doc["minecraft"]?["version"] ?? "";
            foreach (var loader in doc["minecraft"]?["modLoaders"] ?? new JArray()) {
                var id = ((string?)loader["id"] ?? "").Split(['-'], 2);
                if (id.Length != 2) throw new InvalidDataException("无效加载器。");
                SetLoader(info, id[0], id[1]);
            }
            ResolveCurseForge(list, files, resolve, token);
        }
        if (!ValidVersion(info.Game)) throw new InvalidDataException("整合包未提供有效的游戏版本。");
        var overrides = mr ? new[] { "overrides", "client-overrides" } : new[] { (string?)doc["overrides"] ?? "" };
        Enum.TryParse<ModLoaders>(info.Loader, out var preferred);
        var modReader = new ModNode.Reader(preferred, token);
        foreach (var folder in overrides) {
            if (string.IsNullOrEmpty(folder)) continue;
            string layer = prefix + (folder is "." or "./" ? "" : Relative(folder.TrimEnd('/')) + "/");
            foreach (var entry in zip.Entries) {
                if (entry.Name == "" || entry == index || !entry.FullName.StartsWith(layer, StringComparison.OrdinalIgnoreCase)) continue;
                token.ThrowIfCancellationRequested();
                string relative = Relative(entry.FullName.Substring(layer.Length));
                if (relative.StartsWith("PCL/Modpack/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("整合包不得写入管理记录目录。");
                if (files.TryGetValue(relative, out var previous) && previous.Entry == null)
                    throw new InvalidDataException("下载清单与覆盖文件冲突：" + relative);
                using var content = entry.Open();
                string[] modIds = [];
                if (relative.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) &&
                    relative.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) {
                    // ZipArchive 会把不可 seek 的流完整拷到内存。大文件改在有界临时文件中读顶层 ID。
                    using var jar = entry.Open();
                    using Stream buffer = entry.Length <= 16 * 1024 * 1024 ? new MemoryStream() :
                        new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
                    var chunk = new byte[65536];
                    int n;
                    while ((n = jar.Read(chunk, 0, chunk.Length)) > 0) {
                        token.ThrowIfCancellationRequested();
                        if (buffer.Length + n > entry.Length) throw new InvalidDataException("模组大小异常：" + relative);
                        buffer.Write(chunk, 0, n);
                    }
                    if (buffer.Length != entry.Length) throw new InvalidDataException("模组文件不完整：" + relative);
                    buffer.Position = 0;
                    modIds = modReader.ReadIds(buffer);
                }
                files[relative] = new ModpackFile { ModIds = modIds,
                    Path = relative, Entry = entry.FullName, Hash = Hash(content), Origin = folder, Size = entry.Length
                };
            }
        }
        info.Files = files.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        return info;
    }

    private static bool ValidVersion(string version) =>
        Regex.IsMatch(version, @"\A[a-zA-Z0-9][a-zA-Z0-9._+ -]{0,120}\z") && !version.Contains("..");
    private static void SetLoader(ModpackInfo info, string loader, string version) {
        if (info.Loader != "" || !ValidVersion(version)) throw new InvalidDataException("整合包加载器信息有误。");
        info.Loader = loader.ToLowerInvariant() switch {
            "fabric-loader" or "fabric" => "Fabric", "forge" => "Forge", "neoforge" or "neo-forge" => "NeoForge",
            _ => throw new InvalidDataException("暂不支持该加载器：" + loader)
        };
        if (info.Loader is "NeoForge" or "Forge" && version.StartsWith(info.Game + "-", StringComparison.Ordinal))
            version = version.Substring(info.Game.Length + 1);
        if (!ValidVersion(version)) throw new InvalidDataException("整合包加载器版本有误。");
        info.LoaderVersion = version;
    }
    public static JObject? BuildDistributionMetadata(ModpackInfo? info) {
        if (info == null) return null;
        string? url = info.CustomUpdateUrl?.Trim();
        bool hasUrl = !string.IsNullOrEmpty(url) && ValidUrl(url);
        bool hasAuthor = !string.IsNullOrWhiteSpace(info.Author);
        bool hasSummary = !string.IsNullOrWhiteSpace(info.Summary);
        if (!hasUrl && !hasAuthor && !hasSummary) return null;
        var obj = new JObject { ["schema"] = 1 };
        if (hasUrl) obj["updateUrl"] = url;
        if (hasAuthor) obj["author"] = info.Author.Trim();
        if (hasSummary) obj["summary"] = info.Summary.Trim();
        return obj;
    }

    private static string? ReadOptionalString(JObject obj, string key) {
        var token = obj[key];
        if (token == null || token.Type != JTokenType.String) return null;
        string? value = ((string?)token)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    public static bool VerifyHash(string file, string hash) => Matches(file, hash);

    public static bool IsZipFile(string file) {
        if (!File.Exists(file)) return false;
        var info = new FileInfo(file);
        if (info.Length < 4) return false;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var magic = new byte[4];
        int got = 0;
        while (got < 4) {
            int n = stream.Read(magic, got, 4 - got);
            if (n <= 0) return false;
            got += n;
        }
        return IsZipMagic(magic, 4);
    }

    internal static bool IsZipMagic(byte[] header, int length) =>
        header != null && length >= 4 && header[0] == 0x50 && header[1] == 0x4B &&
        ((header[2] == 0x03 && header[3] == 0x04) || (header[2] == 0x05 && header[3] == 0x06));

    public static bool ValidUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo);

    // 玩家提供的直链可以带临时签名。只记录最终主机，不把地址写进日志或安装记录。
    public static string Download(string address, string destination, CancellationToken token) =>
        Download(address, destination, token, null);

    public static string Download(string address, string destination, CancellationToken token, Action<double>? onProgress, Action<long, long>? bytes = null) {
        if (!ValidUrl(address)) throw new InvalidDataException("请提供 HTTP 或 HTTPS 整合包直链。");
        var url = new Uri(address);
        bool created = false;
        try {
            for (int hop = 0; hop <= 10; hop++) {
                token.ThrowIfCancellationRequested();
                var request = System.Net.WebRequest.CreateHttp(url);
                request.AllowAutoRedirect = false;
                request.Timeout = request.ReadWriteTimeout = 30000;
                request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) PCL-Aurora";
                request.Accept = "*/*";
                using var cancel = token.Register(request.Abort);
                System.Net.HttpWebResponse response;
                try {
                    response = (System.Net.HttpWebResponse)request.GetResponse();
                } catch (System.Net.WebException ex) when (ex.Response is System.Net.HttpWebResponse errResp) {
                    int code = (int)errResp.StatusCode;
                    if (code is >= 300 and < 400) {
                        response = errResp;
                    } else {
                        string desc = errResp.StatusDescription ?? "";
                        errResp.Dispose();
                        throw new IOException($"整合包下载失败（HTTP {code} {desc}）。".TrimEnd(), ex);
                    }
                }
                using (response) {
                    if ((int)response.StatusCode is >= 300 and < 400) {
                        if (!Uri.TryCreate(url, response.Headers["Location"], out var next) || !ValidUrl(next.AbsoluteUri) ||
                            (url.Scheme == "https" && next.Scheme != "https")) throw new IOException("整合包直链重定向无效。");
                        url = next;
                        continue;
                    }
                    if (response.StatusCode != System.Net.HttpStatusCode.OK)
                        throw new IOException($"整合包下载失败（HTTP {(int)response.StatusCode} {response.StatusDescription}）。".TrimEnd());
                    long totalLength = response.ContentLength;
                    using var input = response.GetResponseStream();
                    using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    created = true;
                    var buffer = new byte[65536];
                    var head = new byte[4];
                    int headRead = 0;
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0) {
                        token.ThrowIfCancellationRequested();
                        if (headRead < 4) {
                            int copy = Math.Min(4 - headRead, n);
                            Array.Copy(buffer, 0, head, headRead, copy);
                            headRead += copy;
                            if (headRead == 4 && !IsZipMagic(head, 4)) {
                                throw new InvalidDataException("下载的内容不是有效的 ZIP 或 MRPACK 整合包文件，请检查地址是否指向网页或错误页。");
                            }
                        }
                        if (output.Length + n > (8L << 30)) throw new IOException("整合包直链文件超过 8 GB。");
                        output.Write(buffer, 0, n);
                        bytes?.Invoke(output.Length, totalLength);
                        if (totalLength > 0) onProgress?.Invoke((double)output.Length / totalLength);
                    }
                    if (headRead < 4 || !IsZipMagic(head, headRead)) {
                        throw new InvalidDataException("下载的内容不是有效的 ZIP 或 MRPACK 整合包文件，请检查地址是否指向网页或错误页。");
                    }
                    return url.Host;
                }
            }
            throw new IOException("整合包直链重定向次数过多。");
        } catch {
            if (created) {
                try { if (File.Exists(destination)) File.Delete(destination); } catch { }
            }
            throw;
        }
    }

    private static void Add(Dictionary<string, ModpackFile> files, ModpackFile file) {
        if (!IsDigest(file.Hash) || file.Size < 0 || file.Size > (32L << 30) || file.Urls.Length == 0 || files.ContainsKey(file.Path) ||
            file.Path.StartsWith("PCL/Modpack/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("整合包条目缺少校验信息、下载地址或路径重复：" + file.Path);
        files.Add(file.Path, file);
    }

    // 与首次安装共用分类。ZIP 缺少目录元数据时由调用方查询对应项目的 classId。
    public static string? CurseFolder(JToken item) {
        string name = Relative((string?)item["fileName"] ?? "");
        if (name.Contains('/')) throw new InvalidDataException("CurseForge 文件名无效。");
        if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) return "mods";
        var modules = new HashSet<string>((item["modules"] as JArray)?.Select(m => (string?)m["name"] ?? "") ?? [], StringComparer.OrdinalIgnoreCase);
        if (modules.Contains("shaders")) return "shaderpacks";
        if (modules.Contains("level.dat")) return "saves";
        if (modules.Contains("META-INF") || modules.Contains("mcmod.info") || modules.Contains("fabric.mod.json")) return "mods";
        if (modules.Contains("pack.mcmeta")) {
            if (modules.Contains("data") && !modules.Contains("assets")) return "datapacks";
            if (modules.Contains("assets")) return "resourcepacks";
        }
        return (int?)item["classId"] switch {
            6 => "mods", 12 => "resourcepacks", 6552 => "shaderpacks", 6945 => "datapacks", 17 => "saves", _ => null
        };
    }

    private static void ResolveCurseForge(JArray list, Dictionary<string, ModpackFile> files, Func<int[], JArray> resolve, CancellationToken token) {
        var requests = list.GroupBy(t => (int)t["fileID"]!).ToList();
        for (int i = 0; i < requests.Count; i += 50) {
            token.ThrowIfCancellationRequested();
            var batch = requests.Skip(i).Take(50).ToList();
            var results = resolve(batch.Select(g => g.Key).ToArray()).ToLookup(row => (int)row["id"]!);
            foreach (var request in batch) {
                int id = request.Key;
                var item = results[id].FirstOrDefault();
                if (item == null || id <= 0 || request.Any(f => (int?)f["projectID"] != (int?)item["modId"]) ||
                    item["modId"] == null || (int?)item["gameId"] is not (null or 432))
                    throw new InvalidDataException($"CurseForge 文件缺失或项目不匹配：{id}");
                if ((bool?)item["isAvailable"] == false || (bool?)item["isServerPack"] == true)
                    throw new InvalidDataException($"CurseForge 客户端文件不可用：{id}");
                string name = Relative((string?)item["fileName"] ?? "");
                if (name.Contains('/')) throw new InvalidDataException("CurseForge 文件名无效。");
                string dir = CurseFolder(item) ?? throw new InvalidDataException("无法确定 CurseForge 文件的资源类型：" + name);
                string? url = (string?)item["downloadUrl"];
                if (string.IsNullOrWhiteSpace(url)) url = $"https://edge.forgecdn.net/files/{id / 1000}/{id % 1000}/{Uri.EscapeDataString(name)}";
                string? hash = (string?)(item["hashes"] as JArray)?.Where(h => (int?)h["algo"] is 1 or 2)
                    .OrderBy(h => (int)h["algo"]!).FirstOrDefault()?["value"];
                Add(files, new ModpackFile {
                    Path = dir + "/" + name, Hash = hash?.ToLowerInvariant() ?? "",
                    Optional = request.All(f => (bool?)f["required"] == false), Size = (long?)item["fileLength"] ?? 0,
                    Origin = "CurseForge", Project = item["modId"]!.ToString(), Release = id.ToString(),
                    Urls = ValidUrl(url) ? [url!] : []
                });
            }
        }
    }
}
