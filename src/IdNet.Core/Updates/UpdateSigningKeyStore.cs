using System.Security.Cryptography;
using System.Text.Json;
using IdNet.Core.Crypto;
using IdNet.Core.Install;

namespace IdNet.Core.Updates;

/// <summary>The per-deployment update-signing keypair (spec #210): the secret behind <see cref="DownloadsManifest.Signature"/>,
/// whose public half clients pin at join and refresh on every registration. Releases are operator-built — there is no project-side
/// key holder, so every server mints its OWN key. Persisted as <c>&lt;data&gt;/update-sign-key.json</c> (private + public hex); the
/// private half lands 0600 via <see cref="ServiceFiles.WriteSecretFile"/> — the ServerKeyStore/#211 pattern — and is therefore part
/// of every backup. Minted on first need (first publish, first join-config answer); later loads reuse it.
/// A file that exists but cannot be read back as a consistent keypair is a hard error, never a silent re-mint: replacing the key
/// makes every pinned client reject the manifests signed with the old one until the next publish re-signs and a re-registration
/// re-pins — fail-closed by design (the rotation semantics #210 documents), which is exactly why it must not happen by accident.</summary>
public sealed class UpdateSigningKeyStore
{
    /// <summary>The file name inside the server's data dir — callers compose the path (<c>Path.Combine(dataDir, FileName)</c>).</summary>
    public const string FileName = "update-sign-key.json";

    /// <summary>The 32-byte Ed25519 private seed. Never serialized out of this type beyond the store file itself.</summary>
    public byte[] Private { get; }

    /// <summary>The lowercase-hex public key — what the join-config response and <c>Registered</c> carry and what clients pin.</summary>
    public string PublicHex { get; }

    private UpdateSigningKeyStore(byte[] privateSeed)
    {
        Private = privateSeed;
        PublicHex = UpdateSigning.PublicHex(privateSeed);
    }

    /// <summary>Read <paramref name="path"/> or, when it does not exist, mint a fresh keypair and persist it there (0600, atomic).</summary>
    /// <param name="minted">True when this call created the key (first need), false when it was loaded.</param>
    /// <exception cref="InvalidDataException">The file exists but is unreadable, malformed, or its public half does not match its
    /// private half — re-minting silently would invalidate every pinned client, so the operator restores the file or rotates on purpose.</exception>
    public static UpdateSigningKeyStore LoadOrMint(string path, out bool minted)
    {
        if (File.Exists(path))
        {
            minted = false;
            return Load(path);
        }

        var seed = RandomNumberGenerator.GetBytes(UpdateSigning.KeyLen);
        var store = new UpdateSigningKeyStore(seed);
        minted = true;
        try
        {
            ServiceFiles.WriteSecretFile(path, JsonSerializer.Serialize(new Row { PrivateHex = seed.ToHex(), PublicHex = store.PublicHex }, Json) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"could not write the update signing key file '{path}': {e.Message}");
        }

        return store;
    }

    private sealed record Row
    {
        public string PrivateHex { get; set; } = "";
        public string PublicHex { get; set; } = "";
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private static UpdateSigningKeyStore Load(string path)
    {
        Row? row;
        try
        {
            row = JsonSerializer.Deserialize<Row>(File.ReadAllText(path), Json);
        }
        catch (JsonException ex)
        {
            throw Corrupt(path, $"not valid JSON ({ex.Message})");
        }

        if (row is null)
        {
            throw Corrupt(path, "empty");
        }

        var priv = ParseKey(path, "privateHex", row.PrivateHex);
        ParseKey(path, "publicHex", row.PublicHex);

        var store = new UpdateSigningKeyStore(priv);
        if (!string.Equals(store.PublicHex, row.PublicHex.Trim().ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw Corrupt(path, "publicHex does not match privateHex");
        }

        return store;
    }

    private static byte[] ParseKey(string path, string field, string hex)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            throw Corrupt(path, $"{field} is not hex");
        }

        if (bytes.Length != UpdateSigning.KeyLen)
        {
            throw Corrupt(path, $"{field} is {bytes.Length} bytes, want {UpdateSigning.KeyLen}");
        }

        return bytes;
    }

    private static InvalidDataException Corrupt(string path, string why)
        => new($"update signing key file '{path}' is corrupt: {why}. Restore it from a backup — replacing it means every client that pinned the old key refuses updates until it re-registers, and manifests signed with the old key stay refused until the next publish");

    /// <summary>Signs a manifest with this deployment's key (the publisher's write step).</summary>
    public DownloadsManifest Sign(DownloadsManifest manifest) => UpdateSigning.Sign(manifest, Private);
}
