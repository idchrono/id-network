using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace IdNet.Tests;

/// <summary>Throwaway self-signed PEM pairs for the spec #640 built-in-TLS tests — generated at test time, written
/// into the test's own temp dir, never committed (the repo carries no real certificate or key). <see cref="MakePair"/>
/// mints an RSA key + self-signed certificate valid for a caller-chosen window (a past window produces the expired
/// pair the fail-closed startup test needs); the PEM text is encoded by hand so the helper depends on nothing but
/// <see cref="RSA"/> + <see cref="CertificateRequest"/>. The pairs are accepted by the tests' own validation
/// callback, so no SAN / chain pinning is required.</summary>
internal static class TlsTestCertificates
{
    /// <summary>A self-signed PEM certificate + matching PEM key (PKCS#8) for <paramref name="cn"/>, valid from
    /// <paramref name="notBefore"/> to <paramref name="notAfter"/>. A notAfter still in the past yields an EXPIRED
    /// pair; the default window is ±1 day around now (a healthy pair).</summary>
    public static (string CertPem, string KeyPem) MakePair(string cn = "idnet-tls-test", DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        var now = DateTimeOffset.UtcNow;
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={cn}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(notBefore ?? now.AddDays(-1), notAfter ?? now.AddDays(1));
        return (ToPem(cert.RawData, "CERTIFICATE"), ToPem(rsa.ExportPkcs8PrivateKey(), "PRIVATE KEY"));
    }

    /// <summary>Writes a pair into <paramref name="dir"/> as cert.pem + key.pem (the data-dir convention) and
    /// returns the two full paths.</summary>
    public static (string CertPath, string KeyPath) WritePair(string dir, string cn = "idnet-tls-test", DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null)
    {
        Directory.CreateDirectory(dir);
        var (certPem, keyPem) = MakePair(cn, notBefore, notAfter);
        var certPath = Path.Combine(dir, "cert.pem");
        var keyPath = Path.Combine(dir, "key.pem");
        File.WriteAllText(certPath, certPem);
        File.WriteAllText(keyPath, keyPem);
        return (certPath, keyPath);
    }

    /// <summary>A healthy pair valid for <paramref name="days"/> more days (the default the host tests serve).</summary>
    public static (string CertPem, string KeyPem) HealthyPair(int days = 90, string cn = "idnet-tls-test")
    {
        var now = DateTimeOffset.UtcNow;
        return MakePair(cn, now.AddDays(-1), now.AddDays(days));
    }

    private static string ToPem(byte[] der, string label)
    {
        var b64 = Convert.ToBase64String(der);
        var sb = new StringBuilder();
        sb.Append("-----BEGIN ").Append(label).Append("-----\n");
        for (var i = 0; i < b64.Length; i += 64)
        {
            sb.Append(b64, i, Math.Min(64, b64.Length - i)).Append('\n');
        }

        sb.Append("-----END ").Append(label).Append("-----\n");
        return sb.ToString();
    }
}
