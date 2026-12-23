using System.Security.Cryptography;

namespace PCLCS;

/// <summary>Modrinth 使用原文件的 SHA-1，CurseForge 使用去除空白后的 MurmurHash2。</summary>
public sealed class ResourceFingerprint {
    public string? Sha1 { get; }
    public uint CurseForge { get; }

    public ResourceFingerprint(string path, CancellationToken token, bool includeSha1 = true) {
        using var input = includeSha1 ? new FileStream(PathUtils.ForApi(path), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan) : FileUtils.ReadAsStream(path);
        using var sha = includeSha1 ? SHA1.Create() : null;
        // MurmurHash2 初始化需要归一化后的长度。按块读取两遍，避免把大型资源包整个放进内存。
        var buffer = new byte[65536];
        uint length = 0;
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) != 0) {
            token.ThrowIfCancellationRequested();
            sha?.TransformBlock(buffer, 0, count, null, 0);
            for (int i = 0; i < count; i++) {
                if (buffer[i] is not (9 or 10 or 13 or 32)) length++;
            }
        }
        if (sha != null) {
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            Sha1 = BitConverter.ToString(sha.Hash!).Replace("-", "").ToLowerInvariant();
        }

        input.Position = 0;
        const uint m = 0x5bd1e995;
        uint h = 1 ^ length, k = 0;
        int shift = 0;
        unchecked {
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0) {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < count; i++) {
                    byte b = buffer[i];
                    if (b is 9 or 10 or 13 or 32) continue;
                    k |= (uint)b << shift;
                    shift += 8;
                    if (shift != 32) continue;
                    k *= m;
                    k ^= k >> 24;
                    h = h * m ^ k * m;
                    k = 0;
                    shift = 0;
                }
            }
            if (shift != 0) h = (h ^ k) * m;
            h = (h ^ (h >> 13)) * m;
            CurseForge = h ^ (h >> 15);
        }
    }
}
