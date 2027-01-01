namespace PCLCS;

/// <summary>手动页与 MCP 共用默认的整合包重要数据及 Mod 设置规则。后面的规则覆盖前面的规则。</summary>
public static class ModpackExportRules {
    public const string ImportantData = "hotai/|bansoukou/|addons/|multiblocked/|modpack-update-checker/|global_packs/|global_resource_packs/|global_data_packs/|optional_data_packs/|moonlight-global-datapacks/|" +
        "maps/|icon.png|mods-resourcepacks/|matmos/|resource_assorts/|resource_assorts.json|patchouli_books/|datapacks/|" +
        "kubejs*/|!kubejs*/probe/|!kubejs*/config/web_server.json|!kubejs*/exported/|!kubejs*/jsconfig.json|!kubejs*/README.txt|" +
        "openloader/|worldshape/|resources/|scripts/|structures/|fontfiles/|oresources/|packmenu/|craftpresence/|pointblanks/|template*/|" +
        // VB Like 的 * 会跨目录，最后恢复世界内的数据包，避免误排同名的函数和进度定义。
        "!template*/playerdata/|!template*/stats/|!template*/advancements/|template*/datapacks/|" +
        "!maps/*/playerdata/|!maps/*/stats/|!maps/*/advancements/|maps/*/datapacks/";
    public const string ModSettings = "config/|!config/jei/world/|!config/worldedit/|config/worldedit/worldedit.properties|!config/spark/|config/spark/config.json|defaultconfigs/|" +
        "journeymap/config/|journeymap/server/|TrashSlotSaveState.json|customfov.txt|gg.essential.mod/|essential/|!essential/*/|!essential/*.jar*|!essential/screenshot-checksum-caches.json|!essential/microsoft_accounts.json|" +
        "paragliderSettings.nbt|local/client_config.json|local/ftbl.json|local/client/sidebar_buttons.json|local/client/ftbutilities.cfg|local/client/ftblib.cfg|local/client/xencraft.cfg|liteloader.properties|default_reference.xml|CustomSkinLoader/CustomSkinLoader.json|!config/tacz/custom/";

    private sealed class Rule(string source) {
        private readonly string pattern = source.TrimStart('!');
        public readonly bool Include = !source.StartsWith("!", StringComparison.Ordinal);
        private readonly Regex? wildcard = source.Contains('*') ? Pattern(source.TrimStart('!')) : null;
        public bool Matches(string path) => wildcard?.IsMatch(path) ??
            (pattern.EndsWith("/", StringComparison.Ordinal) ? path.StartsWith(pattern, StringComparison.OrdinalIgnoreCase)
                : path.Equals(pattern, StringComparison.OrdinalIgnoreCase));
    }

    // 内置规则仅使用 *、目录后缀和 !，玩家自定义的 VB Like 表达式仍由手动导出处理。
    private static Regex Pattern(string rule) => new(@"\A" + Regex.Escape(rule).Replace(@"\*", ".*") +
        (rule.EndsWith("/", StringComparison.Ordinal) ? "" : @"\z"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Rule[] Important = ImportantData.Split('|').Select(s => new Rule(s)).ToArray();
    private static readonly Rule[] Settings = ModSettings.Split('|').Select(s => new Rule(s)).ToArray();

    private static bool Matches(Rule[] rules, string path) {
        for (int i = rules.Length - 1; i >= 0; i--)
            if (rules[i].Matches(path)) return rules[i].Include;
        return false;
    }

    internal static bool IsImportant(string path) => Matches(Important, path);
    internal static bool IsSetting(string path) => Matches(Settings, path);
}
