using Xunit;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Server;

namespace IdNet.Tests;

/// <summary>SelfIdentity (plan server-mesh-web-ui task 01): the server's own zero-config node identity. Fresh data dir → a device
/// record minted through ClientStore.CreateClient + credential file written 0600 with matching key/client id; restart reuses it
/// (no second record, same nodeId); an ACTIVE name holder forces one suffixed retry whose WON name is persisted (idempotent after).
/// Diag lines never carry the private key. File-backed cases use a temp data dir holding both clients.json and server-node.json.</summary>
public class SelfNodeTests : IDisposable
{
    private static readonly byte[] PskDefault = Convert.FromHexString(new string('1', 64)); // 32 bytes

    private readonly string _dataDir;

    public SelfNodeTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-selfnode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { /* temp dir is ours; best effort */ }
    }

    // The server's real store shape: clients.json inside the data dir, network PSKs resolved by id ("default" exists).
    private ClientStore NewStore() => new(Path.Combine(_dataDir, "clients.json"), 7443, 7443, id => id == "default" ? PskDefault : throw new KeyNotFoundException(id));

    [Fact]
    public void Fresh_Data_Dir_Creates_Device_Record_And_Writes_600_Key_File()
    {
        var store = NewStore();
        var identity = SelfIdentity.TryLoadOrCreate(store, _dataDir, diag: null);

        Assert.NotNull(identity);
        Assert.Equal("idnet-server", identity!.Name);
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^c-[0-9a-f]{6}$"), identity.ClientId);

        // The device record exists in the clients store and matches what we returned (lookups, not file scraping).
        var record = Assert.Single(store.GetClients("default"));
        Assert.Equal(identity.Name, record.Name);
        Assert.False(record.Revoked);
        var entry = store.FindByNodeId("default", identity.NodeIdHex); // the registration lookup must find exactly this node id
        Assert.NotNull(entry);
        Assert.Equal(identity.ClientId, entry!.ClientId);

        // The credential file: written in the data dir with mode 0600 (a private key lives here), carrying both fields.
        var path = Path.Combine(_dataDir, "server-node.json");
        Assert.True(File.Exists(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // the conventional 0600 of credential stores

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(identity.NodeKeyHex, doc.RootElement.GetProperty("nodeKeyHex").GetString());
        Assert.Equal(identity.ClientId, doc.RootElement.GetProperty("clientId").GetString());
    }

    [Fact]
    public void Second_Call_Reuses_Identity_No_Second_Record_Same_NodeId()
    {
        var store = NewStore();
        var first = SelfIdentity.TryLoadOrCreate(store, _dataDir, diag: null);
        Assert.NotNull(first);

        // Same process again (the file now exists): reuse verbatim — no second client record anywhere.
        var sameProcess = SelfIdentity.TryLoadOrCreate(store, _dataDir, diag: null);
        Assert.Equal(first!.NodeKeyHex, sameProcess!.NodeKeyHex);
        Assert.Equal(first.ClientId, sameProcess.ClientId);

        // Simulated restart: a fresh store over the same clients.json + data dir still reuses one identity.
        var restarted = SelfIdentity.TryLoadOrCreate(NewStore(), _dataDir, diag: null);
        Assert.Equal((first.NodeKeyHex, first.ClientId, "idnet-server"), (restarted!.NodeKeyHex, restarted.ClientId, restarted.Name));

        var record = Assert.Single(NewStore().GetClients("default")); // exactly one device total — the self-node never double-registers
        Assert.Equal(first.ClientId, record.ClientId);
    }

    [Fact]
    public void Active_Name_Collision_Retries_Once_With_Suffix_And_Stays_Idempotent()
    {
        var store = NewStore();
        var decoy = store.CreateClient("default", "idnet-server", stealth: false, serverHost: "vps.example.com"); // an ACTIVE client already holds the name

        var identity = SelfIdentity.TryLoadOrCreate(store, _dataDir, diag: null);
        Assert.NotNull(identity);
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^idnet-server-[0-9a-f]{8}$"), identity!.Name); // suffixed fallback won
        Assert.NotEqual(decoy.ClientId, identity.ClientId);

        var records = store.GetClients("default");
        Assert.Equal(2, records.Count); // the decoy + exactly one self-record (the suffix attempt did not leave a second row)
        Assert.Contains(records, r => r.Name == "idnet-server" && r.ClientId == decoy.ClientId);

        // The won name is persisted → restarts reuse it: still two records total, same identity.
        var again = SelfIdentity.TryLoadOrCreate(NewStore(), _dataDir, diag: null);
        Assert.Equal((identity.NodeKeyHex, identity.ClientId, identity.Name), (again!.NodeKeyHex, again.ClientId, again.Name));
        Assert.Equal(2, NewStore().GetClients("default").Count); // one self-record total across restarts too

        var entry = store.FindByNodeId("default", identity.NodeIdHex);
        Assert.NotNull(entry);
        Assert.Equal(identity.ClientId, entry!.ClientId);
    }

    [Fact]
    public void Diag_Output_Contains_No_Private_Key_Material()
    {
        // Capture diag across every flow: fresh create (with collision), reuse-after-restart. The private node key and the network
        // PSK must never appear in any line, raw or uppercased.
        var store = NewStore();
        store.CreateClient("default", "idnet-server", stealth: false, serverHost: "vps.example.com");

        var lines = new List<string>();
        Action<string> diag = m => lines.Add(m);
        var identity = SelfIdentity.TryLoadOrCreate(store, _dataDir, diag);
        Assert.NotNull(identity);
        SelfIdentity.TryLoadOrCreate(NewStore(), _dataDir, diag); // reuse path too

        Assert.NotEmpty(lines);
        foreach (var line in lines)
        {
            Assert.False(line.Contains(identity!.NodeKeyHex, StringComparison.OrdinalIgnoreCase), $"diag leaked the node key: {line}");
            Assert.False(line.Contains(PskDefault.ToHex(), StringComparison.OrdinalIgnoreCase), $"diag leaked the network PSK: {line}");
        }
    }

    [Fact]
    public void Corrupt_Key_File_Reports_And_Is_Left_Untouched()
    {
        var path = Path.Combine(_dataDir, "server-node.json");
        File.WriteAllText(path, "{ not json"); // torn/corrupt credential file: refuse rather than overwrite (recreating would orphan the device record)

        var lines = new List<string>();
        var identity = SelfIdentity.TryLoadOrCreate(NewStore(), _dataDir, m => lines.Add(m));

        Assert.Null(identity);
        Assert.Contains(lines, l => l.Contains("could not be read"));
        Assert.Equal("{ not json", File.ReadAllText(path)); // untouched — no silent overwrite of credential material
    }
}
