using IdNet.Core.Install;
using System.Text.Json;
using IdNet.Core.Crypto;

namespace IdNet.Core.Coordination;

/// <summary>The server's long-term X25519 static key (plan per-client-keys #17): the responder static of the Noise IK
/// session handshake, whose public half every minted client config carries. Persisted as <c>&lt;data&gt;/server-key.json</c>
/// (private + public hex, atomic tmp+move, 0600 on Unix) and therefore part of every backup. Minted ONCE on first boot;
/// later boots load it. A file that exists but cannot be read back as a consistent keypair is a hard startup error —
/// silently re-minting would invalidate every issued config.</summary>
public static class ServerKeyStore
{
    public const string FileName = "server-key.json";

    // Mutable internal row: the JSON (de)serializer needs plain setters.
    private sealed class Row
    {
        public string PrivateHex { get; set; } = "";
        public string PublicHex { get; set; } = "";
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    /// <summary>Load <paramref name="path"/> or, when it does not exist, mint a fresh keypair and persist it there.</summary>
    /// <param name="minted">True when this call created the key (first boot), false when it was loaded.</param>
    /// <exception cref="InvalidDataException">The file exists but is unreadable, malformed, or its public half does not
    /// match its private half.</exception>
    public static KeyPair LoadOrMint(string path, out bool minted)
    {
        if (File.Exists(path))
        {
            minted = false;
            return Load(path);
        }

        var key = KeyPair.Generate();
        Persist(path, key);
        minted = true;
        return key;
    }

    private static KeyPair Load(string path)
    {
        Row? row;
        try
        {
            var text = File.ReadAllText(path);
            ServiceFiles.TightenSecretMode(path); // #277: tighten on read — a 0644 server key from an old restore never stays that way
            row = JsonSerializer.Deserialize<Row>(text, Json);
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
        var pub = ParseKey(path, "publicHex", row.PublicHex);
        var key = KeyPair.FromPrivate(priv);
        if (!key.Public.AsSpan().SequenceEqual(pub))
        {
            throw Corrupt(path, "publicHex does not match privateHex");
        }

        return key;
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

        if (bytes.Length != Crypto.Crypto.KeyLen)
        {
            throw Corrupt(path, $"{field} is {bytes.Length} bytes, want {Crypto.Crypto.KeyLen}");
        }

        return bytes;
    }

    private static InvalidDataException Corrupt(string path, string why)
        => new($"server key file '{path}' is corrupt: {why}. Restore it from a backup — deleting it mints a NEW server key and every issued client config stops working");

    private static void Persist(string path, KeyPair key)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is { Length: > 0 })
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        File.Delete(tmp); // a stale tmp would keep its old mode — the private key must be born 0600
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var w = new StreamWriter(tmp, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false), options))
        {
            w.Write(JsonSerializer.Serialize(new Row { PrivateHex = key.Private.ToHex(), PublicHex = key.Public.ToHex() }, Json) + "\n");
        }

        File.Move(tmp, path, overwrite: true); // atomic on POSIX: a crash mid-write can't leave a torn server key
    }
}
