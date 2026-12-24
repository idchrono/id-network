using System.Text;
using IdNet.Core.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace IdNet.Core.Updates;

/// <summary>The Ed25519 signature envelope over the downloads manifest (spec #210): what the server's per-deployment key vouches
/// for an update offer when no authenticated announcement covers it — the manifest could only ever vouch for itself (its own sha256
/// next to its own hashes), so a network attacker could hand out a self-consistent attacker release. An Ed25519 key the clients
/// pinned at join breaks that self-attestation: only the server's key produces offers its clients verify.
/// The payload is CANONICAL and deliberately boring: the manifest serialized with <c>signature</c> omitted —
/// <see cref="CanonicalPayload"/> — a golden test pins the exact bytes, so signer and verifier can never drift on what was signed
/// (the field lives on the same record and is emitted last, so "sign everything except the signature" needs no second model type).
/// Surface: <see cref="Sign"/> / <see cref="TryVerify"/> only — key material lives outside (spec #461: the release seed is CI's
/// secret, read by tools/IdNet.ReleaseManifest; clients verify against the built-in <see cref="UpdateFeeds.ReleasePublicKeyHex"/>).</summary>
public static class UpdateSigning
{
    /// <summary>Ed25519 key size in bytes (private seed and public key alike).</summary>
    public const int KeyLen = 32;

    /// <summary>Ed25519 signature size in bytes.</summary>
    public const int SignatureLen = 64;

    /// <summary>The bytes the signature covers: the manifest serialized with <see cref="DownloadsManifest.Signature"/> omitted —
    /// camelCase wire shape, nulls dropped, property order fixed by the record declaration (deterministic; pinned by a golden test).
    /// UTF-8, no trailing newline.</summary>
    public static byte[] CanonicalPayload(DownloadsManifest manifest) => Encoding.UTF8.GetBytes((manifest with { Signature = null }).ToJson());

    /// <summary>Signs the canonical payload and returns the manifest carrying the signature (lowercase hex in
    /// <see cref="DownloadsManifest.Signature"/>) — the publisher's write step (task 03) funnels every manifest through here.</summary>
    /// <exception cref="ArgumentException"><paramref name="privateKey"/> is not a 32-byte Ed25519 seed.</exception>
    public static DownloadsManifest Sign(DownloadsManifest manifest, byte[] privateKey)
    {
        if (privateKey is not { Length: KeyLen })
        {
            throw new ArgumentException($"update signing key must be {KeyLen} bytes", nameof(privateKey));
        }

        var payload = CanonicalPayload(manifest);
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, new Ed25519PrivateKeyParameters(privateKey, 0));
        signer.BlockUpdate(payload, 0, payload.Length);
        return manifest with { Signature = signer.GenerateSignature().ToHex() };
    }

    /// <summary>Verifies <see cref="DownloadsManifest.Signature"/> over the canonical payload against the pinned public key
    /// (lowercase/upper hex, 32 bytes). TRUE only for an intact document under the matching key. Never throws: a missing
    /// signature, malformed hex, wrong-length key or hostile payload all answer false — verification failing IS its error path,
    /// and the caller's contract is fail-closed.</summary>
    public static bool TryVerify(DownloadsManifest manifest, string? signerPublicKeyHex)
    {
        if (!TryDecode(signerPublicKeyHex, KeyLen, out var pub) || !TryDecode(manifest.Signature, SignatureLen, out var sig))
        {
            return false;
        }

        try
        {
            var payload = CanonicalPayload(manifest);
            var verifier = new Ed25519Signer();
            verifier.Init(forSigning: false, new Ed25519PublicKeyParameters(pub, 0));
            verifier.BlockUpdate(payload, 0, payload.Length);
            return verifier.VerifySignature(sig);
        }
        catch (Exception)
        {
            return false; // BouncyCastle rejects an invalid key encoding (ArgumentException) or hostile input with an exception — a verification surface that throws turns a reject into an aborted check
        }
    }

    /// <summary>The public key an Ed25519 private seed (32 bytes) corresponds to — mint-time helper for the key store; hex at the wire edge.</summary>
    public static string PublicHex(byte[] privateKey)
    {
        if (privateKey is not { Length: KeyLen })
        {
            throw new ArgumentException($"update signing key must be {KeyLen} bytes", nameof(privateKey));
        }

        return new Ed25519PrivateKeyParameters(privateKey, 0).GeneratePublicKey().GetEncoded().ToHex();
    }

    private static bool TryDecode(string? hex, int byteLen, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != byteLen * 2)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            return false;
        }

        return bytes.Length == byteLen;
    }
}
