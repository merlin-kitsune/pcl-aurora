namespace PCLCS;

/// <summary>
/// MC 百科条目。
/// <para/>使用 <see cref="WikiEntry.All"/> 获取所有条目。
/// </summary>
public class WikiEntry {

    /// <summary>
    /// 在 MC 百科中的对应 ID。
    /// </summary>
    public int Id;
    /// <summary>
    /// 中文译名。
    /// <c>null</c> 代表没有翻译。
    /// </summary>
    public string? ChineseName;
    /// <summary>
    /// 各个 Mod 平台的 Slug（例如 advanced-solar-panels）。
    /// 若没有对应键则为不在该平台上。
    /// </summary>
    public Dictionary<ResourcePlatforms, string> Slugs = [];
    /// <summary>
    /// MC 百科的浏览量逆序排行，1 代表浏览量最低。
    /// </summary>
    public int Popularity;

    /// <summary>
    /// 内置数据库中的所有 MC 百科条目。
    /// </summary>
    public static readonly Lazy<List<WikiEntry>> All = new(() => {
        var dataLines = FileUtils.ReadAsLines(@"Resource\WikiEntries.txt", type: typeof(WikiEntry)).ToList();
        // 兼容文件末尾残留的换行：SplitLines 会为结尾换行产生一个空元素
        while (dataLines.Count > 0 && string.IsNullOrWhiteSpace(dataLines[^1])) dataLines.RemoveAt(dataLines.Count - 1);
        if (dataLines.Count == 0) return [];

        // 读取最后一行的浏览量
        Queue<int> popularities = [];
        for (int i = 0; i < dataLines[^1].Length; i += 3) { // 将每 3 个字符切割成一个元素
            popularities.Enqueue(int.Parse(dataLines[^1].Substring(i, 3).ConvertRadix(86, 10)));
        }
        dataLines.RemoveAt(dataLines.Count - 1);

        // 解析每一行
        List<WikiEntry> results = [];
        var lineNumber = 0;
        foreach (var lineData in dataLines) {
            lineNumber++;
            if (lineData == "") continue;

            var popularity = popularities.Dequeue();
            foreach (var entryData in lineData.Split('¨')) {
                var entry = new WikiEntry();
                var parts = entryData.Split('|');
                var slugs = parts[0];
                if (slugs.StartsWithF("@")) {
                    entry.Slugs.Add(ResourcePlatforms.Modrinth, slugs.Replace("@", ""));
                } else if (slugs.EndsWithF("@")) {
                    entry.Slugs.Add(ResourcePlatforms.CurseForge, slugs.TrimEnd('@'));
                    entry.Slugs.Add(ResourcePlatforms.Modrinth, entry.Slugs[ResourcePlatforms.CurseForge]);
                } else if (slugs.Contains("@")) {
                    var splitSlugs = slugs.Split('@');
                    entry.Slugs.Add(ResourcePlatforms.CurseForge, splitSlugs[0]);
                    entry.Slugs.Add(ResourcePlatforms.Modrinth, splitSlugs[1]);
                } else {
                    entry.Slugs.Add(ResourcePlatforms.CurseForge, slugs);
                }

                entry.Id = lineNumber;
                entry.Popularity = popularity;
                if (parts.Length >= 2) {
                    entry.ChineseName = parts[^1]; // 最后一项
                    if (entry.ChineseName.Contains("*")) { // 处理 *
                        var englishName = entry.Slugs.Values.First().Replace("-", " ").Capitalize();
                        entry.ChineseName = entry.ChineseName.Replace("*", $" ({englishName})");
                    }
                }
                results.Add(entry);
            }
        }
        ApplySupplement(results);
        return results;
    });

    /// <summary>
    /// 按平台和 Slug 查找，保留原列表中的首个匹配项。
    /// </summary>
    public static WikiEntry? FindBySlug(ResourcePlatforms platform, string slug) {
        return BySlug.Value.TryGetValue((platform, slug), out var entry) ? entry : null;
    }

