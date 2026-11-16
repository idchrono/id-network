using Certes;
using IdNet.Core.Install;

namespace IdNet.Server.Tls;

/// <summary>The ACME account key of this data dir (spec #233): minted ONCE as ECDSA P-256 into
/// <c>&lt;data&gt;/tls/account-key</c> at 0600 via <see cref="ServiceFiles.WriteSecretFile"/> (the repo's one secret writer —
/// born-0600 temp + rename, so no window where another local user could read it) and reloaded on every later boot.
/// Reusing the key means re-enabling TLS reuses the ACME account instead of registering a new one at the CA; the PEM
/// never appears in a log line.</summary>
public sealed class AcmeAccountStore
{
    public const string FileName = "account-key";

    private readonly string _dir;

    public AcmeAccountStore(string tlsDir)
    {
        _dir = tlsDir;
    }

    /// <summary>Full path of the key file (<c>&lt;data&gt;/tls/account-key</c>).</summary>
    public string FilePath => Path.Combine(_dir, FileName);

    /// <summary>The account key: loaded from disk when present, minted and persisted (atomically, 0600) on first use.</summary>
    public IKey LoadOrCreate()
    {
        if (File.Exists(FilePath))
        {
            return KeyFactory.FromPem(File.ReadAllText(FilePath));
        }

        var key = KeyFactory.NewKey(KeyAlgorithm.ES256);
        ServiceFiles.WriteSecretFile(FilePath, key.ToPem());
        return key;
    }
}
