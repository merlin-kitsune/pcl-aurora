using System.Globalization;
using System.IO.Compression;

namespace PCLCS;

public enum ModpackFeedKind {
    JsonManifest,
    GitHubReleases,
    DirectArchive
}

public enum ModpackVersionRelation {
    Unknown,
    Same,
    Upgrade,
    Downgrade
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
    public string PackName { get; set; } = "";
    public string EnvironmentName { get; set; } = "";
    public string? RemoteETag { get; set; }
    public DateTime? RemoteLastModifiedUtc { get; set; }
    public long ContentLength { get; set; }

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

/// <summary>第三方整合包更新源客户端（协议 1：自动识别自定义 JSON 更新清单、GitHub Releases API 与固定直链，支持 HTTP Range 轻量版本探测与语义版本比对）。</summary>
public static class ModpackUpdateFeed {
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private const int MaxRedirects = 10;
    private const int MaxPeekTailBytes = 128 * 1024;
    private const int MaxCentralDirBytes = 4 * 1024 * 1024;
    private const int MaxIndexCompressedBytes = 2 * 1024 * 1024;
    private const int MaxIndexUncompressedBytes = 8 * 1024 * 1024;
    private const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) PCL-Aurora";

    private static readonly Regex GitHubRepoRegex = new(
        @"\A/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)(?:/releases(?:/latest)?)?/?\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
    private static readonly Regex GitHubReleaseTagRegex = new(
        @"\A/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/releases/tag/([^/?#]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
    private static readonly Regex GitHubBlobRegex = new(
        @"\A/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+)/blob/(.+)\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
    private static readonly Regex SingleNumberVersionRegex = new(
        @"\A(?:v|r)?(\d+)\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
    private static readonly Regex LeadingChannelRegex = new(
        @"\A(dev|snapshot|nightly|alpha|beta|rc|pre)[-_\s]+(.+)\z",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
    private static readonly Regex ContentRangeTotalRegex = new(
        @"/(\d+)\s*\z",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));

    private sealed class RemoteArchivePeek {
        public string Name = "";
        public string Version = "";
        public string Summary = "";
        public string Game = "";
        public string Loader = "";
        public string LoaderVersion = "";
        public string EnvironmentName => string.IsNullOrEmpty(Game) ? "" :
            Game + (string.IsNullOrEmpty(Loader) ? " · 原版" : $" · {Loader} {LoaderVersion}".TrimEnd());
    }

    public static string NormalizeUrl(string rawUrl) {
        string trimmed = (rawUrl ?? "").Trim();
        if (!ModpackArchive.ValidUrl(trimmed)) throw new InvalidDataException("请输入不含账号密码的 HTTP 或 HTTPS 更新地址。");
        var uri = new Uri(trimmed);
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)) {
            var repoMatch = GitHubRepoRegex.Match(uri.AbsolutePath);
            if (repoMatch.Success) {
                string owner = repoMatch.Groups[1].Value;
                string repo = repoMatch.Groups[2].Value;
                if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo.Substring(0, repo.Length - 4);
                return $"https://api.github.com/repos/{owner}/{repo}/releases";
            }
            var tagMatch = GitHubReleaseTagRegex.Match(uri.AbsolutePath);
            if (tagMatch.Success) {
                string owner = tagMatch.Groups[1].Value;
                string repo = tagMatch.Groups[2].Value;
                string tag = tagMatch.Groups[3].Value;
                if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo.Substring(0, repo.Length - 4);
                return $"https://api.github.com/repos/{owner}/{repo}/releases/tags/{tag}";
            }
            var blobMatch = GitHubBlobRegex.Match(uri.AbsolutePath);
            if (blobMatch.Success) {
                string owner = blobMatch.Groups[1].Value;
                string repo = blobMatch.Groups[2].Value;
                string rest = blobMatch.Groups[3].Value;
                if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo.Substring(0, repo.Length - 4);
                return $"https://raw.githubusercontent.com/{owner}/{repo}/{rest}";
            }
        }
        return trimmed;
    }

    public static IReadOnlyList<string> BuildDownloadUrls(string url) {
        string trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0) return [];
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) {
            string host = uri.Host.ToLowerInvariant();
            if (host is "github.com" or "www.github.com" or "raw.githubusercontent.com" or "api.github.com") {
                return [trimmed, "https://gh-proxy.com/" + trimmed];
            }
        }
        return [trimmed];
    }

