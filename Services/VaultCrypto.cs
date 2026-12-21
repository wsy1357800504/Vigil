using System.Security.Cryptography;
using System.Text;

namespace Guanlan.Services;

/// <summary>
/// 加密基础组件：PBKDF2-SHA256 派生密钥、AES-256-GCM 包裹主密钥、AES-256-GCM 分块加密文件（GLV1 容器）。
/// </summary>
public static class VaultCrypto
{
    public const int KeySize = 32;
    public const int SaltSize = 16;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int DefaultIterations = 210_000;
    private const int ChunkSize = 1024 * 1024;
    private static readonly byte[] Magic = { (byte)'G', (byte)'L', (byte)'V', (byte)'1' };

    public static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    public static byte[] DeriveKey(string password, byte[] salt, int iterations = DefaultIterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), salt, Math.Max(10_000, iterations), HashAlgorithmName.SHA256, KeySize);

    public static byte[] DeriveKeyFromSecret(byte[] secret, byte[] salt, int iterations = DefaultIterations) =>
        Rfc2898DeriveBytes.Pbkdf2(secret, salt, Math.Max(10_000, iterations), HashAlgorithmName.SHA256, KeySize);

    /// <summary>用 KEK 包裹主密钥：返回 nonce(12)+密文(32)+tag(16) 共 60 字节</summary>
    public static byte[] WrapKey(byte[] kek, byte[] masterKey)
    {
        var nonce = RandomBytes(NonceSize);
        var cipher = new byte[masterKey.Length];
        var tag = new byte[TagSize];
        using (var gcm = new AesGcm(kek, TagSize))
            gcm.Encrypt(nonce, masterKey, cipher, tag, Magic);
        var blob = new byte[NonceSize + cipher.Length + TagSize];
        Buffer.BlockCopy(nonce, 0, blob, 0, NonceSize);
        Buffer.BlockCopy(cipher, 0, blob, NonceSize, cipher.Length);
        Buffer.BlockCopy(tag, 0, blob, NonceSize + cipher.Length, TagSize);
        return blob;
    }

    public static byte[]? UnwrapKey(byte[] kek, byte[] blob)
    {
        try
        {
            if (blob == null || blob.Length < NonceSize + TagSize + 1) return null;
            int cipherLen = blob.Length - NonceSize - TagSize;
            var nonce = blob.AsSpan(0, NonceSize);
            var cipher = blob.AsSpan(NonceSize, cipherLen);
            var tag = blob.AsSpan(NonceSize + cipherLen, TagSize);
            var key = new byte[cipherLen];
            using (var gcm = new AesGcm(kek, TagSize))
                gcm.Decrypt(nonce, cipher, tag, key, Magic);
            return key.Length == KeySize ? key : null;
        }
        catch { return null; }
    }

    public static bool HasMagic(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < Magic.Length) return false;
            var head = new byte[Magic.Length];
            return fs.Read(head, 0, head.Length) == head.Length && head.AsSpan().SequenceEqual(Magic);
        }
        catch { return false; }
    }

    private static void MakeNonce(byte[] baseNonce, int chunkIndex, Span<byte> nonce)
    {
        baseNonce.AsSpan().CopyTo(nonce);
        uint v = (uint)chunkIndex;
        int p = NonceSize - 4;
        nonce[p] ^= (byte)(v & 0xFF);
        nonce[p + 1] ^= (byte)((v >> 8) & 0xFF);
        nonce[p + 2] ^= (byte)((v >> 16) & 0xFF);
        nonce[p + 3] ^= (byte)((v >> 24) & 0xFF);
    }

    /// <summary>流式加密（GLV1 容器）：magic + baseNonce + 若干 [len(4,LE)+密文+tag(16)] 块</summary>
    public static void EncryptStream(Stream input, Stream output, byte[] key)
    {
        var baseNonce = RandomBytes(NonceSize);
        output.Write(Magic, 0, Magic.Length);
        output.Write(baseNonce, 0, NonceSize);
        using var gcm = new AesGcm(key, TagSize);
        var plain = new byte[ChunkSize];
        var cipher = new byte[ChunkSize];
        var tag = new byte[TagSize];
        var nonce = new byte[NonceSize];
        int chunkIndex = 0;
        while (true)
        {
            int read = ReadFull(input, plain, ChunkSize);
            MakeNonce(baseNonce, chunkIndex, nonce);
            gcm.Encrypt(nonce, plain.AsSpan(0, read), cipher.AsSpan(0, read), tag, null);
            output.Write(BitConverter.GetBytes(read), 0, 4);
            output.Write(cipher, 0, read);
            output.Write(tag, 0, TagSize);
            chunkIndex++;
            if (read < ChunkSize) break; // 包含恰好读完或 0 字节文件（写一个空块）
        }
    }

    /// <summary>流式解密（GLV1 容器）；格式错误或认证失败抛出 CryptographicException</summary>
    public static void DecryptStream(Stream input, Stream output, byte[] key)
    {
        var head = new byte[Magic.Length];
        if (ReadFull(input, head, head.Length) != head.Length || !head.AsSpan().SequenceEqual(Magic))
            throw new CryptographicException("不是有效的加密文件");
        var baseNonce = new byte[NonceSize];
        if (ReadFull(input, baseNonce, NonceSize) != NonceSize) throw new CryptographicException("加密文件头不完整");
        using var gcm = new AesGcm(key, TagSize);
        var lenBuf = new byte[4];
        var nonce = new byte[NonceSize];
        var tag = new byte[TagSize];
        int chunkIndex = 0;
        while (true)
        {
            if (ReadFull(input, lenBuf, 4) != 4) break; // 正常结束
            int len = BitConverter.ToInt32(lenBuf, 0);
            if (len < 0 || len > ChunkSize) throw new CryptographicException("加密文件块长度异常");
            var cipher = new byte[len];
            if (ReadFull(input, cipher, len) != len) throw new CryptographicException("加密文件数据不完整");
            if (ReadFull(input, tag, TagSize) != TagSize) throw new CryptographicException("加密文件校验不完整");
            var plain = new byte[len];
            MakeNonce(baseNonce, chunkIndex, nonce);
            gcm.Decrypt(nonce, cipher, tag, plain, null); // 认证失败抛 CryptographicException
            if (len > 0) output.Write(plain, 0, len);
            chunkIndex++;
        }
    }

    private static int ReadFull(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int r = s.Read(buf, total, count - total);
            if (r <= 0) break;
            total += r;
        }
        return total;
    }

    public static byte[] EncryptBytes(byte[] plain, byte[] key)
    {
        using var input = new MemoryStream(plain);
        using var output = new MemoryStream();
        EncryptStream(input, output, key);
        return output.ToArray();
    }

    public static byte[] DecryptBytes(byte[] container, byte[] key)
    {
        using var input = new MemoryStream(container);
        using var output = new MemoryStream();
        DecryptStream(input, output, key);
        return output.ToArray();
    }

    public static void EncryptFileInPlace(string path, byte[] key)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                EncryptStream(input, output, key);
            File.Move(tmp, path, true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void DecryptFileInPlace(string path, byte[] key)
    {
        string dir = Path.GetDirectoryName(path)!;
        string tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                DecryptStream(input, output, key);
            File.Move(tmp, path, true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static byte[] DecryptFileToBytes(string path, byte[] key)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var output = new MemoryStream();
        DecryptStream(input, output, key);
        return output.ToArray();
    }

    public static void DecryptFileToPath(string srcPath, string destPath, byte[] key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        using var input = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        DecryptStream(input, output, key);
    }
}
