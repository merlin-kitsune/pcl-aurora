namespace PCLCS;

/// <summary>提取并比较跨平台 Mod / 资源版本号，防止晚上传的旧版本或同版本搬运包引发误判更新。</summary>
public static class ResourceVersionComparer {
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);
    private static readonly Regex LeadingTagRegex = new(@"^(?:\[[^\]]*\]|【[^】]*】|\([^\)]*\))\s*", RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex ExtensionRegex = new(@"(?:\.(?:jar|zip|litemod))(?:\.(?:disabled|old))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex LoaderWordRegex = new(@"(?:^|[-_+.\s])(?:neoforge|neo|forge|fabric|quilt|liteloader|iris|optifine|canvas|vanilla|universal|client|server|lts|mc(?=\d))(?=$|[-_+.\s\d])", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex VersionTokenRegex = new(@"(?:^|[-_+\s])(?:v|r)?(\d+(?:\.\d+)+[A-Za-z]?(?:[._]build[-_.]?\d+(?:[._]\d+)*)?(?:[-+]+[0-9A-Za-z._]+)*)(?=$|[-_+\s])", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex DisplayKnownDependencyRegex = new(@"(?:\s+|\s*\()(?:for|with|on)\s+(?:minecraft|mc|create|forge|neoforge|fabric|quilt|\d).*$", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex DisplayGenericDependencyRegex = new(@"(?:\s+|\s*\()(?:for|with|on)\s+.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex BuildSuffixRegex = new(@"(?:[-_.])build(?:[-_.]?)(\d+(?:[._]\d+)*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);
    private static readonly Regex BuildPrefixRegex = new(@"^build(?:[-_.]?)(\d+(?:[._]\d+)*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexTimeout);

    /// <summary>从原始版本号、文件名或展示名中提取可比较的版本串（去除 MC 版本与加载器标签）。无法可靠识别时返回 null。</summary>
    public static string? Extract(string? rawVersion, string? fileName, string? displayName, string? mcVersion = null) {
        string? extracted = ExtractOne(rawVersion, mcVersion, isDisplayName: false);
        if (extracted != null) return extracted;
        extracted = ExtractOne(fileName, mcVersion, isDisplayName: false);
        if (extracted != null) return extracted;
        return ExtractOne(displayName, mcVersion, isDisplayName: true);
    }

    private static string? ExtractOne(string? input, string? mcVersion, bool isDisplayName) {
        try {
            if (string.IsNullOrWhiteSpace(input)) return null;
            string s = input!.Trim();
            if (s.Length == 0 || s.Length > 256) return null;
            s = ExtensionRegex.Replace(s, "");
            while (LeadingTagRegex.IsMatch(s)) s = LeadingTagRegex.Replace(s, "");
            s = s.Trim();
            if (s.Length == 0) return null;

            if (isDisplayName) {
                string withoutKnownDep = DisplayKnownDependencyRegex.Replace(s, "").Trim();
                if (withoutKnownDep.Length != s.Length) {
                    s = withoutKnownDep;
                } else {
                    string withoutGenericDep = DisplayGenericDependencyRegex.Replace(s, "").Trim();
                    if (withoutGenericDep.Length != s.Length && PickVersionToken(withoutGenericDep, mcVersion) != null) {
                        s = withoutGenericDep;
                    }
                }
                if (s.Length == 0) return null;
            }

            // 先尝试按严格分隔符剥离目标 MC 版本（如 1.21.1、mc1.21.1、1.21）。若剥离后没有版本号则保留原串。
            string stripped = StripNoise(s, mcVersion);
            string? candidate = PickVersionToken(stripped, mcVersion);
            if (candidate != null) return candidate;

            // 避免如 "Faithful 32x - 1.21.1" 或纯 "1.21.1" 被当作 Mod 自身版本号。
            string? unstripped = PickVersionToken(s, mcVersion);
            if (unstripped != null && !IsGameVersionToken(unstripped, mcVersion)) return unstripped;
            return null;
        } catch (RegexMatchTimeoutException) {
            return null;
        }
    }

    private static string StripNoise(string text, string? mcVersion) {
        string result = text;
        if (!string.IsNullOrWhiteSpace(mcVersion)) {
            string mc = mcVersion!.Trim();
            foreach (string pattern in BuildMcPatterns(mc)) {
                string next = Regex.Replace(result, pattern, "-", RegexOptions.IgnoreCase, RegexTimeout);
                if (Regex.IsMatch(next, @"\d", RegexOptions.None, RegexTimeout)) result = next;
            }
        }
        result = LoaderWordRegex.Replace(result, "-");
        return result.Trim('-', '_', '+', '.', ' ');
    }

    private static IEnumerable<string> BuildMcPatterns(string mc) {
        yield return $@"(?:^|[-_+.\s])(?:mc)?{Regex.Escape(mc)}(?=$|[-_+.\s])";
        var parts = mc.Split('.');
        if (parts.Length >= 3 && parts[0] == "1") {
            string minor = parts[0] + "." + parts[1];
            yield return $@"(?:^|[-_+.\s])(?:mc)?{Regex.Escape(minor)}(?=$|[-_+.\s])";
        }
    }

    private static bool IsGameVersionToken(string token, string? mcVersion) {
        if (string.IsNullOrWhiteSpace(mcVersion)) return false;
        string core = token.Split('+', '-')[0];
        string mc = mcVersion!.Trim();
        if (string.Equals(core, mc, StringComparison.OrdinalIgnoreCase)) return true;
        var parts = mc.Split('.');
        return parts.Length >= 3 && parts[0] == "1" && string.Equals(core, parts[0] + "." + parts[1], StringComparison.OrdinalIgnoreCase);
    }

    private static string? PickVersionToken(string text, string? mcVersion) {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string? best = null;
        foreach (Match m in VersionTokenRegex.Matches(text)) {
            string token = m.Groups[1].Value.Trim('-', '_', '+', '.', ' ');
            if (token.Length == 0 || !token.Any(char.IsDigit)) continue;
            // 排除诸如 "32x"、"128x" 之类没有点分的纯材质分辨率；正则表达式已要求至少一个 "."。
            if (IsGameVersionToken(token, mcVersion)) continue;
            // 当存在多个候选时（例如 "integratedcrafting-1.8.3-939"），优先取带点分段数最多且更靠后的版本串。
            if (best == null || token.Count(c => c == '.') >= best.Count(c => c == '.')) best = token;
        }
        if (best == null) return null;
        // 避免剥离加载器/MC 后留下末尾悬空分隔符；保留有效的 +build 元数据。
        best = best.TrimEnd('-', '_', '+');
        // 如原串形如 "1.6.1+build.3249"，保留 build 元数据供同核心版本比较。
        return best.Length > 0 ? best : null;
    }

    private static (string Core, string? Build) SplitBuild(string version) {
        int plus = version.IndexOf('+');
        if (plus >= 0) {
            string core = version.Substring(0, plus).TrimEnd('-', '_', '.');
            string build = version.Substring(plus + 1).Trim('-', '_', '.');
            if (build.Length == 0) return (core.Length > 0 ? core : version, null);
            Match bm = BuildPrefixRegex.Match(build);
            if (bm.Success) build = "build." + bm.Groups[1].Value;
            return (core.Length > 0 ? core : version, build);
        }
        Match sm = BuildSuffixRegex.Match(version);
        if (sm.Success && sm.Index > 0) {
            string core = version.Substring(0, sm.Index).TrimEnd('-', '_', '.');
            if (core.Length > 0) return (core, "build." + sm.Groups[1].Value);
        }
        return (version, null);
    }

    private static int CompareParsed(string left, string right) {
        var (lCore, lBuild) = SplitBuild(left);
        var (rCore, rBuild) = SplitBuild(right);
        int cmp = new MavenComparableVersion(lCore).CompareTo(new MavenComparableVersion(rCore));
        if (cmp != 0) return cmp;
        if (lBuild == null && rBuild == null) return 0;
        if (lBuild == null) return -1;
        if (rBuild == null) return 1;
        return new MavenComparableVersion(lBuild).CompareTo(new MavenComparableVersion(rBuild));
    }

    /// <summary>尝试按提取到的版本号比较两个资源。若两侧均可提取有效版本号，返回 true 并输出比较结果。</summary>
    public static bool TryCompare(string? leftVersion, string? leftFile, string? leftDisplay,
                                  string? rightVersion, string? rightFile, string? rightDisplay,
                                  string? mcVersion, out int result) {
        string? left = Extract(leftVersion, leftFile, leftDisplay, mcVersion);
        string? right = Extract(rightVersion, rightFile, rightDisplay, mcVersion);
        if (left == null || right == null) {
            result = 0;
            return false;
        }
        result = CompareParsed(left, right);
        return true;
    }

    /// <summary>判断候选版本是否为相对当前本地版本的真正更新（防止跨平台晚上传的旧版本/同版本引发降级或乒乓）。</summary>
    public static bool IsNewerUpdate(string? currentHash, DateTime currentReleaseDate,
                                     string? currentVersion, string? currentFile, string? currentDisplay,
                                     string? candidateHash, DateTime candidateReleaseDate,
                                     string? candidateVersion, string? candidateFile, string? candidateDisplay,
                                     string? mcVersion, bool requireNewerDate = false) {
        if (!string.IsNullOrEmpty(currentHash) && !string.IsNullOrEmpty(candidateHash) &&
            string.Equals(currentHash, candidateHash, StringComparison.OrdinalIgnoreCase)) return false;
        if (requireNewerDate && candidateReleaseDate <= currentReleaseDate) return false;
        if (TryCompare(candidateVersion, candidateFile, candidateDisplay, currentVersion, currentFile, currentDisplay, mcVersion, out int cmp)) {
            return cmp > 0;
        }
        return candidateReleaseDate > currentReleaseDate;
    }

    /// <summary>比较两个候选更新版本：优先按版本号比较，无法可靠解析或相等时按发布时间比较。</summary>
    public static int CompareCandidates(DateTime leftReleaseDate, string? leftVersion, string? leftFile, string? leftDisplay,
                                        DateTime rightReleaseDate, string? rightVersion, string? rightFile, string? rightDisplay,
                                        string? mcVersion) {
        if (TryCompare(leftVersion, leftFile, leftDisplay, rightVersion, rightFile, rightDisplay, mcVersion, out int cmp) && cmp != 0) {
            return cmp;
        }
        return leftReleaseDate.CompareTo(rightReleaseDate);
    }
}
