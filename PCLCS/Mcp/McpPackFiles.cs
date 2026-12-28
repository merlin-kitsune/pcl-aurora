using System.IO.Compression;

namespace PCLCS;

// 只在新实例的暂存目录中安装。游戏 JSON、PCL 设置和安装记录只由启动器生成。
public static class McpPackFiles {
    public static void SelectFiles(ModpackInfo info, bool includeOptional) {
        long total = 0;
        foreach (var item in info.Files) {
            item.Selected = !item.Optional || includeOptional;
            if (!item.Selected) continue;
            var path = ModpackPaths.Relative(item.Path);
            if (item.Category == "其他" && !McpExport.IsImportantFile(path) && path.ToLowerInvariant() is not ("options.txt" or "optionsof.txt" or "servers.dat" or "icon.png"))
                throw new McpToolException("整合包含有无法安全安装的额外文件，请在 PCL 手动导入。", "UNSUPPORTED_PACK_FILE");
            if (!ModpackPaths.IsDigest(item.Hash) || item.Size < 0 || item.Size > 4L << 30 || (total += item.Size) > 32L << 30)
                throw new InvalidDataException("整合包文件摘要或大小无效。");
        }
    }

    public static void Populate(ModpackInfo info, string archive, string root, Dictionary<string, string> downloads, CancellationToken token) =>
        Populate(info, archive, root, downloads, token, null);

    public static void Populate(ModpackInfo info, string archive, string root, Dictionary<string, string> downloads,
                                CancellationToken token, Action<string, int, int>? progress) {
        int written = 0, count = info.Files.Count(f => f.Selected);
        progress?.Invoke("写入文件", 0, count);
        using var stream = File.OpenRead(archive);
        if (!string.Equals(ModpackPaths.Hash(stream), info.ArchiveHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("整合包已变化。");
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        byte[] buffer = new byte[131072];
        long total = 0;
        foreach (var item in info.Files.Where(f => f.Selected)) {
            token.ThrowIfCancellationRequested();
            string path = ModpackPaths.At(root, item.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using Stream input = item.Entry == null ? File.OpenRead(downloads[item.Path])
                : zip.GetEntry(item.Entry)?.Open() ?? throw new InvalidDataException("整合包缺少文件。");
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) != 0) {
                token.ThrowIfCancellationRequested();
                if ((total += n) > 32L << 30 || output.Position + n > 4L << 30) throw new InvalidDataException("整合包文件过大。");
                output.Write(buffer, 0, n);
            }
            output.Close();
            progress?.Invoke("写入文件", ++written, count);
        }
        info.Associate(root, false, token, progress == null ? null : (done, size) => progress("校验文件", done, size));
        if (info.Files.Any(f => f.Selected && !f.Owned)) throw new InvalidDataException("安装文件摘要不匹配。");
    }

    public static void ClearStage(string root) {
        if (!Directory.Exists(root)) return;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException("暂存目录已变化。");
        foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file);
        foreach (var sub in Directory.EnumerateDirectories(root)) ClearStage(sub);
        Directory.Delete(root);
    }
}
