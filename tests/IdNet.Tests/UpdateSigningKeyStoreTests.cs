using IdNet.Core.Updates;

namespace IdNet.Tests;

/// <summary>The per-deployment update-signing key store (spec #210 task 02): the ServerKeyStore/#211 posture for the manifest key —
/// mint once into a 0600 file, load forever, and NEVER re-mint over a file that exists but cannot be read back as a consistent
/// keypair (silent re-minting would invalidate every pinned client). Temp dirs only — no fixture left behind.</summary>
public class UpdateSigningKeyStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"idnet-signing-keys-{Guid.NewGuid():N}");

    public UpdateSigningKeyStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* scratch */ }
    }

    private string KeyPath(string name = "update-sign-key.json") => Path.Combine(_dir, name);

    [Fact]
    public void First_Load_Or_Mint_Mints_A_0600_File_The_Reload_Loads_Back()
    {
        var path = KeyPath();

        var mintedStore = UpdateSigningKeyStore.LoadOrMint(path, out var minted);
        Assert.True(minted);
        Assert.True(File.Exists(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // the secret is born 0600 (#211 pattern)
        }

        var again = UpdateSigningKeyStore.LoadOrMint(path, out minted);
        Assert.False(minted);
        Assert.Equal(mintedStore.PublicHex, again.PublicHex);
        Assert.Equal(mintedStore.Private, again.Private);

        // The minted pair signs and verifies through the primitive (the AC's end-to-end proof):
        var manifest = new DownloadsManifest
        {
            Latest = "2026.11.01.120000",
            Versions = [new DownloadVersionEntry { Version = "2026.11.01.120000", Artifacts = [new DownloadArtifact { Platform = "linux-x64", File = "idnet-client-linux-x64", Sha256 = new string('a', 64), Size = 1 }] }]
        };
        Assert.True(UpdateSigning.TryVerify(again.Sign(manifest), again.PublicHex));
    }

    [Fact]
    public void Store_File_Carries_Both_Halves_And_The_Public_Derives_From_The_Private()
    {
        var path = KeyPath();
        var store = UpdateSigningKeyStore.LoadOrMint(path, out _);

        var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var priv = doc.RootElement.GetProperty("privateHex").GetString()!;
        var pub = doc.RootElement.GetProperty("publicHex").GetString()!;
        Assert.Equal(64, priv.Length);
        Assert.Equal(64, pub.Length);
        Assert.Equal(pub, UpdateSigning.PublicHex(Convert.FromHexString(priv))); // consistent pair on disk, load-time guard's own rule
        Assert.Equal(pub, store.PublicHex);
    }

    [Theory]
    [InlineData("not json at all")] // corrupt
    [InlineData("{}")]              // missing halves
    [InlineData("null")]            // a bare null document
    public void Corrupt_File_Is_A_Hard_Error_Never_A_Silent_Remint(string broken)
    {
        var path = KeyPath();
        File.WriteAllText(path, broken);

        var ex = Assert.Throws<InvalidDataException>(() => UpdateSigningKeyStore.LoadOrMint(path, out _));
        Assert.Contains(path, ex.Message); // names the file the operator must restore or rotate on purpose
        Assert.Equal(broken, File.ReadAllText(path)); // the attempt never touched the existing file
    }

    [Theory]
    [InlineData("", "aaaaaaaa")] // empty private hex
    [InlineData("abc", "abc")]   // short halves
    public void Malformed_Key_Lengths_Are_Corruption(string privHex, string pubHex)
    {
        var path = KeyPath();
        File.WriteAllText(path, $"{{\"privateHex\":\"{privHex}\",\"publicHex\":\"{pubHex}\"}}");

        Assert.Throws<InvalidDataException>(() => UpdateSigningKeyStore.LoadOrMint(path, out _));
    }

    [Fact]
    public void A_Public_Half_That_Is_Not_The_Private_One_Is_Corruption()
    {
        var path = KeyPath();
        var store = UpdateSigningKeyStore.LoadOrMint(path, out _);

        // Rewrite the file with the right SHAPE but a public half that does not derive from the private — the load guard must refuse it.
        var foreignPublic = UpdateSigning.PublicHex(Enumerable.Range(9, 32).Select(i => (byte)i).ToArray());
        File.WriteAllText(path, $"{{\"privateHex\":\"{Convert.ToHexString(store.Private).ToLowerInvariant()}\",\"publicHex\":\"{foreignPublic}\"}}");

        var ex = Assert.Throws<InvalidDataException>(() => UpdateSigningKeyStore.LoadOrMint(path, out _));
        Assert.Contains("publicHex", ex.Message);
    }
}
