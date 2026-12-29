using System.Text;
using IdNet.Core.Security;
using Xunit;

namespace IdNet.Tests;

/// <summary>TOTP core for web-admin 2FA (plan server-web-2fa-totp, task 01): the five RFC 6238 Appendix B SHA-1 vectors on the
/// standard ASCII seed, base32 round-trip with authenticator-style formatting tolerance, the ±1-step verification window,
/// fail-closed handling of malformed codes, and the otpauth:// provisioning URI shape.</summary>
public class TotpTests
{
    // RFC 6238 Appendix B seed: ASCII "12345678901234567890" (20 bytes), same secret as RFC 4226's HOTP vectors.
    private static readonly byte[] RfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    // Mid-step so t±30 lands in exactly the adjacent step and t±61 two steps out (see window tests).
    private const long T = 1_111_111_120L;

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(59L, "287082")]            // RFC 6238 App. B row 1 (8-digit 94287082 → last 6)
    [InlineData(1_111_111_109L, "081804")] // 07081804 — pins leading-zero formatting too
    [InlineData(1_111_111_111L, "050471")] // 14050471
    [InlineData(1_234_567_890L, "005924")] // 89005924 — double leading zero
    [InlineData(2_000_000_000L, "279037")] // 69279037
    public void Rfc6238_AppendixB_Sha1_Vectors(long unixSeconds, string expected) =>
        Assert.Equal(expected, Totp.Code(RfcSecret, unixSeconds));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void GenerateSecret_Returns_Rfc4226_Length_And_Is_Fresh_Each_Call()
    {
        var a = Totp.GenerateSecret();
        var b = Totp.GenerateSecret();
        Assert.Equal(20, a.Length); // RFC 4226 §4: 128-bit minimum, 160 bits recommended
        Assert.NotEqual(a, b);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Base32_Encodes_The_RFC_Seed_As_Authenticators_Show_It() =>
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Totp.Base32Encode(RfcSecret));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Base32_RoundTrips_Every_Length()
    {
        for (int n = 1; n <= 25; n++) // covers every partial-group remainder (n mod 5), i.e. all padding cases
        {
            var data = Enumerable.Range(0, n).Select(i => (byte)i).ToArray();
            Assert.True(Totp.TryBase32Decode(Totp.Base32Encode(data), out var back));
            Assert.Equal(data, back);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Base32_Decode_Tolerates_Lowercase_Spaces_Dashes_And_Padding()
    {
        var enc = Totp.Base32Encode(RfcSecret);
        var grouped = string.Join(' ', enc.Chunk(4).Select(chunk => new string(chunk))); // "XXXX XXXX ..." like authenticator hints
        var messy = ("-" + grouped.ToLowerInvariant() + "=").Replace(" ", "  "); // lowercase, dashes, double spaces, '=' padding
        Assert.True(Totp.TryBase32Decode(messy, out var decoded));
        Assert.Equal(RfcSecret, decoded);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(-30)] // previous step still valid
    [InlineData(0)]   // current step
    [InlineData(30)]  // next step (phone clock ahead)
    public void Verify_Accepts_Codes_Within_PlusMinus_One_Step(int skew) =>
        Assert.True(Totp.Verify(RfcSecret, Totp.Code(RfcSecret, T + skew), T));

    // The matched step is what the replay guard records, so it must be the HOTP counter of the window the code came from.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(-30, -1)] // previous step
    [InlineData(0, 0)]    // current step
    [InlineData(30, 1)]   // next step
    public void TryVerify_Reports_The_Step_Of_The_Matching_Window(int skew, int stepOffset)
    {
        Assert.True(Totp.TryVerify(RfcSecret, Totp.Code(RfcSecret, T + skew), T, out var step));
        Assert.Equal(T / Totp.PeriodSeconds + stepOffset, step);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(-61)] // two steps back — outside the ±1 grace window
    [InlineData(61)]  // two steps ahead
    public void Verify_Refuses_Codes_Two_Steps_Outside_The_Window(int skew)
    {
        var code = Totp.Code(RfcSecret, T + skew);
        Assert.False(Totp.Verify(RfcSecret, code, T));
        Assert.False(Totp.TryVerify(RfcSecret, code, T, out var step));
        Assert.Equal(0, step);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]   // too short
    [InlineData("1234567")] // too long
    [InlineData("abcdef")]  // not digits at all
    [InlineData("12345a")]  // digit-shaped but not a code
    [InlineData("12 456")]  // internal whitespace is not accepted either
    public void Verify_Rejects_Malformed_Codes_Without_Throwing(string? code)
    {
        Assert.False(Totp.Verify(RfcSecret, code, T));
        Assert.False(Totp.TryVerify(RfcSecret, code, T, out var step));
        Assert.Equal(0, step);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Verify_Rejects_Empty_Secret() =>
        Assert.False(Totp.Verify([], "123456", T));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void OtpAuthUri_Has_Provisioning_Shape() =>
        Assert.Equal("otpauth://totp/admin%40idnet?secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ&issuer=idnet&period=30&digits=6", // %40 = encoded '@': reserved chars must not ride raw in the path
            Totp.GetOtpAuthUri(RfcSecret, "admin@idnet"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void OtpAuthUri_Escapes_Label_And_Custom_Issuer()
    {
        var uri = Totp.GetOtpAuthUri(RfcSecret, "alice@example.com", "My Net");
        Assert.Contains("otpauth://totp/alice%40example.com?", uri);
        Assert.Contains("&issuer=My%20Net&", uri);
    }
}
