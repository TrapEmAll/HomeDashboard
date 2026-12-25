using System.Security.Cryptography;

namespace HomeDashboard.Api;

/// <summary>RFC 6238 TOTP (HMAC-SHA1, 30-second steps, 6 digits) with RFC 4648 base32 secrets.</summary>
public static class Totp
{
    public const int StepSeconds = 30;
    public const int Digits = 6;

    public static string GenerateSecret()
    {
        Span<byte> bytes = stackalloc byte[20];
        RandomNumberGenerator.Fill(bytes);
        return ToBase32(bytes);
    }

    public static bool Verify(string? secret, string? code, DateTimeOffset? now = null, int windowSteps = 1)
    {
        if (string.IsNullOrWhiteSpace(secret) || code is null || code.Length != Digits
            || !long.TryParse(code, out var parsed) || parsed < 0)
        {
            return false;
        }

        var step = ((now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()) / StepSeconds;
        var key = FromBase32(secret);
        if (key.IsEmpty) return false;

        for (var offset = -windowSteps; offset <= windowSteps; offset++)
        {
            if (Compute(key, step + offset) == parsed) return true;
        }
        return false;
    }

    public static string ComputeCode(string secret, DateTimeOffset now)
    {
        var key = FromBase32(secret);
        if (key.IsEmpty) throw new ArgumentException("The TOTP secret is not valid base32.", nameof(secret));
        return Compute(key, now.ToUnixTimeSeconds() / StepSeconds).ToString($"D{Digits}", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string OtpAuthUri(string secret, string issuer, string account)
        => $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";

    private static long Compute(ReadOnlySpan<byte> key, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(key, counter, hash);
        var offset = hash[19] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return binary % 1_000_000;
    }

    private static string ToBase32(ReadOnlySpan<byte> bytes)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new System.Text.StringBuilder((bytes.Length * 8 + 4) / 5);
        var bitBuffer = 0;
        var bitCount = 0;
        foreach (var byteValue in bytes)
        {
            bitBuffer = (bitBuffer << 8) | byteValue;
            bitCount += 8;
            while (bitCount >= 5)
            {
                output.Append(alphabet[(bitBuffer >> (bitCount - 5)) & 31]);
                bitCount -= 5;
            }
        }
        if (bitCount > 0)
        {
            output.Append(alphabet[(bitBuffer << (5 - bitCount)) & 31]);
        }
        return output.ToString();
    }

    private static ReadOnlySpan<byte> FromBase32(string value)
    {
        var bytes = new List<byte>(value.Length * 5 / 8);
        var bitBuffer = 0;
        var bitCount = 0;
        foreach (var character in value)
        {
            var index = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(char.ToUpperInvariant(character));
            if (index < 0) return default;
            bitBuffer = (bitBuffer << 5) | index;
            bitCount += 5;
            if (bitCount >= 8)
            {
                bytes.Add((byte)((bitBuffer >> (bitCount - 8)) & 0xFF));
                bitCount -= 8;
            }
        }
        return bytes.ToArray();
    }
}
