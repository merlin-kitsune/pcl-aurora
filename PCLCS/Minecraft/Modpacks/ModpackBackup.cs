using static PCLCS.ModpackPaths;

namespace PCLCS;

public sealed class WorldBackupException(Exception cause) : IOException("存档备份失败，请检查目录、可用空间及文件占用。", cause);

// 世界副本由玩家保留。它不参与文件还原事务，也不授予更新清单向其他目录写入的权限。
public static class ModpackBackup {
    private const string Marker = ".pcl-world-backup";
    private const string LastLocation = ModpackStore.Folder + "last-world.txt";
    public static string DefaultFolder(string root) => Path.Combine(root, "backup");

    public static bool HasWorlds(string root) {
        try {
            var saves = At(root, "saves");
            return Directory.EnumerateFileSystemEntries(saves).Any();
        } catch (DirectoryNotFoundException) { return false; }
          catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    public static long Measure(string root, CancellationToken token) =>
        ModpackStore.WorldFiles(root, token).Sum(entry => entry.Length);

    public static bool IsSnapshot(string folder) => File.Exists(Path.Combine(folder, Marker));

    private static bool IsManagementFolder(DirectoryInfo folder) =>
        folder.Name.Equals("Modpack", StringComparison.OrdinalIgnoreCase) &&
        folder.Parent?.Name.Equals("PCL", StringComparison.OrdinalIgnoreCase) == true;

    // 手动追加可选中备份目录的上级、某个世界或单个文件。不能让复制整棵目录绕开排除规则。
    public static bool IsPrivateExportPath(string path) {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return true;
        var parent = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path).Directory;
        for (; parent != null; parent = parent.Parent) {
            if (IsManagementFolder(parent)) return true;
            if ((parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0) || IsSnapshot(parent.FullName)) return true;
        }
        return false;
    }

    public static bool ContainsPrivateExportContent(string path) {
        if (IsPrivateExportPath(path)) return true;
        if (!Directory.Exists(path)) return false;
        var todo = new Stack<DirectoryInfo>();
        todo.Push(new DirectoryInfo(path));
        while (todo.Count != 0) {
            var current = todo.Pop();
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0 || IsManagementFolder(current) || IsSnapshot(current.FullName)) return true;
            foreach (var child in current.EnumerateFileSystemInfos()) {
                if ((child.Attributes & FileAttributes.ReparsePoint) != 0) return true;
                if (child is DirectoryInfo folder) todo.Push(folder);
            }
        }
        return false;
    }

    private static string Destination(string root, string path) {
        string full = Path.GetFullPath(path);
        var drive = Path.GetPathRoot(full);
        if (drive == null || drive.Length != 3 || drive[1] != ':') throw new IOException("请在本地磁盘选择备份目录。");
        for (var d = new DirectoryInfo(full); d != null; d = d.Parent) {
            if (!d.Exists) continue;
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0 || IsSnapshot(d.FullName))
                throw new IOException("备份路径包含目录链接或其他存档副本。");
        }
        bool normal = PathUtils.IsSame(full, DefaultFolder(root));
        if (!normal && PathUtils.IsParentOf(root, full) && !PathUtils.IsParentOf(DefaultFolder(root), full))
            throw new IOException("请使用版本的 backup 目录或选择实例外的目录。");
        if (normal) Directory.CreateDirectory(At(root, "backup"));
        string physical = PackDirectory.Resolve(full) ?? throw new IOException("备份目录不可用。");
        // Resolve 使用的比较路径去掉了卷根的末尾分隔符。不能让盘符按进程的当前目录解析。
        if (physical.Equals(drive.Substring(0, 2), StringComparison.OrdinalIgnoreCase)) physical = drive;
        if (!PathUtils.IsSame(physical, full)) throw new IOException("备份目录指向其他位置。");
        return physical;
    }

    public static string Recent(string root) {
        try {
            var file = At(root, LastLocation);
            if (File.Exists(file) && new FileInfo(file).Length < 32768) {
                string last = File.ReadAllText(file);
                if (Regex.IsMatch(last, @"^[a-zA-Z]:[\\/]") && Directory.Exists(last) &&
                    IsSnapshot(last) && PathUtils.IsSame(PackDirectory.Resolve(last) ?? "", last)) return last;
            }
        } catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException) { }
        return DefaultFolder(root);
    }

    internal static void Save(string root, string folder, long rollbackSize, CancellationToken token, Action<string, long, long>? progress) {
        if (!HasWorlds(root)) return;
        string? temp = null;
        try {
            token.ThrowIfCancellationRequested();
            string parent = Destination(root, folder);
            progress?.Invoke("统计存档", 0, 0);
            var entries = ModpackStore.WorldFiles(root, token).ToList();
            if (entries.Count == 0) return;
            long size = entries.Sum(e => e.Length), done = 0;
            // 事务暂存已经落盘。同卷预留回滚副本，跨卷分别检查。
            var drive = new DriveInfo(Path.GetPathRoot(parent)!);
            // 与预览阶段一致，UNC 实例没有可供 DriveInfo 查询的本地盘符。
            string? volume = Path.GetPathRoot(root);
            bool same = drive.Name.Equals(volume, StringComparison.OrdinalIgnoreCase);
            if (drive.AvailableFreeSpace < size + (same ? rollbackSize : 0) ||
                (!same && volume?.Length == 3 && new DriveInfo(volume).AvailableFreeSpace < rollbackSize))
                throw new IOException("存档备份所在磁盘可用空间不足。");
            var id = Guid.NewGuid().ToString("N");
            var staging = Path.Combine(parent, ".pcl-part-" + id);
            if (Directory.Exists(staging)) throw new IOException("备份暂存目录已存在。");
            Directory.CreateDirectory(staging);
            temp = staging;
            using (File.Open(At(staging, Marker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            foreach (var entry in entries) {
                token.ThrowIfCancellationRequested();
                string relative = entry.FullName.Substring(root.Length + 1).Replace('\\','/');
                string original = At(root, relative), copy = At(staging, relative);
                ModpackStore.Copy(original, copy, token, n => progress?.Invoke("备份存档", done += n, size));
                var hash = HashFile(original);
                if (hash == null || hash != HashFile(copy)) throw new IOException("存档备份校验失败：" + relative);
            }
            token.ThrowIfCancellationRequested();
            string final = Path.Combine(parent, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + "-" + id.Substring(0, 8));
            Directory.Move(staging, final);
            temp = null;
            try {
                string recent = At(root, LastLocation);
                string tempRecord = recent + "." + id;
                using (var writer = new StreamWriter(new FileStream(tempRecord, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                    writer.Write(final);
                if (File.Exists(recent)) File.Replace(tempRecord, recent, null);
                else File.Move(tempRecord, recent);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Logger.Warn("存档备份已完成，未能记录最近目录。");
            }
        } catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
            throw new WorldBackupException(ex);
        } finally {
            if (temp != null) {
                try { ModpackStore.DeleteTemporary(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
