using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;

namespace Rubidium.Authentication;

/// <summary>
/// Time-based one-time password (RFC 6238): HMAC-SHA1, 8 digits, a new code every second. The server that checks
/// the code must use the same seed, step and digit count, and its clock must agree with this machine's.
/// </summary>
public sealed class Totp
{
    public const int Digits = 8;
    public const int StepSeconds = 1;
    public const int SeedLength = 32;
    public const int KeyLength = 20;

    private readonly byte[] _key;
    private readonly TimeProvider _timeProvider;

    public Totp(byte[] key, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (key.Length != KeyLength)
            throw new ArgumentException($"The TOTP key must be {KeyLength} bytes.", nameof(key));

        _key = key;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Validates and decodes a 32-character base32 seed into a <see cref="Totp"/> instance. The error text never
    /// includes the seed value, because it is a secret.
    /// </summary>
    public static bool TryCreate(string? seed, TimeProvider timeProvider,
        [NotNullWhen(true)] out Totp? totp, [NotNullWhen(false)] out string? error)
    {
        totp = null;
        if (string.IsNullOrWhiteSpace(seed))
        {
            error = $"Seed is required: {SeedLength} base32 characters (A-Z, 2-7).";
            return false;
        }
        if (seed.Length != SeedLength || !Base32.IsValid(seed))
        {
            error = $"Seed must be exactly {SeedLength} base32 characters (A-Z, 2-7), without spaces or '='.";
            return false;
        }

        totp = new Totp(Base32.Decode(seed), timeProvider);
        error = null;
        return true;
    }

    /// <summary>The code for the current time.</summary>
    public string Current() => Compute(_key, _timeProvider.GetUtcNow().ToUnixTimeSeconds() / StepSeconds);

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
