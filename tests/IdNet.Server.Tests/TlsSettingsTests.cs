using System.Security.Cryptography.X509Certificates;
using IdNet.Core.Settings;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The built-in admin TLS unit surface (spec #640): the three restart-applied settings keys resolve over
/// the <c>&lt;data&gt;/tls/</c> convention, the startup pair validation fails closed with one named class (missing /
/// unparseable / expired — the security.json pattern, never a silent http fallback), and the daily expiry recheck
/// Warns inside the 14-day window. Pinned without a socket: <see cref="TlsWebApiTests"/> proves the served https and
/// <see cref="TlsStartupCliTests"/> the fail-closed boot end to end.</summary>
public class TlsSettingsTests
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), $"idnet-tls-{Guid.NewGuid():N}");

    // ---- key resolution ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResolvePaths_Defaults_To_The_Data_Dir_Tls_Convention_And_The_Saved_Keys_Win()
    {
        var data = TempDir();
        Directory.CreateDirectory(data);

        // No settings at all, and a store with the keys absent/garbage → the convention the exposure guide names.
        foreach (var settings in new SettingsStore?[] { null, OpenWith("{}") })
        {
            var (cert, key) = TlsSettings.ResolvePaths(settings, data);
            Assert.Equal(Path.Combine(data, "tls", "cert.pem"), cert);
            Assert.Equal(Path.Combine(data, "tls", "key.pem"), key);
        }

        // Garbage (wrong JSON type) reads as the default — never a brick, the load-tolerant SettingsStore rule.
        var garbage = OpenWith("""{"settings":{"tls.certPath":42,"tls.keyPath":true}}""");
        Assert.Equal(Path.Combine(data, "tls", "cert.pem"), TlsSettings.ResolvePaths(garbage, data).CertPath);

        // A saved path wins, trimmed.
        var saved = OpenWith("""{"settings":{"tls.certPath":" /etc/idnet/admin.crt ","tls.keyPath":"/etc/idnet/admin.key"}}""");
        var (c, k) = TlsSettings.ResolvePaths(saved, data);
        Assert.Equal("/etc/idnet/admin.crt", c);
        Assert.Equal("/etc/idnet/admin.key", k);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Names_Missing_When_Either_File_Is_Not_There()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var (certPem, keyPem) = TlsTestCertificates.HealthyPair();
        var certPath = Path.Combine(dir, "cert.pem");
        var keyPath = Path.Combine(dir, "key.pem");

        // Neither file: the certificate is named first.
        File.WriteAllText(certPath, certPem);
        File.WriteAllText(keyPath, keyPem);
        File.Delete(keyPath);
        var missingKey = TlsSettings.Load(certPath, keyPath, out var failureKey);
        Assert.Null(missingKey);
        Assert.Equal("missing", failureKey!.Class);
        Assert.Contains(keyPath, failureKey.Detail, StringComparison.Ordinal);
        Assert.Contains("refuses to start over plain http", failureKey.Detail, StringComparison.Ordinal); // the no-silent-fallback promise is in the line

        File.Delete(certPath);
        File.WriteAllText(keyPath, keyPem);
        var missingCert = TlsSettings.Load(certPath, keyPath, out var failureCert);
        Assert.Null(missingCert);
        Assert.Equal("missing", failureCert!.Class);
        Assert.Contains(certPath, failureCert.Detail, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Names_Unparseable_When_The_Pair_Is_Not_A_Servable_PEM_Pair()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var certPath = Path.Combine(dir, "cert.pem");
        var keyPath = Path.Combine(dir, "key.pem");
        File.WriteAllText(certPath, "not a certificate at all");
        File.WriteAllText(keyPath, "nor a key");

        var cert = TlsSettings.Load(certPath, keyPath, out var failure);
        Assert.Null(cert);
        Assert.Equal("unparseable", failure!.Class);
        Assert.Contains(certPath, failure.Detail, StringComparison.Ordinal);
        Assert.Contains(keyPath, failure.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN", failure.Detail, StringComparison.Ordinal); // never file bytes in the line

        // A certificate with no private key (a cert-only PEM paired with an empty key) is the same class.
        var (certPem, _) = TlsTestCertificates.HealthyPair();
        File.WriteAllText(certPath, certPem);
        File.WriteAllText(keyPath, "");
        var noKey = TlsSettings.Load(certPath, keyPath, out var failureNoKey);
        Assert.Null(noKey);
        Assert.Equal("unparseable", failureNoKey!.Class);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Names_Expired_When_The_Certificate_Is_Past_Its_NotAfter()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var now = DateTimeOffset.UtcNow;
        var (certPath, keyPath) = TlsTestCertificates.WritePair(dir, notBefore: now.AddDays(-30), notAfter: now.AddDays(-1));

        var cert = TlsSettings.Load(certPath, keyPath, out var failure);
        Assert.Null(cert);
        Assert.Equal("expired", failure!.Class);
        Assert.Contains(certPath, failure.Detail, StringComparison.Ordinal);
        // Names the expiry date in the host-local zone — Load formats the Kind=Local NotAfter in that zone, so the
        // expected date is read in the same one and the two can never flip apart near a zone's midnight (#692).
        Assert.Contains(now.AddDays(-1).LocalDateTime.ToString("yyyy-MM-dd"), failure.Detail, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Load_Returns_The_Certificate_For_A_Healthy_Pair_And_It_Serves_The_Subject_And_Expiry()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var now = DateTimeOffset.UtcNow;
        var (certPath, keyPath) = TlsTestCertificates.WritePair(dir, cn: "admin.example.test", notBefore: now.AddDays(-1), notAfter: now.AddDays(90));

        using var cert = TlsSettings.Load(certPath, keyPath, out var failure);
        Assert.Null(failure);
        Assert.NotNull(cert);
        Assert.True(cert!.HasPrivateKey);
        Assert.Contains("admin.example.test", cert.Subject, StringComparison.Ordinal);
        // NotAfter arrives host-local (Kind=Local); the expected date is the same instant's date in that same zone,
        // so the served expiry is checked without a UTC-vs-local day flip near a zone's midnight (#692).
        Assert.Equal(now.AddDays(90).LocalDateTime.Date, cert.NotAfter.Date);

        // The options record the host serves from reports the same subject + expiry (the card's two fields).
        var options = new TlsOptions(certPath, keyPath, cert);
        Assert.True(options.Serving);
        Assert.Contains("admin.example.test", options.Subject, StringComparison.Ordinal);
        Assert.Equal(cert.NotAfter, options.NotAfterUtc);
    }

    // ---- the daily expiry recheck -------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ExpiryWarningDue_Is_True_Inside_The_14_Day_Window_And_While_Expired()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        Assert.True(TlsSettings.ExpiryWarningDue(now.AddDays(14), now)); // exactly 14 days — inside (<=)
        Assert.True(TlsSettings.ExpiryWarningDue(now.AddDays(13), now));
        Assert.True(TlsSettings.ExpiryWarningDue(now.AddDays(-1), now)); // already expired stays true
        Assert.False(TlsSettings.ExpiryWarningDue(now.AddDays(15), now));
        Assert.False(TlsSettings.ExpiryWarningDue(now.AddDays(400), now));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void RunExpiryRecheck_Warns_Once_Inside_The_Window_And_Stays_Silent_Outside()
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var warned = new List<string>();
        var warn = (string m) => warned.Add(m);

        using (var soon = CertExpiringIn(10, now))
        {
            Assert.True(TlsSettings.RunExpiryRecheck(soon, "/data/tls/cert.pem", now, warn));
            Assert.Single(warned);
            Assert.Contains("expires in 10 day(s)", warned[0], StringComparison.Ordinal);
            Assert.Contains("/data/tls/cert.pem", warned[0], StringComparison.Ordinal);
            Assert.Contains("renew it and restart", warned[0], StringComparison.Ordinal);
        }

        warned.Clear();
        using (var later = CertExpiringIn(20, now))
        {
            Assert.False(TlsSettings.RunExpiryRecheck(later, "/data/tls/cert.pem", now, warn)); // outside the window — silent
            Assert.Empty(warned);
        }

        using (var expired = CertExpiringIn(-3, now))
        {
            Assert.True(TlsSettings.RunExpiryRecheck(expired, "/data/tls/cert.pem", now, warn));
            Assert.Contains("expired on", warned.Single(), StringComparison.Ordinal);
        }
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private static SettingsStore OpenWith(string json)
    {
        var path = Path.Combine(TempDir(), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        return SettingsStore.Open(path);
    }

    /// <summary>A certificate whose NotAfter is <paramref name="days"/> from <paramref name="now"/> (negative = expired);
    /// NotBefore sits 30 days before NotAfter so the window is always well-formed.</summary>
    private static X509Certificate2 CertExpiringIn(int days, DateTimeOffset now)
    {
        var (certPem, keyPem) = TlsTestCertificates.MakePair(notBefore: now.AddDays(days - 30), notAfter: now.AddDays(days));
        return X509Certificate2.CreateFromPem(certPem, keyPem);
    }
}