    private static string StripLeadingV(string value) {
        if (value.Length >= 2 && (value[0] == 'v' || value[0] == 'V') && char.IsDigit(value[1])) {
            return value.Substring(1);
        }
        return value;
    }

    private static (string Stripped, int Rank) ExtractChannel(string version) {
        var match = LeadingChannelRegex.Match(version);
        if (!match.Success) return (version, 4);
        string tag = match.Groups[1].Value.ToLowerInvariant();
        int rank = tag switch {
            "dev" or "snapshot" or "nightly" => 0,
            "alpha" => 1,
            "beta" => 2,
            "rc" or "pre" => 3,
            _ => 4
        };
        return (match.Groups[2].Value.Trim(), rank);
    }

    public static ModpackVersionRelation CompareVersion(string? targetVersion, string? currentVersion, string? mcVersion = null) {
        string target = (targetVersion ?? "").Trim();
        string current = (currentVersion ?? "").Trim();
        if (target.Length == 0 || current.Length == 0) return ModpackVersionRelation.Unknown;
        if (string.Equals(StripLeadingV(target), StripLeadingV(current), StringComparison.OrdinalIgnoreCase)) {
            return ModpackVersionRelation.Same;
        }
        var (tCore, tRank) = ExtractChannel(target);
        var (cCore, cRank) = ExtractChannel(current);
        if (ResourceVersionComparer.TryCompare(tCore, null, null, cCore, null, null, mcVersion, out int cmp)) {
            if (cmp != 0) return cmp > 0 ? ModpackVersionRelation.Upgrade : ModpackVersionRelation.Downgrade;
            if (tRank != cRank) return tRank > cRank ? ModpackVersionRelation.Upgrade : ModpackVersionRelation.Downgrade;
            return ModpackVersionRelation.Same;
        }
        var tm = SingleNumberVersionRegex.Match(tCore);
        var cm = SingleNumberVersionRegex.Match(cCore);
        if (tm.Success && cm.Success &&
            long.TryParse(tm.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long tv) &&
            long.TryParse(cm.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long cv)) {
            if (tv != cv) return tv > cv ? ModpackVersionRelation.Upgrade : ModpackVersionRelation.Downgrade;
            if (tRank != cRank) return tRank > cRank ? ModpackVersionRelation.Upgrade : ModpackVersionRelation.Downgrade;
            return ModpackVersionRelation.Same;
        }
        return ModpackVersionRelation.Unknown;
    }

    public static bool IsSameVersion(string? a, string? b, string? mcVersion = null) =>
        CompareVersion(a, b, mcVersion) == ModpackVersionRelation.Same;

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

    private static bool IsHttp404(Exception ex) =>
        ex.Message.Contains("HTTP 404") ||
        (ex.InnerException is WebException web && web.Response is HttpWebResponse resp && (int)resp.StatusCode == 404);

