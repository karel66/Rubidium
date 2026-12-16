using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Rubidium.Authentication;

/// <summary>
/// Time-based one-time password (RFC 6238): HMAC-SHA1, 8 digits, a new code every second. The server that checks
/// the code must use the same seed, step and digit count, and its clock must agree with this machine's.
/// </summary>
public sealed class Totp(byte[] key, TimeProvider timeProvider)
{
    public const int Digits = 8;
    public const int StepSeconds = 1;

    /// <summary>The code for the current time.</summary>
    public string Current() => Compute(key, timeProvider.GetUtcNow().ToUnixTimeSeconds() / StepSeconds);

    /// <summary>The code for a counter value (RFC 4226 HOTP with dynamic truncation).</summary>
    internal static string Compute(byte[] key, long counter)
    {
        Span<byte> message = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(message, counter);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, message, hash);

        var offset = hash[^1] & 0x0F;
        var value = BinaryPrimitives.ReadInt32BigEndian(hash.Slice(offset, 4)) & 0x7FFF_FFFF;
        return (value % 100_000_000).ToString("D8", CultureInfo.InvariantCulture);
    }
}
