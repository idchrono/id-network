using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Install;

namespace IdNet.Core.Crypto;

/// <summary>A node's long-term identity: an X25519 static keypair. The NodeId is a 16-byte fingerprint
/// of the public key, used to address peers on the wire without shipping full keys in every frame.</summary>
public sealed record KeyPair(byte[] Private, byte[] Public)
{
    [JsonIgnore] public byte[] Id => Identity.Fingerprint(Public);

    public static KeyPair Generate()
    {
        var priv = Crypto.GeneratePrivateKey();
        return new KeyPair(priv, Crypto.PublicKeyFromPrivate(priv));
    }

    /// <summary>Build a keypair from a private key: new-format client configs carry the server-generated private key
    /// (nodeKeyHex) and the public half is derived, so the config stays one field.</summary>
    public static KeyPair FromPrivate(byte[] privateKey) => new(privateKey, Crypto.PublicKeyFromPrivate(privateKey));

    private sealed record Persisted(string PrivateHex, string PublicHex);

    public void Save(string path) =>
        ServiceFiles.WriteSecretFile(path, JsonSerializer.Serialize(new Persisted(Private.ToHex(), Public.ToHex()))); // #270: the secret-file rule (ServerKeyStore #211 pattern) — a 0600 temp + rename, the key never lands umask-born

    public static KeyPair Load(string path)
    {
        var text = File.ReadAllText(path);
        ServiceFiles.TightenSecretMode(path); // #277: tighten on read (the client's token file does the same since #211) — best effort, the read stands
        var p = JsonSerializer.Deserialize<Persisted>(text)!;
        var priv = Convert.FromHexString(p.PrivateHex);
        var pub = Convert.FromHexString(p.PublicHex);
        if (priv.Length != 32 || pub.Length != 32) // #270: an X25519 keypair or nothing — a wrong-length half would mint a NodeId from garbage
        {
            throw new InvalidDataException($"{path}: keypair halves must be 32 bytes, got {priv.Length} and {pub.Length}");
        }

        if (!pub.SequenceEqual(Crypto.PublicKeyFromPrivate(priv))) // a tampered public half must not silently change who this node is
        {
            throw new InvalidDataException($"{path}: public half does not match the private half");
        }

        return new KeyPair(priv, pub);
    }
}

public static class Identity
{
    /// <summary>16-byte NodeId derived from the public key (SHA-256 truncated).</summary>
    public static byte[] Fingerprint(ReadOnlySpan<byte> publicKey) => Crypto.Sha256(publicKey)[..16];

    public static string Display(byte[] id) => Convert.ToHexString(id).ToLowerInvariant(); // human display only

    /// <summary>Inverse of <see cref="Display"/>: parse a hex NodeId back to its 16 raw bytes.</summary>
    public static byte[] FromDisplay(string hex) => Convert.FromHexString(hex);
}
