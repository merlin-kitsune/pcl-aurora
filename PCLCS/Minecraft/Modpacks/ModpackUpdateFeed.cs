using System.Globalization;

namespace PCLCS;

public enum ModpackFeedKind {
    JsonManifest,
    GitHubReleases,
    DirectArchive
}

public sealed class ModpackRemoteRelease {
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string Display { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Changelog { get; set; } = "";
    public string ChangelogUrl { get; set; } = "";
    public string? Hash { get; set; }
    public string? Sha1 { get; set; }
    public DateTime ReleaseDate { get; set; } = DateTime.MinValue;
    public string ReleaseType { get; set; } = "release";
    public bool IsDirectArchive { get; set; }

    [JsonIgnore] public string ReleaseTypeDisplay => ReleaseType switch {
        "alpha" => "测试版",
        "beta" => "预览版",
        _ => "正式版"
    };
}

public sealed class ModpackFeedResult {
    public ModpackFeedKind Kind { get; set; }
    public string ResolvedUrl { get; set; } = "";
    public string? ETag { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
    public List<ModpackRemoteRelease> Releases { get; set; } = [];
}

/// <summary>第三方整合包更新源客户端（协议 1：自动识别自定义 JSON 更新清单、GitHub Releases API 与固定直链）。</summary>
public static class ModpackUpdateFeed {
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private const int MaxRedirects = 5;
    private static readonly Regex GitHubRepoRegex = new(
        @"\A/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)(?:/releases(?:/latest)?)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));

    public static string NormalizeUrl(string rawUrl) {
        string trimmed = (rawUrl ?? "").Trim();
        if (!ModpackArchive.ValidUrl(trimmed)) throw new InvalidDataException("请输入不含账号密码的 HTTP 或 HTTPS 更新地址。");
        var uri = new Uri(trimmed);
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)) {
            var match = GitHubRepoRegex.Match(uri.AbsolutePath);
            if (match.Success) {
                string owner = match.Groups[1].Value;
                string repo = match.Groups[2].Value;
                if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo.Substring(0, repo.Length - 4);
                return $"https://api.github.com/repos/{owner}/{repo}/releases";
            }
        }
        return trimmed;
    }

