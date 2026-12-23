using System.IO.Compression;

namespace PCLCS;

/// <summary>仅从名称和标题字段读取本地包的别名。pack.description 是说明文字。</summary>
public static class PackMetadata {
    private const int MaxBytes = 128 * 1024;
    // 标题参与 WPF 排版和同步搜索，不能把整个元数据文件当作名称。
    private const int MaxNameLength = 256;
    private static readonly string[] Files = [
        "pack.mcmeta", "metadata.json", "pack.json", "shaderpack.json", "shaderpack.properties", "shaders/shaders.properties"
    ];
    private static readonly string[] NameKeys = ["name", "displayName", "display_name", "title", "packName", "pack_name"];
    private static readonly Regex FormattingCodes = new(@"§(?:#[0-9a-f]{6}|[0-9a-fk-orx])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? ReadName(string path, bool isFolder) {
        try {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var input = isFolder ? null : Open(path);
            using var archive = input == null ? null : new ZipArchive(input, ZipArchiveMode.Read);
            foreach (var relative in Files) {
                try {
                    var text = ReadText(path, archive, relative);
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (relative.EndsWith(".properties", StringComparison.Ordinal)) {
                        var name = PropertyName(text!);
                        if (name != null) return name;
                        continue;
                    }

                    using var reader = new JsonTextReader(new StringReader(text!)) { MaxDepth = 32, DateParseHandling = DateParseHandling.None };
                    var root = JObject.Load(reader);
                    foreach (var section in new[] { root["pack"], root["metadata"], root["shaderpack"], root }.OfType<JObject>()) {
                        foreach (var key in NameKeys) {
                            var name = FirstLine(section.GetValue(key, StringComparison.OrdinalIgnoreCase));
                            if (name != null) return name;
                        }
                    }
                } catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) {
                    // 损坏的可选文件不影响其余元数据和指纹查询。
                }
            }
            return null;
        } catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
            return null;
        }
    }

    private static FileStream Open(string path) =>
        new(PathUtils.ForApi(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static string? ReadText(string path, ZipArchive? archive, string relative) {
        if (archive != null) {
            var entry = archive.GetEntry(relative);
            if (entry == null || entry.Length is <= 0 or > MaxBytes) return null;
            using var stream = entry.Open();
            return Decode(stream, (int)entry.Length);
        }

        if (relative.StartsWith("shaders/", StringComparison.Ordinal)) {
            var shaders = new DirectoryInfo(Path.Combine(path, "shaders"));
            if (!shaders.Exists || (shaders.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        }
        var file = new FileInfo(Path.Combine(path, relative));
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length is <= 0 or > MaxBytes) return null;
        using var source = Open(file.FullName);
        return Decode(source, (int)file.Length);
    }

    private static string? Decode(Stream stream, int length) {
        var bytes = new byte[length];
        for (int offset = 0; offset < length;) {
            int count = stream.Read(bytes, offset, length - offset);
            if (count == 0) return null;
            offset += count;
        }
        if (stream.ReadByte() != -1) return null;
        return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    }

    private static string? PropertyName(string text) {
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line) {
            line = line.TrimStart();
            var split = line.IndexOfAny(['=', ':', ' ', '\t', '\f']);
            if (split <= 0) continue;
            var key = line.Substring(0, split).ToLowerInvariant();
            if (key is not ("name" or "pack.name" or "shaderpack.name" or "shaderpackname")) continue;
            var value = line.Substring(split).TrimStart();
            if (value.Length > 0 && value[0] is '=' or ':') value = value.Substring(1);

            // Java properties 的 Unicode 转义只展开一次，连续的两个反斜杠表示字面反斜杠。
            value = Regex.Replace(value, @"\\(?:u[0-9a-fA-F]{4}|.)", match => match.Value[1] switch {
                't' or 'r' or 'n' or 'f' or 'u' => Regex.Unescape(match.Value),
                _ => match.Value.Substring(1)
            });
            var name = FirstLine(value);
            if (name != null) return name;
        }
        return null;
    }

    // Minecraft 文本组件可由带格式的字符串、组件数组及嵌套 extra 组成。
    private static string? FirstLine(JToken? token) {
        if (token == null) return null;
        var text = new StringBuilder();
        void Append(JToken? value) {
            switch (value) {
                case JValue { Type: JTokenType.String } s:
                    text.Append((string?)s);
                    break;
                case JArray parts:
                    foreach (var part in parts) Append(part);
                    break;
                case JObject obj:
                    Append(obj["text"] ?? obj["fallback"]);
                    Append(obj["extra"]);
                    break;
            }
        }
        Append(token);
        return FirstLine(text.ToString());
    }

    internal static string? FirstLine(string text) {
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } line) {
            var name = Clean(line);
            if (name.Length > 0) return name.Length <= MaxNameLength ? name : null;
        }
        return null;
    }

    private static string Clean(string text) => FormattingCodes.Replace(text, "").Replace("\0", "").Trim();
}
