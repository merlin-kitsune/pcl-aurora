namespace PCLCS;

internal sealed partial class ModNode {
    private static string? RangeOf(JToken? value) => value is JArray array
        ? string.Join(" || ", array.Select(v => v.ToString())) : (string?)value;

    private void ReadJson(JObject json) {
        ModId = (string?)json["id"] ?? "";
        Version = (string?)json["version"] ?? "";
        DeclaredName = (string?)json["name"] ?? (string?)json["metadata"]?["name"];
        Name = DeclaredName ?? ModId;
        var metadata = json["metadata"] as JObject ?? json;
        var icon = metadata["icon"] ?? json["icon"];
        if (icon is JObject sizes)
            icon = sizes.Properties().Where(p => p.Value.Type == JTokenType.String)
                .OrderBy(p => int.TryParse(p.Name, out var size) ? Math.Abs((long)size - 64) : long.MaxValue)
                .FirstOrDefault()?.Value;
        Icon = icon?.Type == JTokenType.String ? (string?)icon : null;
        if ((metadata["contact"] ?? json["contact"]) is JObject contact && contact["homepage"]?.Type == JTokenType.String)
            Homepage = (string?)contact["homepage"];
        ServerOnly = string.Equals((string?)json["environment"], "server", StringComparison.OrdinalIgnoreCase);
        if (ServerOnly) return;
        if (json["provides"] is JArray provided) {
            foreach (var alias in provided) {
                if (alias is JObject obj) Provide((string?)obj["id"], (string?)obj["version"]);
                else Provide((string?)alias);
            }
        }
        foreach (var key in new[] { "depends", "recommends", "suggests", "breaks", "conflicts" }) {
            void Declare(string? id, string? range, bool optional = false) {
                if (string.IsNullOrWhiteSpace(id)) return;
                if (key is "breaks" or "conflicts") ConflictDeclarations.Add(new(ModId, id!, Constraint(range), key == "breaks"));
                else AddRequirement(id, range, optional || key != "depends");
            }
            if (json[key] is JObject dependencies) {
                foreach (var pair in dependencies.Properties()) Declare(pair.Name, RangeOf(pair.Value));
            } else if (json[key] is JArray quilt) {
                foreach (var dep in quilt) {
                    if (dep is JObject o) Declare((string?)o["id"], RangeOf(o["versions"]), (bool?)o["optional"] == true || o["unless"] != null);
                    else if (dep.Type == JTokenType.String) Declare((string?)dep, null);
                }
            }
        }
    }

    private void ReadLegacy(JToken info) {
        var mods = info as JArray ?? info["modList"] as JArray;
        if (mods == null) return;
        foreach (var mod in mods.OfType<JObject>()) {
            if (ModId == "") {
                ModId = (string?)mod["modid"] ?? "";
                DeclaredName = (string?)mod["name"];
                Name = DeclaredName ?? ModId;
                Version = (string?)mod["version"] ?? "";
                if (mod["logoFile"]?.Type == JTokenType.String) Icon = (string?)mod["logoFile"];
                if (mod["url"]?.Type == JTokenType.String) Homepage = (string?)mod["url"];
            } else Provide((string?)mod["modid"], (string?)mod["version"]);
            foreach (var key in new[] { "requiredMods", "dependencies" }) {
                if (mod[key] is not JArray list) continue;
                foreach (var item in list) {
                    var dep = item.ToString().Split('@');
                    AddRequirement(dep[0].Split(':').Last(), dep.ElementAtOrDefault(1), key == "dependencies" && !dep[0].StartsWith("required-"));
                }
            }
        }
    }