    private static HttpWebResponse? SendWithRedirects(
        Uri startUri,
        string method,
        string? accept,
        bool allowHeadFallback,
        CancellationToken token,
        out Uri finalUri,
        long? rangeStart = null,
        long? rangeEnd = null) {
        Uri current = startUri;
        for (int hop = 0; hop <= MaxRedirects; hop++) {
            token.ThrowIfCancellationRequested();
            var request = WebRequest.CreateHttp(current);
            request.Method = method;
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 30000;
            request.UserAgent = DefaultUserAgent;
            if (!string.IsNullOrEmpty(accept)) request.Accept = accept;
            if (rangeStart.HasValue && rangeEnd.HasValue) request.AddRange(rangeStart.Value, rangeEnd.Value);
            using var cancel = token.Register(request.Abort);
            HttpWebResponse response;
            try {
                response = (HttpWebResponse)request.GetResponse();
            } catch (WebException ex) when (ex.Response is HttpWebResponse errResp) {
                int code = (int)errResp.StatusCode;
                string desc = errResp.StatusDescription ?? "";
                if (code is >= 300 and < 400) {
                    response = errResp;
                } else if (allowHeadFallback && (code is 400 or 403 or 405 or 501)) {
                    errResp.Dispose();
                    finalUri = current;
                    return null;
                } else {
                    errResp.Dispose();
                    throw new IOException($"服务器返回 HTTP {code}（{desc}）".TrimEnd(), ex);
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

    private static DateTime? ParseHttpLastModified(HttpWebResponse? response) {
        if (response == null) return null;
        if (DateTimeOffset.TryParse(response.Headers["Last-Modified"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) {
            return parsed.UtcDateTime;
        }
        return null;
    }

    private static long ParseContentRangeTotal(HttpWebResponse response) {
        string? rangeHeader = response.Headers["Content-Range"];
        if (!string.IsNullOrEmpty(rangeHeader)) {
            var match = ContentRangeTotalRegex.Match(rangeHeader);
            if (match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long total)) {
                return total;
            }
        }
        return response.ContentLength > 0 ? response.ContentLength : -1;
    }

    private static byte[] ReadBounded(Stream input, int maxBytes, CancellationToken token) {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = input.Read(chunk, 0, chunk.Length)) > 0) {
            token.ThrowIfCancellationRequested();
            if (buffer.Length + read > maxBytes) throw new InvalidDataException("远端清单超出读取上限。");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static byte[]? FetchRangeBytes(Uri uri, long start, long end, int maxBytes, CancellationToken token) {
        if (start < 0 || end < start) return null;
        using var resp = SendWithRedirects(uri, "GET", "*/*", allowHeadFallback: false, token, out _, start, end);
        if (resp == null || resp.StatusCode != HttpStatusCode.PartialContent) return null;
        using var stream = resp.GetResponseStream();
        return ReadBounded(stream, maxBytes, token);
    }

    private static RemoteArchivePeek? TryPeekRemoteArchive(Uri finalUri, long totalSize, CancellationToken token) {
        if (totalSize < 22) return null;
        try {
            int tailLen = (int)Math.Min(totalSize, MaxPeekTailBytes);
            long tailStart = totalSize - tailLen;
            var tail = FetchRangeBytes(finalUri, tailStart, totalSize - 1, MaxPeekTailBytes, token);
            if (tail == null || tail.Length < 22) return null;

            int eocdPos = -1;
            for (int i = tail.Length - 22; i >= 0; i--) {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06) {
                    ushort commentLen = BitConverter.ToUInt16(tail, i + 20);
                    if (i + 22 + commentLen == tail.Length) {
                        eocdPos = i;
                        break;
                    }
                }
            }
            if (eocdPos < 0) return null;

            uint cdSize = BitConverter.ToUInt32(tail, eocdPos + 12);
            uint cdOffset = BitConverter.ToUInt32(tail, eocdPos + 16);
            if (cdSize == 0 || cdSize == uint.MaxValue || cdOffset == uint.MaxValue ||
                cdSize > MaxCentralDirBytes || (long)cdOffset + cdSize > totalSize) {
                return null;
            }

            byte[]? cdBytes;
            if (cdOffset >= tailStart && (long)(cdOffset - tailStart) + cdSize <= tail.Length) {
                cdBytes = new byte[cdSize];
                Array.Copy(tail, (int)(cdOffset - tailStart), cdBytes, 0, (int)cdSize);
            } else {
                cdBytes = FetchRangeBytes(finalUri, cdOffset, (long)cdOffset + cdSize - 1, MaxCentralDirBytes, token);
            }
            if (cdBytes == null || cdBytes.Length < 46) return null;

            var candidates = new List<(string Name, ushort Method, uint CompSize, uint UncompSize, uint LocalOffset)>();
            int pos = 0;
            while (pos + 46 <= cdBytes.Length &&
                   cdBytes[pos] == 0x50 && cdBytes[pos + 1] == 0x4B && cdBytes[pos + 2] == 0x01 && cdBytes[pos + 3] == 0x02) {
                ushort method = BitConverter.ToUInt16(cdBytes, pos + 10);
                uint compSize = BitConverter.ToUInt32(cdBytes, pos + 20);
                uint uncompSize = BitConverter.ToUInt32(cdBytes, pos + 24);
                ushort fnLen = BitConverter.ToUInt16(cdBytes, pos + 28);
                ushort exLen = BitConverter.ToUInt16(cdBytes, pos + 30);
                ushort cmLen = BitConverter.ToUInt16(cdBytes, pos + 32);
                uint localOffset = BitConverter.ToUInt32(cdBytes, pos + 42);
                if (pos + 46 + fnLen > cdBytes.Length) break;
                string entryName = Encoding.UTF8.GetString(cdBytes, pos + 46, fnLen);
                pos += 46 + fnLen + exLen + cmLen;

                int slashCount = entryName.Count(c => c == '/');
                if (slashCount <= 1 &&
                    (entryName.Equals("modrinth.index.json", StringComparison.OrdinalIgnoreCase) ||
                     entryName.EndsWith("/modrinth.index.json", StringComparison.OrdinalIgnoreCase) ||
                     entryName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                     entryName.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))) {
                    candidates.Add((entryName, method, compSize, uncompSize, localOffset));
                }
            }

            if (candidates.Count == 0) return null;
            var picked = candidates.FirstOrDefault(c => c.Name.Equals("modrinth.index.json", StringComparison.OrdinalIgnoreCase));
            if (picked.Name == null) picked = candidates.FirstOrDefault(c => c.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
            if (picked.Name == null && candidates.Count == 1) picked = candidates[0];
            if (picked.Name == null) return null;
            if ((picked.Method is not (0 or 8)) || picked.CompSize > MaxIndexCompressedBytes ||
                picked.UncompSize > MaxIndexUncompressedBytes || picked.LocalOffset == uint.MaxValue) {
                return null;
            }

            long rangeEnd = Math.Min(totalSize - 1, (long)picked.LocalOffset + 30 + 1024 + picked.CompSize - 1);
            var localChunk = FetchRangeBytes(finalUri, picked.LocalOffset, rangeEnd, (int)(30 + 1024 + picked.CompSize), token);
            if (localChunk == null || localChunk.Length < 30 ||
                localChunk[0] != 0x50 || localChunk[1] != 0x4B || localChunk[2] != 0x03 || localChunk[3] != 0x04) {
                return null;
            }
            ushort lfhFnLen = BitConverter.ToUInt16(localChunk, 26);
            ushort lfhExLen = BitConverter.ToUInt16(localChunk, 28);
            int dataOffset = 30 + lfhFnLen + lfhExLen;
            if (dataOffset + picked.CompSize > localChunk.Length) return null;

            byte[] jsonBytes;
            if (picked.Method == 0) {
                jsonBytes = new byte[picked.CompSize];
                Array.Copy(localChunk, dataOffset, jsonBytes, 0, (int)picked.CompSize);
            } else {
                using var compStream = new MemoryStream(localChunk, dataOffset, (int)picked.CompSize, writable: false);
                using var deflate = new DeflateStream(compStream, CompressionMode.Decompress);
                jsonBytes = ReadBounded(deflate, MaxIndexUncompressedBytes, token);
            }

            string jsonText = Encoding.UTF8.GetString(jsonBytes);
            JObject doc;
            using (var sr = new StringReader(jsonText))
            using (var reader = new JsonTextReader(sr) { MaxDepth = 32, DateParseHandling = DateParseHandling.None }) {
                doc = JObject.Load(reader);
            }

            bool isMr = picked.Name.EndsWith("modrinth.index.json", StringComparison.OrdinalIgnoreCase);
            var peek = new RemoteArchivePeek {
                Name = ((string?)doc["name"] ?? "").Trim(),
                Version = ((string?)doc[isMr ? "versionId" : "version"] ?? "").Trim(),
                Summary = ((string?)doc["summary"] ?? "").Trim()
            };
            if (isMr && doc["dependencies"] is JObject deps) {
                peek.Game = ((string?)deps["minecraft"] ?? "").Trim();
                foreach (var prop in deps.Properties().Where(p => p.Name != "minecraft")) {
                    string loader = prop.Name.ToLowerInvariant() switch {
                        "fabric-loader" or "fabric" => "Fabric",
                        "forge" => "Forge",
                        "neoforge" or "neo-forge" => "NeoForge",
                        _ => prop.Name
                    };
                    peek.Loader = loader;
                    peek.LoaderVersion = prop.Value.ToString().Trim();
                    break;
                }
            } else if (!isMr && doc["minecraft"] is JObject mc) {
                peek.Game = ((string?)mc["version"] ?? "").Trim();
                var firstLoader = (mc["modLoaders"] as JArray)?.OfType<JObject>().FirstOrDefault();
                if (firstLoader != null) {
                    var parts = ((string?)firstLoader["id"] ?? "").Split(['-'], 2);
                    if (parts.Length == 2) {
                        peek.Loader = parts[0].ToLowerInvariant() switch {
                            "fabric-loader" or "fabric" => "Fabric",
                            "forge" => "Forge",
                            "neoforge" or "neo-forge" => "NeoForge",
                            _ => parts[0]
                        };
                        peek.LoaderVersion = parts[1].Trim();
                    }
                }
            }
            return peek;
        } catch (OperationCanceledException) {
            throw;
        } catch {
            return null;
        }
    }

    private static ModpackFeedResult BuildDirectResult(
        string rawUrl,
        Uri finalUri,
        string? etag,
        DateTime? lastModified,
        long contentLength,
        RemoteArchivePeek? peek) {
        string fileName = FileNameFromUri(finalUri);
        string version = peek?.Version ?? "";
        string packName = peek?.Name ?? "";
        string display = !string.IsNullOrEmpty(packName) && !string.IsNullOrEmpty(version)
            ? $"{packName} {version}"
            : (!string.IsNullOrEmpty(version) ? version : fileName);
        return new ModpackFeedResult {
            Kind = ModpackFeedKind.DirectArchive,
            ResolvedUrl = rawUrl,
            ETag = etag,
            LastModifiedUtc = lastModified,
            Releases = [
                new ModpackRemoteRelease {
                    Id = "direct",
                    Version = version,
                    PackName = packName,
                    EnvironmentName = peek?.EnvironmentName ?? "",
                    Display = display,
                    DownloadUrl = rawUrl,
                    FileName = fileName,
                    Changelog = peek?.Summary ?? "",
                    ReleaseDate = lastModified ?? DateTime.MinValue,
                    ReleaseType = "release",
                    IsDirectArchive = true,
                    RemoteETag = etag,
                    RemoteLastModifiedUtc = lastModified,
                    ContentLength = contentLength
                }
            ]
        };
    }

    public static ModpackFeedResult Fetch(string updateUrl, CancellationToken token) {
        string normalized = NormalizeUrl(updateUrl);
        var candidates = BuildDownloadUrls(normalized);
        Exception? lastError = null;
        for (int i = 0; i < candidates.Count; i++) {
            token.ThrowIfCancellationRequested();
            try {
                return FetchOnce(normalized, new Uri(candidates[i]), token);
            } catch (OperationCanceledException) {
                throw;
            } catch (Exception ex) {
                lastError = ex;
                if (IsHttp404(ex) || i == candidates.Count - 1) throw;
            }
        }
        throw lastError ?? new IOException("检查第三方更新源失败。");
    }

    private static ModpackFeedResult FetchOnce(string canonicalUrl, Uri startUri, CancellationToken token) {
        if (IsArchivePath(startUri)) {
            string? etag = null;
            DateTime? lastModified = null;
            long totalSize = -1;
            Uri finalUri;
            using var headResp = SendWithRedirects(startUri, "HEAD", "*/*", allowHeadFallback: true, token, out finalUri);
            if (headResp != null) {
                etag = headResp.Headers["ETag"];
                lastModified = ParseHttpLastModified(headResp);
                if (headResp.ContentLength > 0) totalSize = headResp.ContentLength;
            } else {
                // 部分预签名 URL / 对象存储拒绝 HEAD（403/405/400/501），改用 Range GET 探测魔数与体积
                using var probeResp = SendWithRedirects(startUri, "GET", "*/*", allowHeadFallback: false, token, out finalUri, 0, 3);
                if (probeResp != null) {
                    etag = probeResp.Headers["ETag"];
                    lastModified = ParseHttpLastModified(probeResp);
                    totalSize = ParseContentRangeTotal(probeResp);
                    using var stream = probeResp.GetResponseStream();
                    var head = new byte[4];
                    int got = 0;
                    while (got < 4) {
                        int n = stream.Read(head, got, 4 - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (!ModpackArchive.IsZipMagic(head, got)) {
                        throw new InvalidDataException("更新地址返回的不是有效的 ZIP 或 MRPACK 整合包文件。");
                    }
                }
            }
            var peek = totalSize >= 22 ? TryPeekRemoteArchive(finalUri, totalSize, token) : null;
            return BuildDirectResult(canonicalUrl, finalUri, etag, lastModified, totalSize, peek);
        }

        string contentType;
        string? respEtag;
        DateTime? respLm;
        long respLen;
        Uri resolvedUri;
        bool isZip = false;
        byte[] jsonBuffer;
        using (var response = SendWithRedirects(startUri, "GET", "application/vnd.github+json, application/json;q=0.9, */*;q=0.5", allowHeadFallback: false, token, out resolvedUri)!) {
            contentType = (response.ContentType ?? "").ToLowerInvariant();
            respEtag = response.Headers["ETag"];
            respLm = ParseHttpLastModified(response);
            respLen = response.ContentLength;
            if (contentType.Contains("application/zip") || contentType.Contains("application/x-modrinth-modpack+zip")) {
                isZip = true;
                jsonBuffer = [];
            } else {
                using var input = response.GetResponseStream();
                using var buffer = new MemoryStream();
                var chunk = new byte[16 * 1024];
                bool checkedMagic = false;
                int read;
                while ((read = input.Read(chunk, 0, chunk.Length)) > 0) {
                    token.ThrowIfCancellationRequested();
                    if (buffer.Length + read > MaxJsonBytes) throw new InvalidDataException("更新清单体积过大（超过 4 MB）。");
                    buffer.Write(chunk, 0, read);
                    if (!checkedMagic && buffer.Length >= 4) {
                        checkedMagic = true;
                        byte[] head = buffer.GetBuffer();
                        if (ModpackArchive.IsZipMagic(head, (int)buffer.Length)) {
                            isZip = true;
                            break;
                        }
                    }
                }
                jsonBuffer = isZip ? [] : buffer.ToArray();
            }
        }
        if (isZip) {
            var peek = respLen >= 22 ? TryPeekRemoteArchive(resolvedUri, respLen, token) : null;
            return BuildDirectResult(canonicalUrl, resolvedUri, respEtag, respLm, respLen, peek);
        }
        string text = Encoding.UTF8.GetString(jsonBuffer);
        var result = ParseJson(text, resolvedUri);
        result.ETag = respEtag;
        result.LastModifiedUtc = respLm;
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

    /// <summary>在远程发行列表中查找推荐的新版本；无可用版本号的直链或已是最新时返回 null。</summary>
    public static ModpackRemoteRelease? FindRecommendedUpdate(ModpackInfo current, IList<ModpackRemoteRelease> releases) {
        if (current == null || releases == null || releases.Count == 0) return null;
        var ordered = releases.Where(r => !r.IsDirectArchive || !string.IsNullOrWhiteSpace(r.Version))
            .OrderByDescending(r => r.ReleaseType == "release")
            .ThenByDescending(r => r.ReleaseDate)
            .ToList();
        if (ordered.Count == 0) return null;

        ModpackRemoteRelease? best = null;
        foreach (var release in ordered) {
            string? matchHash = !string.IsNullOrEmpty(release.Sha1) ? release.Sha1 : release.Hash;
            if (!string.IsNullOrEmpty(matchHash) && !string.IsNullOrEmpty(current.ArchiveHash) &&
                string.Equals(matchHash, current.ArchiveHash, StringComparison.OrdinalIgnoreCase)) continue;
            var rel = CompareVersion(release.Version, current.DisplayVersion, current.Game);
            bool isNewer = rel switch {
                ModpackVersionRelation.Upgrade => true,
                ModpackVersionRelation.Same or ModpackVersionRelation.Downgrade => false,
                _ => !string.IsNullOrWhiteSpace(release.Version) &&
                     !string.Equals(release.Version.Trim(), current.DisplayVersion.Trim(), StringComparison.OrdinalIgnoreCase) &&
                     (release.ReleaseDate > current.InstalledUtc ||
                      (!release.IsDirectArchive && release.ReleaseDate == DateTime.MinValue && releases.Count == 1))
            };
            if (!isNewer) continue;
            if (best == null) {
                best = release;
                continue;
            }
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
