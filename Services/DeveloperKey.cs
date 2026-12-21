using System.Security.Cryptography;
using System.Text;

namespace Guanlan.Services;

/// <summary>
/// 开发者解锁使用的密钥材料占位实现。
/// 公开仓库中不包含真实的开发者验证器密钥（TOTP）与开发者恢复密钥，
/// 此处使用无效的占位值，仅用于保证源码可以正常编译；
/// 正式构建时请将这些常量替换为你自己私密保存的密钥材料。
/// 用户个人的恢复密钥不在此处：它在用户设置应用密码时随机生成，仅在启用完成后显示一次，不保存明文。
/// </summary>
public static class DeveloperKey
{
    // 占位：20 字节全零密钥（公开仓库占位值，切勿在正式版本中使用）
    private static readonly byte[] P1 = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    private static readonly byte[] P2 = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    public static byte[] GetSecretBytes()
    {
        var b = new byte[20];
        for (int i = 0; i < 10; i++) b[i] = (byte)(P1[i] ^ 0x5A);
        for (int i = 0; i < 10; i++) b[10 + i] = (byte)(P2[i] ^ 0xC3);
        return b;
    }

    /// <summary>开发者 TOTP 密钥（Base32，占位值）</summary>
    public const string SecretBase32 = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    /// <summary>可直接导入身份验证器/密码管理器的 otpauth 链接（占位值）</summary>
    public const string OtpAuthUri = "otpauth://totp/GuanlanVigil?secret=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA&issuer=Vigil";

    // 占位：25 字符（125 位）Base32 占位串
    private const string PlaceholderRecoveryKey = "VIGILPUBLICPLACEHOLDERKEYX";

    /// <summary>开发者恢复密钥原始字符（去掉分隔符、大写）</summary>
    public static string DevRecoveryKeyRaw => PlaceholderRecoveryKey;

    /// <summary>便于抄写的开发者恢复密钥（5 组，每组 5 位）</summary>
    public static string DevRecoveryKeyDisplay => FormatRecoveryKey(DevRecoveryKeyRaw);

    /// <summary>把 25 位原始密钥格式化为 5 组、每组 5 位（XXXXX-XXXXX-XXXXX-XXXXX-XXXXX）</summary>
    public static string FormatRecoveryKey(string raw25)
    {
        string raw = new string((raw25 ?? "").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (raw.Length != 25) return raw;
        return $"{raw[..5]}-{raw.Substring(5, 5)}-{raw.Substring(10, 5)}-{raw.Substring(15, 5)}-{raw.Substring(20, 5)}";
    }

    /// <summary>规范化用户输入的恢复密钥（忽略大小写、空格与连字符）</summary>
    public static string NormalizeRecoveryKey(string? input) =>
        new string((input ?? "").Where(c => char.IsLetterOrDigit(c)).ToArray()).ToUpperInvariant();

    /// <summary>合法的恢复密钥：规范化后为 25 位，且只包含 Base32 字符（A–Z、2–7）</summary>
    public static bool IsWellFormedRecoveryKey(string? input)
    {
        var norm = NormalizeRecoveryKey(input);
        if (norm.Length != 25) return false;
        foreach (char c in norm)
        {
            if (!((c >= 'A' && c <= 'Z') || (c >= '2' && c <= '7'))) return false;
        }
        return true;
    }

    /// <summary>输入是否为内置的开发者恢复密钥（常量时间比较）</summary>
    public static bool IsDeveloperRecoveryKey(string? input)
    {
        var norm = NormalizeRecoveryKey(input);
        if (norm.Length != 25) return false;
        var expected = Encoding.ASCII.GetBytes(DevRecoveryKeyRaw);
        var actual = Encoding.ASCII.GetBytes(norm);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>生成一份新的用户个人恢复密钥（25 位 Base32，125 位随机熵，规范化后的原始字符）</summary>
    public static string GenerateUserRecoveryKeyRaw()
    {
        // 16 字节随机数 → Base32（26 字符），取前 25 位（125 位熵）
        var bytes = RandomNumberGenerator.GetBytes(16);
        string encoded = Totp.Base32Encode(bytes);
        return encoded[..25];
    }
}
