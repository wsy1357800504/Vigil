using System.Security.Cryptography;
using System.Text;

namespace Guanlan.Services;

/// <summary>RFC 6238 TOTP（HMAC-SHA1，30 秒步长，6 位数字）</summary>
public static class Totp
{
    public const int StepSeconds = 30;
    public const int Digits = 6;

    public static string Compute(byte[] secret, DateTime utcNow, int offsetSteps = 0)
    {
        long counter = (long)Math.Floor((utcNow.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds / StepSeconds) + offsetSteps;
        return Hotp(secret, counter);
    }

    public static string Hotp(byte[] secret, long counter)
    {
        var counterBytes = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian) Array.Reverse(counterBytes);
        using var hmac = new HMACSHA1(secret);
        var hash = hmac.ComputeHash(counterBytes);
        int off = hash[^1] & 0x0F;
        int bin = ((hash[off] & 0x7F) << 24) | ((hash[off + 1] & 0xFF) << 16) | ((hash[off + 2] & 0xFF) << 8) | (hash[off + 3] & 0xFF);
        int otp = bin % (int)Math.Pow(10, Digits);
        return otp.ToString(new string('0', Digits));
    }

    public static bool Verify(byte[] secret, string? code, DateTime utcNow, int window = 1)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        var digits = new string(code.Where(char.IsDigit).ToArray());
        if (digits.Length != Digits) return false;
        for (int offset = -window; offset <= window; offset++)
        {
            var expected = Compute(secret, utcNow, offset);
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(digits)))
                return true;
        }
        return false;
    }

    public static string Base32Encode(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                sb.Append(alphabet[(buffer >> bits) & 31]);
            }
        }
        if (bits > 0) sb.Append(alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }
}
