using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using IdNet.Core.Settings;

namespace IdNet.Server.Web;

/// <summary>The built-in admin TLS configuration handed to <see cref="WebServer"/> (spec #640): the resolved
/// certificate/key paths (the saved <c>tls.certPath</c>/<c>tls.keyPath</c> settings, else the
/// <c>&lt;data&gt;/tls/cert.pem</c> + <c>key.pem</c> convention the exposure guide already names) plus the loaded
/// certificate when <c>tls.enabled</c> is on and the pair validated at startup. A null <see cref="Certificate"/>
/// means this process serves plain http (the setting off, or the web ui off); a non-null one makes the primary
/// listener serve https on the SAME bind and port. The mesh listener never takes it — it rides the E2E-encrypted
/// mesh and stays http by design.</summary>
public sealed record TlsOptions(string CertPath, string KeyPath, X509Certificate2? Certificate = null)
{
    /// <summary>True while this process serves https (the certificate loaded at startup).</summary>
    public bool Serving => Certificate is not null;

    /// <summary>The loaded certificate's subject, or null while no certificate is loaded (null-omitted on the wire).</summary>
    public string? Subject => Certificate?.Subject;

    /// <summary>The loaded certificate's expiry, or null while none is loaded (null-omitted on the wire).</summary>
    public DateTimeOffset? NotAfterUtc => Certificate?.NotAfter;
}

/// <summary>Why a built-in-TLS startup validation refused the pair (spec #640), in the security.json fail-closed
/// shape: one class naming the failure and one detail carrying the recovery — never file bytes or key material.
/// <see cref="Message"/> is the single Error line <c>Program.cs</c> logs before the fail-closed exit.</summary>
public sealed record TlsStartupFailure(string Class, string Detail)
{
    public string Message => $"tls: {Class} — {Detail}";
}

/// <summary>The built-in admin TLS (spec #640): resolves the three restart-applied settings keys, loads and
/// validates the operator's PEM certificate/key pair at startup, and runs the daily expiry recheck. Validation is
/// fail-closed — a pair that is missing, unparseable or expired refuses the start with one Error naming the class
/// (the security.json pattern), never a silent plain-http fallback; an expired certificate is the operator's to
/// renew (there is no ACME and no auto-renewal), so the recheck Warns <see cref="ExpiryWarnDays"/> ahead.</summary>
public static class TlsSettings
{
    /// <summary>The daily recheck Warns once the certificate expires within this many days (spec #640).</summary>
    public const int ExpiryWarnDays = 14;

    /// <summary>Resolves the certificate/key paths from the settings (saved value wins) over the data-dir
    /// convention the exposure guide already names — <c>&lt;data&gt;/tls/cert.pem</c> + <c>&lt;data&gt;/tls/key.pem</c>.
    /// A garbage or absent key reads as the default — never a brick (the load-tolerant SettingsStore rule); the pair
    /// itself is validated by <see cref="Load"/>.</summary>
    public static (string CertPath, string KeyPath) ResolvePaths(SettingsStore? settings, string dataDir)
    {
        var cert = settings?.Get<string?>(SettingsStore.TlsCertPathKey, null);
        var key = settings?.Get<string?>(SettingsStore.TlsKeyPathKey, null);
        return (
            !string.IsNullOrWhiteSpace(cert) ? cert!.Trim() : Path.Combine(dataDir, "tls", "cert.pem"),
            !string.IsNullOrWhiteSpace(key) ? key!.Trim() : Path.Combine(dataDir, "tls", "key.pem"));
    }

    /// <summary>Loads and validates the PEM pair for a startup that asked for TLS (spec #640). Returns the
    /// certificate to serve — the caller owns it — or null with <paramref name="failure"/> naming the class:
    /// <c>missing</c> (a file is not there), <c>unparseable</c> (the two files are not a PEM certificate/key pair
    /// the server can serve, including a certificate carrying no private key) or <c>expired</c>. Never throws for
    /// a bad pair — the caller turns the failure into the one Error line and the fail-closed exit.</summary>
    public static X509Certificate2? Load(string certPath, string keyPath, out TlsStartupFailure? failure)
    {
        failure = null;
        if (!File.Exists(certPath))
        {
            failure = new TlsStartupFailure("missing",
                $"the certificate file '{certPath}' does not exist — the admin ui refuses to start over plain http instead of falling back; place your PEM certificate there (or point tls.certPath / tls.keyPath at your pair), then restart");
            return null;
        }

        if (!File.Exists(keyPath))
        {
            failure = new TlsStartupFailure("missing",
                $"the key file '{keyPath}' does not exist — the admin ui refuses to start over plain http instead of falling back; place the PEM key pairing with '{certPath}' there (or point tls.certPath / tls.keyPath at your pair), then restart");
            return null;
        }

        X509Certificate2 certificate;
        try
        {
            certificate = X509Certificate2.CreateFromPem(File.ReadAllText(certPath), File.ReadAllText(keyPath));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
        {
            failure = new TlsStartupFailure("unparseable",
                $"'{certPath}' + '{keyPath}' are not a PEM certificate/key pair the server can serve ({ex.Message}) — the admin ui refuses to start over plain http instead of falling back; replace the pair or point tls.certPath / tls.keyPath at a valid one, then restart");
            return null;
        }

        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            failure = new TlsStartupFailure("unparseable",
                $"'{certPath}' carries no private key — the admin ui refuses to start over plain http instead of falling back; point tls.keyPath at the PEM key pairing with the certificate, then restart");
            return null;
        }

        if (certificate.NotAfter <= DateTimeOffset.UtcNow)
        {
            var expiredOn = certificate.NotAfter.ToString("yyyy-MM-dd");
            certificate.Dispose();
            failure = new TlsStartupFailure("expired",
                $"the certificate '{certPath}' expired on {expiredOn} — the admin ui refuses to start over plain http instead of falling back; replace it with a current certificate (or point tls.certPath / tls.keyPath at one), then restart");
            return null;
        }

        return certificate;
    }

    /// <summary>The daily expiry recheck's decision (spec #640): true while the certificate expires within
    /// <see cref="ExpiryWarnDays"/> — 14 days before expiry, and still true once expired (the process may have
    /// started weeks earlier; the NEXT start refuses an expired pair, this loop only Warns while it serves).</summary>
    public static bool ExpiryWarningDue(DateTimeOffset notAfterUtc, DateTimeOffset now) =>
        notAfterUtc <= now.AddDays(ExpiryWarnDays);

    /// <summary>One daily recheck pass (spec #640): Warns through <paramref name="warn"/> while the certificate is
    /// inside the <see cref="ExpiryWarnDays"/> window (or already expired), naming the path, the expiry and the
    /// renewal — the operator renews by hand; there is no ACME and no auto-renewal. Returns true when it Warned.
    /// Never carries key material.</summary>
    public static bool RunExpiryRecheck(X509Certificate2 certificate, string certPath, DateTimeOffset now, Action<string> warn)
    {
        if (!ExpiryWarningDue(certificate.NotAfter, now))
        {
            return false;
        }

        var notAfter = certificate.NotAfter;
        var left = notAfter - now;
        warn(left >= TimeSpan.Zero
            ? $"tls: certificate '{certPath}' expires in {(int)Math.Ceiling(left.TotalDays)} day(s) on {notAfter:yyyy-MM-dd} — renew it and restart the server; clients refuse an expired certificate"
            : $"tls: certificate '{certPath}' expired on {notAfter:yyyy-MM-dd} — renew it and restart the server; the next start refuses the pair, and clients already refuse it");
        return true;
    }
}
