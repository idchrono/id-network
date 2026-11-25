using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace IdNet.Core.Security;

/// <summary>RFC 6238 TOTP for the server-web admin second factor (plan server-web-2fa-totp): RFC 4226 HOTP core over
/// HMAC-SHA1, 6 digits, 30 s step — Google Authenticator compatible by construction. Deliberately self-contained with no
/// NuGet dependency: the algorithm is ~60 lines, ships its own test vectors (RFC 6238 Appendix B), and an OTP library
/// would add more supply-chain surface than feature.</summary>
public static class Totp
{
    /// <summary>RFC 6238 default time-step in seconds; also what the otpauth provisioning URI advertises.</summary>
    public const int PeriodSeconds = 30;

    /// <summary>RFC 4226 §4 R167 recommended seed length (160 bits) — matches the HMAC-SHA1 digest size.</summary>
    public const int SecretLength = 20;

    /// <summary>Issuer shown in authenticator apps when the operator does not override it.</summary>
    public const string DefaultIssuer = "idnet";

    private const int Digits = 6;
    private const int Modulus = 1_000_000; // 10^Digits — RFC 4226 truncation modulus for 6-digit codes

    // RFC 4648 base32 alphabet. Encoding emits no '=' padding: provisioning URIs and authenticator apps never ask for it.
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>New shared secret: 20 CSPRNG bytes, the length every authenticator app accepts.</summary>
    public static byte[] GenerateSecret() => RandomNumberGenerator.GetBytes(SecretLength);

    /// <summary>Unpadded RFC 4648 base32 — what the operator types into an authenticator manually.</summary>
    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length + 4) * 8 / 5);
        int buffer = 0, bitsLeft = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                sb.Append(Base32Alphabet[(buffer >> (bitsLeft - 5)) & 31]);
                bitsLeft -= 5;
            }
        }

        if (bitsLeft > 0)
        {
            sb.Append(Base32Alphabet[(buffer << (5 - bitsLeft)) & 31]); // final partial group, zero-filled on the right per RFC 4648
        }

        return sb.ToString();
    }

    /// <summary>Decode a base32 secret as humans (re)type it: case-insensitive, spaces/dashes/underscores ignored, '=' padding
    /// tolerated. False on any character outside the alphabet or an empty result — never throws, this parses operator input.</summary>
    public static bool TryBase32Decode(string? value, out byte[] secret)
    {
        secret = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var bytes = new List<byte>(value.Length * 5 / 8 + 1);
        int buffer = 0, bitsLeft = 0;
        foreach (char c in value)
        {
            if (c is ' ' or '-' or '_' or '\t' or '=')
            {
                continue;
            }

            int idx = Base32Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (idx < 0)
            {
                return false;
            }

            buffer = (buffer << 5) | idx;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bytes.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }

        // A trailing partial octet (< 8 leftover bits) carries no symbol and is dropped like every other decoder does.
        if (bytes.Count == 0)
        {
            return false;
        }

        secret = [.. bytes];
        return true;
    }

    /// <summary>Current 6-digit code for the given wall-clock time: HOTP(secret, floor(t / 30)) with RFC 4226 dynamic
    /// truncation. Negative times floor rather than truncate toward zero so pre-1970 inputs still land in a valid step.</summary>
    public static string Code(byte[] secret, long unixTimeSeconds)
    {
        var counter = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, FloorDiv(unixTimeSeconds, PeriodSeconds)); // RFC 4226: 8-byte big-endian counter
        var hash = HMACSHA1.HashData(secret, counter);
        int offset = hash[^1] & 0x0F;
        int binary = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % Modulus).ToString("D" + Digits, CultureInfo.InvariantCulture); // "D6": leading zeros are significant codes
    }

    /// <summary>Accept the code from the current, previous or next step (±30 s grace for clock skew between server and phone —
    /// see plan risk "Clock skew"). Wrong shape (null / wrong length / non-digits) fails closed without throwing, and all three
    /// windows are always compared with a constant-time compare so neither timing nor exceptions leak which window matched.</summary>
    public static bool Verify(byte[] secret, string? code, long unixTimeSeconds) =>
        TryVerify(secret, code, unixTimeSeconds, out _);

    /// <summary>Same check as <see cref="Verify"/> (same ±1-step window, same fail-closed shape rules, same constant-time scan
    /// of all three windows with no early exit), additionally reporting the matched time step — the HOTP counter
    /// floor(t / 30) of the window the code belongs to — so a caller can refuse a replay of an already-used step.
    /// <paramref name="step"/> is 0 whenever false is returned.</summary>
    public static bool TryVerify(byte[] secret, string? code, long unixTimeSeconds, out long step)
    {
        step = 0;
        if (secret is not { Length: > 0 } || code is not { Length: Digits })
        {
            return false;
        }

        foreach (char c in code)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        var attempt = Encoding.ASCII.GetBytes(code);
        long current = FloorDiv(unixTimeSeconds, PeriodSeconds);
        bool ok = false;
        for (int w = -1; w <= 1; w++)
        {
            var expected = Encoding.ASCII.GetBytes(Code(secret, unixTimeSeconds + (long)w * PeriodSeconds));
            bool match = CryptographicOperations.FixedTimeEquals(attempt, expected); // no short-circuit: every window costs the same
            long mask = -(long)Convert.ToByte(match); // all ones on a match, zero otherwise — selects the step without a branch
            step = (step & ~mask) | ((current + w) & mask);
            ok |= match;
        }

        return ok;
    }

    /// <summary>Provisioning URI per the Google Authenticator Key-URI spec — render as QR on the Security tab. The base32
    /// secret is URL-safe by alphabet; label and issuer are percent-encoded (labels like "alice@example.com" contain reserved chars).</summary>
    public static string GetOtpAuthUri(byte[] secret, string label, string issuer = DefaultIssuer) =>
        $"otpauth://totp/{Uri.EscapeDataString(label)}?secret={Base32Encode(secret)}&issuer={Uri.EscapeDataString(issuer)}&period={PeriodSeconds}&digits={Digits}";

    private static long FloorDiv(long value, long divisor)
    {
        long q = value / divisor;
        if (value % divisor != 0 && value < 0)
        {
            q--; // C# integer division truncates toward zero; TOTP steps must floor so negative times pick the earlier step
        }

        return q;
    }
}
