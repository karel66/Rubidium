using System.Text;
using Microsoft.Extensions.Time.Testing;
using Rubidium.Authentication;
using Rubidium.Tests.Support;

namespace Rubidium.Tests;

public class TotpTests
{
    private static readonly byte[] RfcKey = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    // RFC 6238 appendix B, SHA1 column. The RFC uses 30-second steps, so the counter is time / 30.
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void Matches_the_rfc_6238_test_vectors(long unixSeconds, string expected)
    {
        Assert.Equal(expected, Totp.Compute(RfcKey, unixSeconds / 30));
    }

    [Fact]
    public void Uses_one_second_steps()
    {
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1111111109));
        var totp = new Totp(RfcKey, time);

        var first = totp.Current();
        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(first, totp.Current());
        time.Advance(TimeSpan.FromMilliseconds(1));
        var second = totp.Current();

        Assert.Equal(Totp.Compute(RfcKey, 1111111109), first);
        Assert.Equal(Totp.Compute(RfcKey, 1111111110), second);
        Assert.NotEqual(first, second);
        Assert.Matches("^[0-9]{8}$", second);
    }

    [Theory]
    [InlineData(TestSeed.Value, "12345678901234567890")]
    [InlineData("gezdgnbvgy3tqojqgezdgnbvgy3tqojq", "12345678901234567890")]
    [InlineData("MZXW6YTBOI", "foobar")]
    [InlineData("", "")]
    public void Base32_decodes(string text, string expected)
    {
        Assert.Equal(expected, Encoding.ASCII.GetString(Base32.Decode(text)));
    }

    [Theory]
    [InlineData("GEZDGNBVGY3TQOJ0")]  // 0 is not in the alphabet
    [InlineData("MZXW6YTBOI======")]  // padding
    [InlineData("MZXW 6YTB")]
    [InlineData("GEZDGNBVGY3TQOJı")]  // dotless i upper-cases to I
    [InlineData("GEZDGNBVGY3TQOJſ")]  // long s upper-cases to S
    public void Base32_rejects_other_characters(string text)
    {
        Assert.False(Base32.IsValid(text));
        Assert.Throws<FormatException>(() => Base32.Decode(text));
    }
}
