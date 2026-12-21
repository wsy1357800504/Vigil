using System.IO;

namespace Guanlan.Services;

/// <summary>加密文件读写桥接：启用应用锁后所有数据/媒体文件以 GLV1 容器加密存储，读取时按需解密。</summary>
public static class SecureFiles
{
    private static readonly object _tempLock = new();
    private static readonly List<string> _tempFiles = new();

    public static string TempDir => Path.Combine(Path.GetTempPath(), "GuanlanVigil", "play");

    /// <summary>读取文件原始字节（加密文件会在内存中解密）</summary>
    public static byte[] ReadAllBytes(string path)
    {
        if (SecurityService.IsEnabled && VaultCrypto.HasMagic(path))
        {
            var key = SecurityService.MasterKey;
            if (key == null) throw new InvalidOperationException("应用已锁定，无法读取加密文件");
            return VaultCrypto.DecryptFileToBytes(path, key);
        }
        return File.ReadAllBytes(path);
    }

    /// <summary>把刚写入的普通文件加密（启用应用锁时）；已加密或未启用则跳过</summary>
    public static void ProtectInPlace(string path)
    {
        try
        {
            if (!SecurityService.IsEnabled) return;
            var key = SecurityService.MasterKey;
            if (key == null || string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            if (VaultCrypto.HasMagic(path)) return;
            VaultCrypto.EncryptFileInPlace(path, key);
        }
        catch { }
    }

    /// <summary>为内置/外置播放器准备可播放文件：加密文件解密到临时目录（登记并在锁定/退出时清理），普通文件原样返回</summary>
    public static string? PreparePlayableFile(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            if (!SecurityService.IsEnabled || !VaultCrypto.HasMagic(path)) return path;
            var key = SecurityService.MasterKey;
            if (key == null) return null;
            Directory.CreateDirectory(TempDir);
            string temp = Path.Combine(TempDir, Guid.NewGuid().ToString("N") + Path.GetExtension(path));
            VaultCrypto.DecryptFileToPath(path, temp, key);
            lock (_tempLock) _tempFiles.Add(temp);
            return temp;
        }
        catch { return null; }
    }

    public static void CleanupTempFiles()
    {
        lock (_tempLock)
        {
            foreach (var f in _tempFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            _tempFiles.Clear();
        }
        try
        {
            if (Directory.Exists(TempDir) && !Directory.EnumerateFileSystemEntries(TempDir).Any())
                Directory.Delete(TempDir);
        }
        catch { }
    }
}
