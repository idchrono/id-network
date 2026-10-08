using System.Text.Json;
using System.Text.Json.Serialization;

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

    public void Save(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (dir.Length > 0)
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Persisted(Private.ToHex(), Public.ToHex())));
        File.Move(tmp, path, overwrite: true); // atomic on POSIX: a crash mid-write can't leave a torn gateway key
    }

    public static KeyPair Load(string path)
    {
        var p = JsonSerializer.Deserialize<Persisted>(File.ReadAllText(path))!;
        return new KeyPair(Convert.FromHexString(p.PrivateHex), Convert.FromHexString(p.PublicHex));
    }

    /// <summary>Load the keypair from disk, creating and persisting a fresh one if absent.</summary>
    public static KeyPair LoadOrCreate(string path) => File.Exists(path) ? Load(path) : CreateAndSave(path);

    private static KeyPair CreateAndSave(string path) { var kp = Generate(); kp.Save(path); return kp; }
}

public static class Identity
{
    /// <summary>16-byte NodeId derived from the public key (SHA-256 truncated).</summary>
    public static byte[] Fingerprint(ReadOnlySpan<byte> publicKey) => Crypto.Sha256(publicKey)[..16];

    public static string Display(byte[] id) => Convert.ToHexString(id).ToLowerInvariant(); // human display only

    /// <summary>Inverse of <see cref="Display"/>: parse a hex NodeId back to its 16 raw bytes.</summary>
    public static byte[] FromDisplay(string hex) => Convert.FromHexString(hex);
}
