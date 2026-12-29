using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using Xunit;

namespace IdNet.Tests;

/// <summary>ServerKeyStore (plan per-client-keys #17): <c>&lt;data&gt;/server-key.json</c> is minted once, reloaded
/// unchanged on later boots, written 0600 on Unix, and a corrupt file fails loud instead of re-minting.</summary>
public class ServerKeyStoreTests
{
    private sealed class TempDataDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"idnet-serverkey-{Guid.NewGuid():N}");
        public string KeyPath => System.IO.Path.Combine(Path, ServerKeyStore.FileName);
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void First_Call_Mints_And_Persists_A_Consistent_Keypair()
    {
        using var td = new TempDataDir();

        var key = ServerKeyStore.LoadOrMint(td.KeyPath, out var minted);

        Assert.True(minted, "no file yet — the first call must mint");
        Assert.True(File.Exists(td.KeyPath), "the minted key must reach disk at first boot");
        Assert.False(File.Exists(td.KeyPath + ".tmp"), "the atomic write must not leave its tmp file behind");
        Assert.Equal(32, key.Private.Length);
        Assert.Equal(Crypto.PublicKeyFromPrivate(key.Private), key.Public);
        var text = File.ReadAllText(td.KeyPath);
        Assert.Contains(key.Private.ToHex(), text);
        Assert.Contains(key.Public.ToHex(), text);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Second_Call_Loads_The_Same_Key_Without_Rewriting_The_File()
    {
        using var td = new TempDataDir();
        var first = ServerKeyStore.LoadOrMint(td.KeyPath, out _);
        var bytesBefore = File.ReadAllBytes(td.KeyPath);

        var second = ServerKeyStore.LoadOrMint(td.KeyPath, out var minted);

        Assert.False(minted, "an existing file must be loaded, never re-minted");
        Assert.Equal(first.Private, second.Private);
        Assert.Equal(first.Public, second.Public);
        Assert.Equal(bytesBefore, File.ReadAllBytes(td.KeyPath));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Key_File_Is_Owner_Only_On_Unix()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // POSIX modes do not exist on Windows — the assertion only applies on Unix
        }

        using var td = new TempDataDir();
        ServerKeyStore.LoadOrMint(td.KeyPath, out _);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(td.KeyPath));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]                                                         // empty file
    [InlineData("not json at all")]                                          // garbage
    [InlineData("""{"privateHex":"zz","publicHex":"00"}""")]                 // not hex
    [InlineData("""{"privateHex":"0011","publicHex":"0011"}""")]             // wrong length
    public void Corrupt_File_Throws_And_Is_Left_Untouched(string content)
    {
        using var td = new TempDataDir();
        Directory.CreateDirectory(td.Path);
        File.WriteAllText(td.KeyPath, content);

        var ex = Assert.Throws<InvalidDataException>(() => ServerKeyStore.LoadOrMint(td.KeyPath, out _));

        Assert.Contains(ServerKeyStore.FileName, ex.Message);
        Assert.Equal(content, File.ReadAllText(td.KeyPath)); // never silently re-minted over the operator's file
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Public_Half_That_Does_Not_Match_The_Private_Half_Throws()
    {
        using var td = new TempDataDir();
        var a = ServerKeyStore.LoadOrMint(td.KeyPath, out _);
        var b = KeyPair.Generate();
        File.WriteAllText(td.KeyPath, $$"""{"privateHex":"{{a.Private.ToHex()}}","publicHex":"{{b.Public.ToHex()}}"}""");

        var ex = Assert.Throws<InvalidDataException>(() => ServerKeyStore.LoadOrMint(td.KeyPath, out _));

        Assert.Contains("does not match", ex.Message);
    }

    // ---- #277: tighten on read — a server key restored at 0644 never stays that way --------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Loading_A_Loosely_Permissioned_Server_Key_Tightens_It_To_0600()
    {
        using var td = new TempDataDir();
        ServerKeyStore.LoadOrMint(td.KeyPath, out _);
        if (OperatingSystem.IsWindows())
        {
            return; // modes do not exist there
        }

        File.SetUnixFileMode(td.KeyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); // the repro: restore/old-copy left it 0644

        ServerKeyStore.LoadOrMint(td.KeyPath, out var minted);

        Assert.False(minted); // a load, not a re-mint
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(td.KeyPath));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void KeyPair_Load_Tightens_A_Loosely_Permissioned_Key_File()
    {
        using var td = new TempDataDir();
        var kp = KeyPair.Generate();
        var path = System.IO.Path.Combine(td.Path, "identity.json");
        kp.Save(path);
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var back = KeyPair.Load(path); // the client identity file rides the same tighten-on-read rule (#277)

        Assert.Equal(kp.Private.ToHex(), back.Private.ToHex());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }
}
