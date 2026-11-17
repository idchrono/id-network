using System.Security.Cryptography.X509Certificates;
using System.Text;
using Certes;
using Certes.Pkcs;
using IdNet.Core.Install;

namespace IdNet.Server.Tls;

/// <summary>The issued certificate on disk and in memory (spec #233): <c>&lt;data&gt;/tls/cert.pem</c> (leaf + issuer chain,
/// PEM) and <c>&lt;data&gt;/tls/key.pem</c> (its private key), both 0600 via <see cref="ServiceFiles.WriteSecretFile"/> —
/// born-0600 temp + rename, so a crash never leaves a readable-or-partial secret and the key PEM never hits a log.
/// The in-memory <see cref="Current"/> is an <see cref="X509Certificate2"/> carrying the private key plus the issuer
/// chain (assembled through an in-memory PKCS#12 so Kestrel presents the intermediates too — on Linux only the
/// chain attached to the certificate context is sent on the wire); <see cref="PublicTlsHost"/> reads it per handshake,
/// so <see cref="Save"/> hot-swaps the served leaf without touching the listener. <see cref="Changed"/> signals the
/// swap to anyone caching the view; the old instance is left to the GC since live handshakes may still reference it.</summary>
public sealed class CertStore
{
    public const string CertFileName = "cert.pem";
    public const string KeyFileName = "key.pem";

    private readonly string _dir;
    private readonly object _gate = new(); // serializes Save vs TryLoad swaps; two stores over one dir still write via atomic rename
    private X509Certificate2? _current; // swapped under _gate, read lock-free (a stale reference is always a valid cert)
    private X509Certificate2[] _issuers = []; // chain companions of _current, swapped together

    public CertStore(string tlsDir)
    {
        _dir = tlsDir;
    }

    /// <summary>The live certificate view for the TLS selector, or null while nothing valid is loaded. Never dispose
    /// this from a caller — the store owns its lifetime.</summary>
    public X509Certificate2? Current => Volatile.Read(ref _current);

    /// <summary>The issuer chain parsed from <c>cert.pem</c> (leaf excluded). On Linux an <see cref="X509Certificate2"/>
    /// carries no ambient chain, so <see cref="PublicTlsHost"/> passes these to <c>SslStreamCertificateContext</c>
    /// per handshake — without them the server presents only the leaf and browsers reject the site.</summary>
    public IReadOnlyList<X509Certificate2> Issuers => Volatile.Read(ref _issuers);

    /// <summary>Raised after <see cref="Current"/> is replaced (issuance or renewal) — the hot-swap signal for
    /// caches and the SSE surface.</summary>
    public event Action? Changed;

    public string CertPath => Path.Combine(_dir, CertFileName);

    public string KeyPath => Path.Combine(_dir, KeyFileName);

    /// <summary>Loads <c>cert.pem</c> + <c>key.pem</c> into <see cref="Current"/> when both exist and parse — a boot
    /// with a still-valid certificate must not place a new ACME order. Corrupt or mismatched files are treated as
    /// absent (the renewal loop re-issues), never fatal; returns whether a certificate is now loaded.</summary>
    public bool TryLoad()
    {
        try
        {
            if (!File.Exists(CertPath) || !File.Exists(KeyPath))
            {
                return false;
            }

            var (cert, issuers) = Import(File.ReadAllText(CertPath), File.ReadAllText(KeyPath));
            Volatile.Write(ref _current, cert);
            Volatile.Write(ref _issuers, issuers);
            return true;
        }
        catch
        {
            // an unusable stored cert is the same as none — the issuance loop replaces it; the key files stay on disk
            Volatile.Write(ref _current, null);
            Volatile.Write(ref _issuers, []);
            return false;
        }
    }

    /// <summary>Persists a fresh issuance (leaf + issuer chain + key) atomically at 0600 and swaps the in-memory view.
    /// The key lands first, then the cert, then the view — a reader that observes <see cref="Current"/> non-null after
    /// a crash between the two writes still sees a matching pair, and the next <see cref="TryLoad"/> re-validates.</summary>
    public void Save(string leafPem, IReadOnlyList<string> issuerChainPem, string privateKeyPem)
    {
        var chain = leafPem.TrimEnd() + "\n" + string.Concat(issuerChainPem.Select(p => p.TrimEnd() + "\n"));
        lock (_gate)
        {
            ServiceFiles.WriteSecretFile(KeyPath, privateKeyPem.TrimEnd() + "\n");
            ServiceFiles.WriteSecretFile(CertPath, chain);
            var (cert, issuers) = Import(chain, privateKeyPem);
            Volatile.Write(ref _current, cert);
            Volatile.Write(ref _issuers, issuers);
        }

        Changed?.Invoke();
    }

    /// <summary>Builds the private-key <see cref="X509Certificate2"/> and the parsed issuer list from PEMs. The chain
    /// rides along through an in-memory PKCS#12 (<see cref="PfxBuilder"/>) so Windows Schannel presents the full
    /// chain from the certificate itself; Linux/OpenSSL ignores PKCS#12 aux bags, which is why the issuers are also
    /// returned as a separate list for <c>SslStreamCertificateContext</c> (see <see cref="Issuers"/>). The browsers
    /// need the intermediate, LE does not serve a cross-signed root. Nothing but the ephemeral in-memory blob passes
    /// through PKCS#12; disk keeps plain PEMs.</summary>
    private static (X509Certificate2 Leaf, X509Certificate2[] Issuers) Import(string certPem, string keyPem)
    {
        var pems = SplitPem(certPem);
        if (pems.Count == 0)
        {
            throw new InvalidDataException("cert.pem contains no certificate");
        }

        var pfx = new PfxBuilder(PemToDer(pems[0]), KeyFactory.FromPem(keyPem));
        var issuers = new X509Certificate2[pems.Count - 1];
        for (var i = 1; i < pems.Count; i++)
        {
            pfx.AddIssuer(PemToDer(pems[i]));
            issuers[i - 1] = X509CertificateLoader.LoadCertificate(PemToDer(pems[i]));
        }

        return (X509CertificateLoader.LoadPkcs12(pfx.Build("idnet-tls", string.Empty), string.Empty, X509KeyStorageFlags.Exportable), issuers);
    }

    /// <summary>The individual PEM certificate blocks, leaf first (the same split Certes applies to a downloaded chain).</summary>
    private static IReadOnlyList<string> SplitPem(string pem) =>
        pem
            .Split("-----END CERTIFICATE-----", StringSplitOptions.RemoveEmptyEntries)
            .Where(chunk => chunk.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
            .Select(chunk => chunk.Trim() + "\n-----END CERTIFICATE-----\n")
            .ToList();

    private static byte[] PemToDer(string pem)
    {
        var body = pem
            .Split('\n')
            .Where(line => !line.Contains("-----", StringComparison.Ordinal))
            .Aggregate(new StringBuilder(), (sb, line) => sb.Append(line.Trim()));
        return Convert.FromBase64String(body.ToString());
    }
}
