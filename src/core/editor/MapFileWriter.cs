using System;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.fs;

namespace BusDriver.Core.Editor;

/// <summary>
/// 地图文件原子写：内存校验 → 写 <c>.tmp</c> → 重新解析/逐字节比对 → 备份 <c>.bak</c> → 原子替换。
/// 编辑器默认写用户目录，绝不静默覆盖 <c>base/</c>（覆盖需要调用方显式传入目标路径）。
/// </summary>
public static class MapFileWriter {
    public static void SaveAtomic(string targetPath, byte[] bytes, bool backupExisting = true) {
        if (string.IsNullOrWhiteSpace(targetPath)) {
            throw new ArgumentException("保存路径为空", nameof(targetPath));
        }
        VerifyBytes(bytes);

        string fullTarget = Path.GetFullPath(targetPath);
        string? dir = Path.GetDirectoryName(fullTarget);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        string tmp = fullTarget + ".tmp";
        try {
            File.WriteAllBytes(tmp, bytes);

            byte[] written = File.ReadAllBytes(tmp);
            if (!written.AsSpan().SequenceEqual(bytes)) {
                throw new InvalidDataException($"写盘校验失败：{tmp} 读回字节与待写字节不一致");
            }

            if (backupExisting && File.Exists(fullTarget)) {
                string bak = fullTarget + ".bak";
                File.Copy(fullTarget, bak, overwrite: true);
            }

            File.Move(tmp, fullTarget, overwrite: true);
        } finally {
            if (File.Exists(tmp)) {
                try { File.Delete(tmp); } catch { /* best-effort cleanup */ }
            }
        }
    }

    /// <summary>内存自校验：必须是可解析的 MBD，且重新序列化后与输入逐字节相同。</summary>
    public static void VerifyBytes(byte[] bytes) {
        if (bytes == null || bytes.Length < 52) {
            throw new InvalidDataException($"MBD 字节过短：{bytes?.Length ?? 0} B");
        }
        var mbd = MbdFile.FromBytes(bytes);
        if (mbd.editorTail is { Length: > 0 } tail && tail.Length != MbdFile.EditorTailSize) {
            throw new InvalidDataException($"MBD 尾块长度 {tail.Length} B（期望 {MbdFile.EditorTailSize} B）");
        }
        byte[] again = mbd.ToBytes();
        if (!again.AsSpan().SequenceEqual(bytes)) {
            throw new InvalidDataException(
                $"MBD 序列化往返不一致（输入 {bytes.Length} B，重写 {again.Length} B）");
        }
    }

    /// <summary>保存并返回实际写入字节数；目标目录默认 <c>GamePaths.DataPath/map</c>。</summary>
    public static int SaveMap(MbdFile map, string targetPath, bool backupExisting = true) {
        map.ValidateForSave();
        byte[] bytes = map.ToBytes();
        SaveAtomic(targetPath, bytes, backupExisting);
        return bytes.Length;
    }

    /// <summary>默认用户地图目录（存在 <c>BUSDRIVER_EDITOR_HOME</c> 时以其为根，供自检隔离）。</summary>
    public static string UserMapDirectory {
        get {
            string? overrideRoot = Environment.GetEnvironmentVariable("BUSDRIVER_EDITOR_HOME");
            string root = string.IsNullOrWhiteSpace(overrideRoot) ? GamePaths.DataPath : overrideRoot!;
            return Path.Combine(root, "map");
        }
    }

    public static string UserMapPath(string mapName) {
        string safe = mapName.Replace('\\', '/').Trim('/');
        if (safe.EndsWith(".mbd", StringComparison.OrdinalIgnoreCase)) {
            safe = safe[..^4];
        }
        return Path.Combine(UserMapDirectory, safe + ".mbd");
    }
}