    // 仅识别 Forge / NeoForge 清单中的标量与依赖表。扫描时完整跳过注释、字符串内的 # 和多行简介。
    private static IEnumerable<string> TomlLines(string text) {
        var line = new StringBuilder();
        int depth = 0;
        for (int i = 0; i < text.Length; i++) {
            char ch = text[i];
            if (ch == '#') {
                while (i < text.Length && text[i] != '\n') i++;
                ch = '\n';
            } else if (ch is '\'' or '"') {
                bool triple = i + 2 < text.Length && text[i + 1] == ch && text[i + 2] == ch;
                if (triple) i += 2;
                else line.Append(ch);
                while (++i < text.Length) {
                    if (!triple) line.Append(text[i]);
                    if (text[i] == '\\' && ch == '"' && i + 1 < text.Length) {
                        i++;
                        if (!triple) line.Append(text[i]);
                    } else if (text[i] == ch) {
                        if (!triple) break;
                        if (i + 2 < text.Length && text[i + 1] == ch && text[i + 2] == ch) { i += 2; break; }
                    }
                }
                continue;
            }
            if (ch == '[') depth++;
            if (ch == ']') depth--;
            if (ch == '\n' && depth == 0) {
                if (line.Length > 0) yield return line.ToString().Trim();
                line.Clear();
            } else line.Append(ch);
        }
        if (line.Length > 0) yield return line.ToString().Trim();
    }

    // NeoForge 的通用包会使用 mods = [{...}]。逗号、花括号、等号也可能出现在简介和版本范围中。
    private static IEnumerable<string> InlineItems(string text) {
        int start = 1, depth = 0;
        char quote = '\0';
        for (int i = 1; i < text.Length - 1; i++) {
            char c = text[i];
            if (quote != '\0') {
                if (c == '\\' && quote == '"') i++;
                else if (c == quote) quote = '\0';
            } else if (c is '"' or '\'') quote = c;
            else if (c is '{' or '[') depth++;
            else if (c is '}' or ']') depth--;
            else if (c == ',' && depth == 0) {
                yield return text.Substring(start, i - start).Trim();
                start = i + 1;
            }
        }
        if (start < text.Length - 1) yield return text.Substring(start, text.Length - start - 1).Trim();
    }

    private void ReadToml(string text, string implementation) {
        string section = "";
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Apply(string header) {
            string Field(string key) => fields.TryGetValue(key, out var v) ? v : "";
            var id = Field("modId");
            if (id == "") return;
            if (header == "mods") {
                var v = Field("version").Replace("${file.jarVersion}", implementation);
                if (ModId != "") Provide(id, v);
                else {
                    ModId = id;
                    Name = DeclaredName = Field("displayName");
                    Icon = Field("logoFile");
                    Homepage = Field("displayURL");
                    Version = v;
                }
            } else if ((header == "dependencies" || header.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase)) &&
                       !Field("side").Equals("SERVER", StringComparison.OrdinalIgnoreCase)) {
                var type = Field("type").ToLowerInvariant();
                var range = Constraint(Field("versionRange"));
                if (type is "incompatible" or "discouraged") {
                    var owner = header.IndexOf('.') < 0 ? ModId : header.Substring(header.IndexOf('.') + 1).Trim('"', '\'');
                    ConflictDeclarations.Add(new(owner, id, range, type == "incompatible"));
                } else AddRequirement(id, range, type == "optional" || Field("mandatory").Equals("false", StringComparison.OrdinalIgnoreCase));
            }
        }

        foreach (var line in TomlLines(text)) {
            if (line.StartsWith("[")) {
                Apply(section);
                section = line.Trim('[', ']', ' ');
                fields.Clear();
                continue;
            }
            int separator = line.IndexOf('=');
            if (separator < 1) continue;
            var key = line.Substring(0, separator).Trim();
            var value = line.Substring(separator + 1).Trim();
            if ((key == "mods" || key == "dependencies" || key.StartsWith("dependencies.", StringComparison.OrdinalIgnoreCase)) &&
                value.StartsWith("[") && value.EndsWith("]")) {
                Apply(section);
                section = "";
                foreach (var entry in InlineItems(value)) {
                    if (!entry.StartsWith("{") || !entry.EndsWith("}")) continue;
                    fields.Clear();
                    foreach (var field in InlineItems(entry)) {
                        int eq = field.IndexOf('=');
                        if (eq > 0) fields[field.Substring(0, eq).Trim()] = field.Substring(eq + 1).Trim().Trim('"', '\'');
                    }
                    Apply(key);
                }
                fields.Clear();
            } else fields[key] = value.Trim('"', '\'');
        }
        Apply(section);
    }
}