    /// <summary>在批量加载 Mod 时提前在工作线程构建索引。</summary>
    public static void PrepareLookup() => _ = BySlug.Value;

    private static readonly Lazy<Dictionary<(ResourcePlatforms, string), WikiEntry>> BySlug = new(() => {
        Dictionary<(ResourcePlatforms, string), WikiEntry> index = [];
        foreach (var entry in All.Value) {
            foreach (var pair in entry.Slugs) {
                var key = (pair.Key, pair.Value);
                if (!index.ContainsKey(key)) index.Add(key, entry);
            }
        }
        return index;
    });

    /// <summary>
    /// 内置数据库的内容指纹（SHA-256），用于判断启动器更新后内置数据是否发生变化。
    /// </summary>
    public static string BuiltinSignature {
        get {
            var bytes = FileUtils.ReadAsBytes(@"Resource\WikiEntries.txt", type: typeof(WikiEntry));
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", "");
        }
    }

    /// <summary>
    /// 启动器从 GitHub 同步下来的补充条目文件路径（TSV 格式，每行 <c>ID \t CurseForge Slug \t Modrinth Slug \t 中文名</c>，<c>#</c> 开头为注释）。
    /// <para/>需要在首次访问 <see cref="All"/> 之前赋值；为 <c>null</c> 或文件不存在时直接忽略。
    /// </summary>
    public static string? SupplementPath;

    /// <summary>
    /// 将补充文件中的条目并入内置数据库。已有的条目（同平台同 Slug）不会被覆盖，但同一 ID 可以追加不同平台的 Slug。
    /// </summary>
    private static void ApplySupplement(List<WikiEntry> results) {
        var path = SupplementPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        string[] lines;
        try {
            if (!File.Exists(path)) return;
            lines = File.ReadAllLines(path, Encoding.UTF8);
        } catch {
            return; // 补充数据只是锦上添花，读取失败不影响内置数据库
        }

        var knownSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string SlugKey(ResourcePlatforms platform, string slug) => $"{(int)platform}\u0001{slug}";
        foreach (var entry in results) {
            foreach (var pair in entry.Slugs) {
                if (!string.IsNullOrEmpty(pair.Value)) knownSlugs.Add(SlugKey(pair.Key, pair.Value));
            }
        }

        foreach (var rawLine in lines) {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split('\t');
            if (parts.Length < 4) continue;
            if (!int.TryParse(parts[0].Trim(), out var id) || id <= 0) continue;
            var curseForgeSlug = parts[1].Trim();
            var modrinthSlug = parts[2].Trim();
            var chineseName = parts[3].Trim();
            if (chineseName.Length == 0) continue;
            if (curseForgeSlug.Length == 0 && modrinthSlug.Length == 0) continue;
            var supplement = new WikiEntry { Id = id, ChineseName = chineseName, Popularity = 1 };
            var added = false;
            if (curseForgeSlug.Length > 0 && !knownSlugs.Contains(SlugKey(ResourcePlatforms.CurseForge, curseForgeSlug))) {
                supplement.Slugs.Add(ResourcePlatforms.CurseForge, curseForgeSlug);
                knownSlugs.Add(SlugKey(ResourcePlatforms.CurseForge, curseForgeSlug));
                added = true;
            }
            if (modrinthSlug.Length > 0 && !knownSlugs.Contains(SlugKey(ResourcePlatforms.Modrinth, modrinthSlug))) {
                supplement.Slugs.Add(ResourcePlatforms.Modrinth, modrinthSlug);
                knownSlugs.Add(SlugKey(ResourcePlatforms.Modrinth, modrinthSlug));
                added = true;
            }
            if (!added) continue;
            results.Add(supplement);
        }
    }

    public override string ToString()
        => $"{Slugs.GetOrDefault(ResourcePlatforms.CurseForge)}&{Slugs.GetOrDefault(ResourcePlatforms.Modrinth)}|{Id}|{ChineseName}，浏览量 {Popularity}";
}