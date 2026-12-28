namespace PCLCS;

/// <summary>工具声明和参数校验使用同一份白名单。批量项递归复用单项的字段约束。</summary>
internal static class McpTools {
    private static readonly Dictionary<string, JObject> Tools = new(StringComparer.Ordinal);
    private static JObject Choice(params string[] values) => new() {
        ["type"] = "string", ["enum"] = new JArray(values)
    };
    private static JObject Text(int length, string pattern) => new() {
        ["type"] = "string", ["minLength"] = 1, ["maxLength"] = length, ["pattern"] = pattern
    };
    private static JObject Number(int min, int max) => new() {
        ["type"] = "integer", ["minimum"] = min, ["maximum"] = max
    };

    static McpTools() {
        var id = ("instanceId", true, Text(32, "^[a-f0-9]{32}$"));
        var offset = ("offset", false, Number(0, 200000));
        var limit = ("limit", false, Number(1, 100));
        var platform = ("platform", true, Choice("Modrinth", "CurseForge"));
        var project = ("projectId", true, Text(32, "^[A-Za-z0-9]+$"));
        var game = Text(48, "^[a-zA-Z0-9][a-zA-Z0-9._-]*$");
        var kind = Choice("mod", "modpack", "datapack", "resourcepack", "shader");
        var loader = ("loader", true, Choice("Forge", "Fabric", "NeoForge", "LiteLoader"));
        var version = ("versionId", true, Text(32, "^[A-Za-z0-9]+$"));
        var resource = ("kind", true, Choice("mod", "datapack", "resourcepack", "shader"));
        var file = ("file", true, Text(255, @"^[^\\/:*?""<>|]+$"));
        var task = ("taskId", true, Number(1, int.MaxValue));
        Add("pcl_cancel_task", "经确认取消本次服务提交的任务。继续查询到清理结束，不能取消玩家手动任务。", true, false, task);
        Add("pcl_retry_task", "重新校验并请求确认重试已失败或取消的任务，返回新任务 ID。", true, true, task);
        Add("pcl_install_modpack", "新建隔离实例。指定平台、项目和发行 ID，或使用 local 由玩家选择本地 CF / MR 归档。", true, true,
            ("instanceName", true, Text(100, file.Item3["pattern"]!.ToString())),
            ("platform", true, Choice("CurseForge", "Modrinth", "local")), ("projectId", false, project.Item3),
            ("versionId", false, version.Item3), ("includeOptional", false, new JObject { ["type"] = "boolean" }));
        Add("pcl_check_resource_updates", "按平台扫描一页本地文件的兼容更新，返回每项状态及可用发行 ID。", false, true,
            id, platform, ("kind", false, resource.Item3), offset, limit);
        Add("pcl_get_task", "查询本次服务中提交的任务，包括完成状态、错误阶段和测试报告。", false, false,
            ("taskId", true, Number(1, int.MaxValue)));
        Add("pcl_plan_install", "预览指定资源及其必需前置。返回短期 planId，不写入实例。", false, true,
            id, platform, project, version, resource);
        Add("pcl_plan_update", "通过本地文件哈希核实来源，预览升级到指定或最新兼容正式版及所需前置。", false, true,
            id, platform, ("projectId", false, project.Item3), resource, file, ("versionId", false, version.Item3));
        foreach (string operation in new[] { "install", "update" }) {
            var item = (JObject)Tools["pcl_plan_" + operation]["inputSchema"]!.DeepClone();
            ((JObject)item["properties"]!).Remove("instanceId");
            ((JArray)item["required"]!).Remove(item["required"]!.First!);
            var items = new JObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 100, ["items"] = item };
            Add("pcl_plan_batch_" + operation, operation == "install" ? "合并多个安装目标及必需前置，预览后用 pcl_apply_plan 执行。" :
                "按本地文件批量预览更新，合并必需前置，预览后用 pcl_apply_plan 执行。", false, true, id, ("items", true, items));
        }
        Add("pcl_apply_plan", "经确认执行一次资源安装或更新计划，过期或实例已变化时请重新预览。", true, true,
            ("planId", true, id.Item3));
        Add("pcl_rollback", "经确认恢复最近的资源或加载器变更，或恢复整合包更新。使用实例详情中的备份 ID。", true, false,
            id, ("backupId", true, id.Item3), ("scope", true, Choice("instance", "modpack")));
        Add("pcl_update_modpack", "差异更新已有隔离实例。指定关联平台的 versionId，或传 source=local 让玩家选取本地整合包，预览确认后备份更新。", true, true,
            id, ("source", false, Choice("platform", "local")), ("versionId", false, version.Item3));
        Add("pcl_test_modpack", "在隔离目录测试本次导出的整合包。verify 检查内容，install 安装，launch 检查窗口，menu 验证主菜单，world 创建并进入临时世界。运行第三方代码须玩家确认。", true, true,
            ("artifactId", true, id.Item3), ("mode", true, Choice("verify", "install", "launch", "menu", "world")));
        Add("pcl_list_loader_versions", "按游戏版本和加载器列出可用于安装的精确版本号。", false, true,
            ("gameVersion", true, game), loader, offset, limit);
        Add("pcl_check_mod_relations", "检查本地 Mod 前置、冲突、内嵌和解析警告。可按分组筛选，不修改文件。", false, false,
            id, ("group", false, Choice("warning", "conflict", "dependency", "bundled", "impact")), offset, limit);
        Add("pcl_get_mod_impact", "按关系检查中 impact 项的 file 预览停用该 Mod 会影响的文件。", false, false,
            id, file, offset, limit);
        Add("pcl_install_loader", "按确切版本安装加载器。指定 instanceId 会备份并修改该隔离实例，省略则新建。", true, true,
            ("gameVersion", true, game), loader, ("instanceId", false, id.Item3), ("loaderVersion", true, Text(80, "^[A-Za-z0-9][A-Za-z0-9._+-]*$")));
        Add("pcl_install_resource", "确认后将指定发行文件直接安装到隔离实例。自动解析必需的 Mod 前置，不写入存档。", true, true,
            id, platform, project, version, resource);
        var exportFormat = Choice("mrpack", "zip");
        exportFormat["default"] = "mrpack";
        var preset = Choice("configured", "resources", "mods");
        preset["default"] = "configured";
        Add("pcl_export_modpack", "确认后导出离线整合包。format 可选 mrpack（默认）或 zip（普通 ZIP），均使用 Modrinth 清单。mods 仅含 Mod，resources 含四类资源，默认 configured 另含手动页默认的整合包重要数据和筛选后的 Mod 设置。返回 format 和 artifactId。", true, false,
            id, ("preset", false, preset), ("format", false, exportFormat),
            ("packVersion", false, Text(48, "^[a-zA-Z0-9][a-zA-Z0-9._+-]*$")));
        Add("pcl_status", "查看 PCL 版本、实例加载状态、当前可见实例 ID 和本次会话的操作权限。", false, false);
        Add("pcl_list_instances", "列出当前游戏目录中的可见实例。分页从 0 开始，默认 50 条。", false, false, offset, limit);
        Add("pcl_get_instance", "读取实例的游戏版本、加载器、可用性与整合包关联状态。", false, false, id);
        Add("pcl_list_resources", "按实例列出顶层资源文件和禁用状态，不扫描玩家存档。", false, false, id,
            ("kind", false, Choice("mod", "datapack", "resourcepack", "shader")), offset, limit);
        Add("pcl_get_modpack", "读取已关联或自建整合包的版本、平台、项目 ID、第三方更新源状态和清单统计。", false, false, id);
        Add("pcl_verify_modpack", "按安装记录检查整合包资源，列出缺失、变更等状态。可能耗时，不启动游戏。", false, false, id, offset, limit);
        Add("pcl_check_modpack_updates", "从已验证发行平台或已配置的第三方更新地址查询更新，只推荐比当前版本新的正式版。", false, true, id);
        Add("pcl_list_tasks", "列出 PCL 任务栏中的任务 ID、状态和进度，不返回文件路径或日志。", false, false, offset, limit);
        Add("pcl_list_game_versions", "读取启动器加载的 Minecraft 版本列表。", false, false,
            ("type", false, Choice("release", "snapshot", "old_beta", "old_alpha")), offset, limit);
        Add("pcl_search_resources", "在指定平台搜索 Mod、整合包、数据包、资源包或光影包。返回至多 20 个项目。", false, true,
            platform, ("kind", true, kind), ("query", true, Text(80, @"^[\p{L}\p{N} ._+'()-]+$")),
            ("gameVersion", false, game), ("loader", false, Choice("Forge", "Fabric", "NeoForge", "LiteLoader")));
        Add("pcl_list_resource_versions", "列出项目可下载的发行文件、游戏版本与加载器。使用搜索返回的项目 ID。", false, true,
            platform, project, ("gameVersion", false, game), offset, limit);
        Add("pcl_select_instance", "经玩家在 PCL 确认后，切换当前实例。不会启动游戏。", true, false, id);
        Add("pcl_open_page", "经确认打开 PCL 的下载、任务或实例管理页面。管理页面需 instanceId。打开页面不等于已执行更新或导出。", true, true,
            ("page", true, Choice("game", "mod", "modpack", "datapack", "resourcepack", "shader", "tasks",
                "overview", "manage_mods", "manage_resourcepacks", "manage_shaders", "manage_modpack", "export")),
            ("instanceId", false, id.Item3));
        Add("pcl_request_download", "指定 instanceId 时向该实例安装 Mod 和必需前置。省略时仅保存指定文件，由玩家选择位置。", true, true,
            platform, project, version, ("instanceId", false, id.Item3));
        Add("pcl_install_game", "经确认安装一个全新的原版 Minecraft 实例，实例名等于版本号，已有目录不会覆盖。", true, true,
            ("gameVersion", true, Text(48, "^[a-zA-Z0-9][a-zA-Z0-9._ -]*$")));
    }

    private static void Add(string name, string description, bool action, bool online,
            params (string name, bool required, JObject schema)[] fields) {
        var properties = new JObject();
        foreach (var field in fields) properties.Add(field.name, field.schema);
        Tools.Add(name, JObject.FromObject(new {
            name, description,
            inputSchema = new {
                type = "object", properties, additionalProperties = false,
                required = fields.Where(f => f.required).Select(f => f.name).ToArray()
            },
            annotations = new { readOnlyHint = !action, destructiveHint = action, openWorldHint = online }
        }));
    }

    internal static JArray List() => new(Tools.Values.Select(tool => tool.DeepClone()));

    internal static bool Accepts(string name, JObject arguments) {
        if (!Tools.TryGetValue(name, out var tool)) return false;
        if (name == "pcl_update_modpack" && (arguments["source"]?.ToString() == "local") != (arguments["versionId"] == null))
            return false;
        if (name == "pcl_install_modpack") {
            bool local = (string?)arguments["platform"]?.ToString() == "local";
            if ((arguments["versionId"] == null) != local || (arguments["projectId"] == null) != local) return false;
        }
        return AcceptsFields(tool["inputSchema"]!, arguments);
    }

    private static bool AcceptsFields(JToken schema, JObject arguments) {
        if (schema["required"]!.Any(key => arguments[key.ToString()] == null)) return false;
        foreach (var pair in arguments) {
            var field = schema["properties"]![pair.Key];
            if (field == null) return false;
            var value = pair.Value!;
            if ((string?)field["type"] == "array") {
                if (value is not JArray items || items.Count < (int)field["minItems"]! || items.Count > (int)field["maxItems"]! ||
                    items.Any(i => i is not JObject row || !AcceptsFields(field["items"]!, row))) return false;
            } else if ((string?)field["type"] == "boolean") {
                if (value.Type != JTokenType.Boolean) return false;
            } else if ((string?)field["type"] == "integer") {
                if (value.Type != JTokenType.Integer || !int.TryParse(value.ToString(), out int n) ||
                    n < (int)field["minimum"]! || n > (int)field["maximum"]!) return false;
            } else {
                if (value.Type != JTokenType.String) return false;
                var s = value.ToString();
                if (field["enum"] is JArray choices) {
                    if (!choices.Any(item => item.ToString() == s)) return false;
                } else if (s.Length > (int)field["maxLength"]! || string.IsNullOrWhiteSpace(s) ||
                           s.Any(char.IsControl) || !Regex.IsMatch(s, (string)field["pattern"]!)) return false;
            }
        }
        return true;
    }
}

/// <summary>只允许由启动器提供不含内部异常信息的固定错误消息。</summary>
public sealed class McpToolException(string message, string code = "REQUEST_REJECTED") : Exception(message) {
    public string Code { get; } = code;
}