    private static bool IsArchivePath(Uri uri) =>
        !uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) &&
        (uri.AbsolutePath.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    private static string FileNameFromUri(Uri uri) {
        try {
            string name = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
            return string.IsNullOrWhiteSpace(name) ? "modpack.zip" : name;
        } catch {
            return "modpack.zip";
        }
    }

    private static HttpWebResponse? SendWithRedirects(Uri startUri, string method, string? accept, bool allowMethodNotAllowed, CancellationToken token, out Uri finalUri) {
        Uri current = startUri;
        for (int hop = 0; hop <= MaxRedirects; hop++) {
            token.ThrowIfCancellationRequested();
            var request = WebRequest.CreateHttp(current);
            request.Method = method;
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 30000;
            request.UserAgent = "PCL-Aurora";
            if (!string.IsNullOrEmpty(accept)) request.Accept = accept;
            using var cancel = token.Register(request.Abort);
            HttpWebResponse response;
            try {
                response = (HttpWebResponse)request.GetResponse();
            } catch (WebException ex) when (ex.Response is HttpWebResponse errResp) {
                int code = (int)errResp.StatusCode;
                if (code is >= 300 and < 400) {
                    response = errResp;
                } else if (allowMethodNotAllowed && (code is 405 or 501)) {
                    errResp.Dispose();
                    finalUri = current;
                    return null;
                } else {
                    errResp.Dispose();
                    throw;
                }
            }
            if ((int)response.StatusCode is >= 300 and < 400) {
                string? location = response.Headers["Location"];
                response.Dispose();
                if (!Uri.TryCreate(current, location, out var next) || !ModpackArchive.ValidUrl(next.AbsoluteUri) ||
                    (current.Scheme == "https" && next.Scheme != "https")) {
                    throw new IOException("更新地址重定向无效。");
                }
                current = next;
                continue;
            }
            finalUri = current;
            return response;
        }
        throw new IOException("更新地址重定向次数过多。");
    }

    private static ModpackFeedResult BuildDirectResult(string rawUrl, Uri finalUri, HttpWebResponse? response) {
        DateTime? lastModified = null;
        string? etag = null;
        if (response != null) {
            etag = response.Headers["ETag"];
            if (DateTimeOffset.TryParse(response.Headers["Last-Modified"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) {
                lastModified = parsed.UtcDateTime;
            }
        }
        string fileName = FileNameFromUri(finalUri);
        return new ModpackFeedResult {
            Kind = ModpackFeedKind.DirectArchive,
            ResolvedUrl = rawUrl,
            ETag = etag,
            LastModifiedUtc = lastModified,
            Releases = [
                new ModpackRemoteRelease {
                    Id = "direct",
                    Version = "",
                    Display = fileName,
                    DownloadUrl = rawUrl,
                    FileName = fileName,
                    ReleaseDate = lastModified ?? DateTime.MinValue,
                    ReleaseType = "release",
                    IsDirectArchive = true
                }
            ]
        };
    }

    public static ModpackFeedResult Fetch(string updateUrl, CancellationToken token) {
        string normalized = NormalizeUrl(updateUrl);
        var startUri = new Uri(normalized);
        if (IsArchivePath(startUri)) {
            using var headResp = SendWithRedirects(startUri, "HEAD", "*/*", allowMethodNotAllowed: true, token, out var headUri);
            return BuildDirectResult(updateUrl.Trim(), headUri, headResp);
        }

        using var response = SendWithRedirects(startUri, "GET", "application/vnd.github+json, application/json;q=0.9, */*;q=0.5", allowMethodNotAllowed: false, token, out var finalUri)!;
        string contentType = (response.ContentType ?? "").ToLowerInvariant();
        if (contentType.Contains("application/zip") || contentType.Contains("application/x-modrinth-modpack+zip")) {
            return BuildDirectResult(updateUrl.Trim(), finalUri, response);
        }

        using var input = response.GetResponseStream();
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        bool checkedMagic = false;
        int n;
        while ((n = input.Read(chunk, 0, chunk.Length)) > 0) {
            token.ThrowIfCancellationRequested();
            if (buffer.Length + n > MaxJsonBytes) throw new InvalidDataException("更新清单体积过大（超过 4 MB）。");
            buffer.Write(chunk, 0, n);
            if (!checkedMagic && buffer.Length >= 2) {
                checkedMagic = true;
                byte[] head = buffer.GetBuffer();
                if (head[0] == 0x50 && head[1] == 0x4B) {
                    return BuildDirectResult(updateUrl.Trim(), finalUri, response);
                }
            }
        }
        string text = Encoding.UTF8.GetString(buffer.ToArray());
        var result = ParseJson(text, finalUri);
        result.ETag = response.Headers["ETag"];
        if (DateTimeOffset.TryParse(response.Headers["Last-Modified"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lm)) {
            result.LastModifiedUtc = lm.UtcDateTime;
        }
        return result;
    }

    public static ModpackFeedResult ParseJson(string jsonText, Uri baseUri) {
        if (string.IsNullOrWhiteSpace(jsonText)) throw new InvalidDataException("更新清单内容为空。");
        JToken root;
        using (var sr = new StringReader(jsonText))
        using (var reader = new JsonTextReader(sr) { MaxDepth = 48, DateParseHandling = DateParseHandling.None }) {
            root = JToken.Load(reader);
        }

        if (IsGitHubReleasesToken(root)) {
            var ghReleases = ParseGitHubReleases(root, baseUri);
            if (ghReleases.Count == 0) throw new InvalidDataException("GitHub Releases 中未找到可用的 .mrpack 或 .zip 整合包文件。");
            return new ModpackFeedResult {
                Kind = ModpackFeedKind.GitHubReleases,
                ResolvedUrl = baseUri.AbsoluteUri,
                Releases = ghReleases
            };
        }

        var manifestReleases = ParseManifest(root, baseUri);
        if (manifestReleases.Count == 0) throw new InvalidDataException("更新清单中未包含有效的版本记录。");
        return new ModpackFeedResult {
            Kind = ModpackFeedKind.JsonManifest,
            ResolvedUrl = baseUri.AbsoluteUri,
            Releases = manifestReleases
        };
    }

    private static bool IsGitHubReleasesToken(JToken root) {
        if (root is JObject obj) return obj["tag_name"] != null && obj["assets"] is JArray;
        if (root is JArray arr && arr.Count > 0) {
            return arr.OfType<JObject>().Any(o => o["tag_name"] != null && o["assets"] is JArray);
        }
        return false;
    }

    private static List<ModpackRemoteRelease> ParseGitHubReleases(JToken root, Uri baseUri) {
        var items = root is JArray arr ? arr.OfType<JObject>() : [((JObject)root)];
        var results = new List<ModpackRemoteRelease>();
        foreach (var obj in items) {
            if ((bool?)obj["draft"] == true) continue;
            var assets = (obj["assets"] as JArray)?.OfType<JObject>().ToList();
            if (assets == null || assets.Count == 0) continue;
            var candidates = assets.Where(a => {
                string name = (string?)a["name"] ?? "";
                return name.EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase) ||
                       name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            }).ToList();
            if (candidates.Count == 0) continue;
            var clientOnly = candidates.Where(a => ((string?)a["name"] ?? "").IndexOf("server", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            if (clientOnly.Count == 0) continue;
            var picked = clientOnly.FirstOrDefault(a => ((string?)a["name"] ?? "").EndsWith(".mrpack", StringComparison.OrdinalIgnoreCase)) ?? clientOnly[0];
            string? downloadUrl = ResolveSafeUrl((string?)picked["browser_download_url"], baseUri);
            if (downloadUrl == null) continue;
            string tag = ((string?)obj["tag_name"] ?? "").Trim();
            string name = ((string?)obj["name"] ?? "").Trim();
            string display = name.Length > 0 ? name : tag;
            string fileName = ((string?)picked["name"] ?? FileNameFromUri(new Uri(downloadUrl))).Trim();
            string? htmlUrl = ResolveSafeUrl((string?)obj["html_url"], baseUri);
            bool prerelease = (bool?)obj["prerelease"] == true;
            DateTime date = ParseDate((string?)obj["published_at"] ?? (string?)obj["created_at"]);
            string id = ((string?)obj["id"])?.Trim() ?? (tag.Length > 0 ? tag : fileName);
            var (ghHash, ghSha1) = ExtractDigests(picked);
            results.Add(new ModpackRemoteRelease {
                Id = id,
                Version = tag.Length > 0 ? tag : display,
                Display = display.Length > 0 ? display : fileName,
                DownloadUrl = downloadUrl,
                FileName = fileName,
                Changelog = ((string?)obj["body"] ?? "").Trim(),
                ChangelogUrl = htmlUrl ?? "",
                Hash = ghHash,
                Sha1 = ghSha1,
                ReleaseDate = date,
                ReleaseType = prerelease ? "beta" : "release"
            });
        }
        return results.OrderByDescending(r => r.ReleaseDate).ToList();
    }

    private static List<ModpackRemoteRelease> ParseManifest(JToken root, Uri baseUri) {
        IEnumerable<JObject> entries;
        if (root is JArray topArray) {
            entries = topArray.OfType<JObject>();
        } else if (root is JObject obj) {
            if (obj["versions"] is JArray versions) entries = versions.OfType<JObject>();
            else if (obj["releases"] is JArray releases) entries = releases.OfType<JObject>();
            else if (obj["files"] is JArray files && obj["downloadUrl"] == null && obj["url"] == null && obj["download"] == null) entries = files.OfType<JObject>();
            else entries = [obj];
        } else {
            return [];
        }

        var results = new List<ModpackRemoteRelease>();
        bool hasAnyDate = false;
        int index = 0;
        foreach (var item in entries) {
            string? rawDownload = FirstNonEmpty(item, "downloadUrl", "url", "download");
            string? downloadUrl = ResolveSafeUrl(rawDownload, baseUri);
            if (downloadUrl == null) continue;
            string version = FirstNonEmpty(item, "version", "versionId", "tag", "id") ?? "";
            string display = FirstNonEmpty(item, "name", "title", "display") ?? (version.Length > 0 ? version : FileNameFromUri(new Uri(downloadUrl)));
            string fileName = FirstNonEmpty(item, "fileName", "filename") ?? FileNameFromUri(new Uri(downloadUrl));
            string changelog = FirstNonEmpty(item, "changelog", "notes", "description") ?? "";
            string changelogUrl = ResolveSafeUrl(FirstNonEmpty(item, "changelogUrl", "url_changelog", "html_url", "pageUrl"), baseUri) ?? "";
            DateTime date = ParseDate(FirstNonEmpty(item, "releaseDate", "date", "publishedAt", "published_at"));
            if (date != DateTime.MinValue) hasAnyDate = true;
            string rawType = (FirstNonEmpty(item, "releaseType", "type") ?? "release").ToLowerInvariant();
            string releaseType = rawType switch {
                "alpha" => "alpha",
                "beta" or "prerelease" or "pre-release" => "beta",
                _ => "release"
            };
            string id = FirstNonEmpty(item, "id", "version", "versionId", "tag") ?? $"r{index}";
            var (itemHash, itemSha1) = ExtractDigests(item);
            results.Add(new ModpackRemoteRelease {
                Id = id,
                Version = version.Length > 0 ? version : display,
                Display = display,
                DownloadUrl = downloadUrl,
                FileName = fileName,
                Changelog = changelog,
                ChangelogUrl = changelogUrl,
                Hash = itemHash,
                Sha1 = itemSha1,
                ReleaseDate = date,
                ReleaseType = releaseType
            });
            index++;
        }
        if (hasAnyDate) return results.OrderByDescending(r => r.ReleaseDate).ToList();
        return results;
    }

    private static string? FirstNonEmpty(JObject obj, params string[] keys) {
        foreach (string key in keys) {
            string? val = ((string?)obj[key])?.Trim();
            if (!string.IsNullOrEmpty(val)) return val;
        }
        return null;
    }

    private static (string? BestHash, string? Sha1) ExtractDigests(JObject obj) {
        string? best = null;
        string? sha1 = null;
        void Consider(string? raw, bool isSha1Key) {
            string? val = raw?.Trim().ToLowerInvariant();
            if (val == null || !ModpackPaths.IsDigest(val)) return;
            if (best == null) best = val;
            if (sha1 == null && val.Length == 40 && (isSha1Key || raw != null)) sha1 = val;
        }
        foreach (string key in new[] { "sha512", "sha1", "md5", "hash" }) {
            Consider(obj[key]?.Type == JTokenType.String ? (string?)obj[key] : null, key == "sha1");
        }
        if (obj["hashes"] is JObject hashes) {
            foreach (string key in new[] { "sha512", "sha1", "md5" }) {
                Consider(hashes[key]?.Type == JTokenType.String ? (string?)hashes[key] : null, key == "sha1");
            }
        }
        return (best, sha1);
    }

    private static string? ResolveSafeUrl(string? raw, Uri baseUri) {
        string trimmed = (raw ?? "").Trim();
        if (trimmed.Length == 0) return null;
        if (!Uri.TryCreate(baseUri, trimmed, out var uri)) return null;
        if (!ModpackArchive.ValidUrl(uri.AbsoluteUri)) return null;
        if (baseUri.Scheme == "https" && uri.Scheme != "https") return null;
        return uri.AbsoluteUri;
    }

    private static DateTime ParseDate(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) return DateTime.MinValue;
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) {
            return dto.UtcDateTime;
        }
        return DateTime.MinValue;
    }

    /// <summary>在远程发行列表中查找推荐的新版本；直链模式或已是最新时返回 null。</summary>
    public static ModpackRemoteRelease? FindRecommendedUpdate(ModpackInfo current, IList<ModpackRemoteRelease> releases) {
        if (current == null || releases == null || releases.Count == 0) return null;
        var ordered = releases.Where(r => !r.IsDirectArchive)
            .OrderByDescending(r => r.ReleaseType == "release")
            .ThenByDescending(r => r.ReleaseDate)
            .ToList();
        if (ordered.Count == 0) return null;

        ModpackRemoteRelease? best = null;
        foreach (var release in ordered) {
            string? matchHash = !string.IsNullOrEmpty(release.Sha1) ? release.Sha1 : release.Hash;
            if (!string.IsNullOrEmpty(matchHash) && !string.IsNullOrEmpty(current.ArchiveHash) &&
                string.Equals(matchHash, current.ArchiveHash, StringComparison.OrdinalIgnoreCase)) continue;
            bool isNewer = false;
            if (ResourceVersionComparer.TryCompare(release.Version, release.FileName, release.Display,
                    current.DisplayVersion, null, current.Version, current.Game, out int cmp)) {
                isNewer = cmp > 0;
            } else if (!string.IsNullOrWhiteSpace(release.Version) &&
                       !string.Equals(release.Version.Trim(), current.DisplayVersion.Trim(), StringComparison.OrdinalIgnoreCase)) {
                isNewer = release.ReleaseDate > current.InstalledUtc ||
                          (release.ReleaseDate == DateTime.MinValue && releases.Count == 1);
            }
            if (!isNewer) continue;
            if (best == null) {
                best = release;
                continue;
            }
            // 正式版优先；同级别时按版本号/发布时间取更高者
            if (best.ReleaseType == "release" && release.ReleaseType != "release") continue;
            if (ResourceVersionComparer.CompareCandidates(
                    release.ReleaseDate, release.Version, release.FileName, release.Display,
                    best.ReleaseDate, best.Version, best.FileName, best.Display, current.Game) > 0) {
                best = release;
            }
        }
        return best;
    }
}
