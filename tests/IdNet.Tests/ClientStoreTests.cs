using Xunit;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;

namespace IdNet.Tests;

/// <summary>ClientStore (plan SPLIT T1, revised): clients.json persistence, node-keypair allocation on "Add device",
/// name uniqueness, revocation, and the server-only read (FindByNodeId) the registration path builds on. There is NO
/// per-client secret — a client's identity is its node key and its authorization is the shared network PSK (stamped
/// into the config). File-backed cases use a temp file; the store is the single writer of it.</summary>
public class ClientStoreTests
{
    private static readonly byte[] PskDefault = Convert.FromHexString(new string('1', 64)); // 32 bytes
    private static readonly byte[] PskWork = Convert.FromHexString(new string('2', 64)); // 32 bytes

    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"idnet-clients-{Guid.NewGuid():N}.json");

    // networkId -> the shared network PSK (the store stamps it into every generated config as pskHex).
    private static ClientStore NewStore(string? path, int tcpPort = 7443, int udpPort = 7443) =>
        new(path, tcpPort, udpPort, id => id switch
        {
            "default" => PskDefault,
            "work" => PskWork,
            _ => throw new KeyNotFoundException(id),
        });

    private static ClientConfig CreateIn(ClientStore store, string network = "default", string name = "phone") =>
        store.CreateClient(network, name, stealth: false, serverHost: "vps.example.com");

    [Fact]
    public void CreateClient_Generates_NodeKey_Stamped_With_Network_Psk_And_Parsable_Config()
    {
        var store = NewStore(null);
        var cfg = CreateIn(store);

        Assert.Equal(("vps.example.com", "default", "phone"), (cfg.Server, cfg.Network, cfg.Name));
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^c-[0-9a-f]{6}$"), cfg.ClientId);
        Assert.NotNull(cfg.NodeKeyHex);
        var key = Convert.FromHexString(cfg.NodeKeyHex);
        Assert.Equal(32, key.Length);
        Assert.Equal(PskDefault.ToHex(), cfg.PskHex); // the config carries the NETWORK's PSK, not a per-client one

        // The config round-trips through the client-side parser (this is what `up --config` and Android import do),
        // and the identity it implies matches the stored record: the server will verify the MAC against exactly this
        // keypair, so a mismatch here means the client would be refused at registration.
        var reparsed = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal(cfg.NodeKeyHex, reparsed.NodeKeyHex);
        var kp = KeyPair.FromPrivate(key);
        var record = store.FindByNodeId("default", Identity.Display(kp.Id));
        Assert.NotNull(record);
        Assert.Equal(kp.Public.ToHex(), record!.PubKeyHex);
        Assert.Equal(cfg.ClientId, record.ClientId);
    }

    [Fact]
    public void CreateClient_Throws_KeyNotFound_For_Unknown_Network()
    {
        var store = NewStore(null);
        Assert.Throws<KeyNotFoundException>(() => CreateIn(store, network: "nope"));
    }

    [Fact]
    public void EnsureClient_Registers_Existing_Keypair_Idempotently()
    {
        // An existing keypair not minted through CreateClient (e.g. generated elsewhere and persisted) is registered
        // by EnsureClient like any per-client device, idempotently across restarts.
        var store = NewStore(null);
        var kp = KeyPair.Generate();
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();

        var first = store.EnsureClient("default", "exit-node", nodeId, pub);
        Assert.Equal(("exit-node", "default"), (first.Name, first.NetworkId));
        Assert.Equal(nodeId, first.NodeIdHex);
        Assert.Equal(pub, first.PubKeyHex);
        Assert.False(first.Revoked);
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^c-[0-9a-f]{6}$"), first.ClientId);

        // Idempotent: the same node id returns the SAME record (a restart re-runs EnsureClient with the same key).
        var again = store.EnsureClient("default", "exit-node", nodeId, pub);
        Assert.Equal(first.ClientId, again.ClientId);
        Assert.Single(store.GetClients("default"));

        // The record is usable for registration lookups exactly like a minted one.
        var found = store.FindByNodeId("default", nodeId);
        Assert.Equal(first.ClientId, found!.ClientId);

        // A different keypair under the same ACTIVE name is refused (name uniqueness, like CreateClient); under a
        // free name it creates a new record.
        var other = KeyPair.Generate();
        Assert.Throws<ArgumentException>(() => store.EnsureClient("default", "exit-node", Identity.Display(other.Id), other.Public.ToHex()));
        var otherRec = store.EnsureClient("default", "gw-2", Identity.Display(other.Id), other.Public.ToHex());
        Assert.NotEqual(first.ClientId, otherRec.ClientId);
        Assert.Equal(2, store.GetClients("default").Count);

        // Unknown network, bad node id, and unsafe names fail.
        Assert.Throws<KeyNotFoundException>(() => store.EnsureClient("nope", "x", nodeId, pub));
        Assert.ThrowsAny<Exception>(() => store.EnsureClient("default", "exit-node", "aa", pub)); // not 16 bytes
        Assert.Throws<ArgumentException>(() => store.EnsureClient("default", "Bad Name", nodeId, pub));
    }

    [Fact]
    public void CreateClient_Rejects_Duplicate_Active_Name_But_Allows_Reuse_After_Revoke()
    {
        var store = NewStore(null);
        var original = CreateIn(store, name: "office-phone");
        Assert.Throws<ArgumentException>(() => CreateIn(store, name: "Office-Phone")); // case-insensitive duplicate
        Assert.Throws<ArgumentException>(() => CreateIn(store, name: "bad name")); // not a DNS-safe label
        Assert.Throws<ArgumentException>(() => store.CreateClient("default", "ok", false, " ")); // serverHost required

        Assert.True(store.RevokeClient("default", original.ClientId!));
        var cfg = CreateIn(store, name: "office-phone"); // a revoked holder's name may be reused
        Assert.NotEqual(original.ClientId, cfg.ClientId);
        Assert.True(store.RevokeClient("default", cfg.ClientId!));
    }

    [Fact]
    public void GetClients_Returns_Records_Without_Secrets_In_Creation_Order()
    {
        var store = NewStore(null);
        var first = CreateIn(store, name: "first");
        var second = CreateIn(store, name: "second");
        store.CreateClient("work", "other-net", false, "h"); // different network — not in this list

        var list = store.GetClients("default");
        Assert.Equal(2, list.Count);
        Assert.Equal((first.ClientId, "first", "default"), (list[0].ClientId, list[0].Name, list[0].NetworkId));
        Assert.Equal(second.ClientId, list[1].ClientId);
        Assert.All(list, r => Assert.False(r.Revoked));
        Assert.Empty(store.GetClients("nope")); // unknown network: empty, not throwing (the web maps 404 via FindNetwork)
    }

    [Fact]
    public void Revoke_Is_Idempotent_And_Fires_Once()
    {
        var store = NewStore(null);
        var cfg = CreateIn(store);
        var events = new List<ClientRevokedEvent>();
        store.ClientRevoked += e => events.Add(e);

        Assert.True(store.RevokeClient("default", cfg.ClientId!));
        Assert.True(store.RevokeClient("default", cfg.ClientId!)); // idempotent
        Assert.False(store.RevokeClient("default", "c-deadbeef")); // unknown
        Assert.False(store.RevokeClient("work", cfg.ClientId!)); // right client, wrong network

        var e = Assert.Single(events);
        Assert.Equal((cfg.ClientId, "default"), (e.ClientId, e.NetworkId));

        Assert.All(store.GetClients("default"), r => Assert.True(r.Revoked));
    }

    [Fact]
    public void Persistence_Survives_Reload()
    {
        var path = TempPath();
        try
        {
            var cfg = NewStore(path, tcpPort: 7500, udpPort: 7501).CreateClient("default", "phone", stealth: true, "vps.example.com");
            Assert.True(File.Exists(path));

            var reloaded = NewStore(path);
            var record = Assert.Single(reloaded.GetClients("default"));
            var entry = reloaded.FindByNodeId("default", record.NodeIdHex);
            Assert.NotNull(entry);
            Assert.Equal(cfg.ClientId, entry!.ClientId); // the record survived the round trip — the client can still register
            Assert.Equal(PubKeyOf(cfg.NodeKeyHex), entry.PubKeyHex);

            reloaded.RevokeClient("default", cfg.ClientId!);
            var afterRevoke = NewStore(path);
            Assert.All(afterRevoke.GetClients("default"), r => Assert.True(r.Revoked));
        }
        finally { File.Delete(path); }
    }

    private static string PubKeyOf(string nodeKeyHex) => KeyPair.FromPrivate(Convert.FromHexString(nodeKeyHex)).Public.ToHex();

    [Fact]
    public void Persisted_File_Matches_Spec_Flat_Format_No_Per_Client_Secret()
    {
        var path = TempPath();
        try
        {
            var cfg = NewStore(path).CreateClient("default", "phone", stealth: false, "vps.example.com");
            var raw = File.ReadAllText(path);

            // The file is the spec's flat shape: no computed/nested "entry" object, and NO per-client PSK (the
            // network PSK is shared and lives in networks.json, so it is not repeated here).
            Assert.DoesNotContain("\"entry\"", raw);
            Assert.DoesNotContain("\"pskHex\"", raw);
            foreach (var field in new[] { "\"clientId\"", "\"name\"", "\"network\"", "\"nodeIdHex\"", "\"pubKeyHex\"", "\"createdAtUtc\"", "\"revoked\"" })
            {
                Assert.Contains(field, raw);
            }

            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var row = doc.RootElement.GetProperty("clients")[0];
            Assert.Equal(cfg.ClientId, row.GetProperty("clientId").GetString());
            Assert.False(row.GetProperty("revoked").GetBoolean());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ctor_Rejects_Corrupt_Or_Garbage_Files()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<Exception>(() => NewStore(path));

            File.WriteAllText(path, """{"clients":[{"clientId":"c-000000","name":"a","network":"default","nodeIdHex":"aa","pubKeyHex":"00","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false},{"clientId":"c-000000","name":"b","network":"default","nodeIdHex":"bb","pubKeyHex":"00","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            Assert.ThrowsAny<Exception>(() => NewStore(path)); // duplicate client id

            File.WriteAllText(path, """{"clients":[{"clientId":"c-000000","name":"Bad Name","network":"default","nodeIdHex":"aa","pubKeyHex":"00","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            Assert.ThrowsAny<Exception>(() => NewStore(path)); // unsafe label

            File.WriteAllText(path, """{"clients":[{"clientId":"c-000000","name":"a","network":"default","nodeIdHex":"aa","pubKeyHex":"zz","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            Assert.ThrowsAny<Exception>(() => NewStore(path)); // garbage pubkey hex
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SetAssignedIp_Persists_And_Survives_Reload()
    {
        var path = TempPath();
        try
        {
            var store = NewStore(path);
            var cfg = CreateIn(store);
            var entry = store.FindByNodeId("default", Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id))!;
            Assert.Null(entry.AssignedIp);

            store.SetAssignedIp("default", entry.NodeIdHex, "100.64.0.5");
            var updated = store.FindByNodeId("default", entry.NodeIdHex)!;
            Assert.Equal("100.64.0.5", updated.AssignedIp);

            var reloaded = NewStore(path);
            var afterReload = reloaded.FindByNodeId("default", entry.NodeIdHex)!;
            Assert.Equal("100.64.0.5", afterReload.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Revoke_Clears_AssignedIp()
    {
        var path = TempPath();
        try
        {
            var store = NewStore(path);
            var cfg = CreateIn(store);
            var entry = store.FindByNodeId("default", Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id))!;
            store.SetAssignedIp("default", entry.NodeIdHex, "100.64.0.10");
            Assert.Equal("100.64.0.10", store.FindByNodeId("default", entry.NodeIdHex)!.AssignedIp);

            store.RevokeClient("default", cfg.ClientId!);
            var revoked = store.FindByNodeId("default", entry.NodeIdHex)!;
            Assert.Null(revoked.AssignedIp);

            var reloaded = NewStore(path);
            Assert.Null(reloaded.FindByNodeId("default", entry.NodeIdHex)!.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void GetAssignedIps_Returns_Non_Revoked_Only()
    {
        var store = NewStore(null);
        var c1 = CreateIn(store, name: "a");
        var c2 = CreateIn(store, name: "b");
        var e1 = store.FindByNodeId("default", Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(c1.NodeKeyHex)).Id))!;
        var e2 = store.FindByNodeId("default", Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(c2.NodeKeyHex)).Id))!;
        store.SetAssignedIp("default", e1.NodeIdHex, "100.64.0.1");
        store.SetAssignedIp("default", e2.NodeIdHex, "100.64.0.2");

        var ips = store.GetAssignedIps("default");
        Assert.Equal(2, ips.Count);

        store.RevokeClient("default", c1.ClientId!);
        ips = store.GetAssignedIps("default");
        Assert.Single(ips);
        Assert.Equal(e2.NodeIdHex, ips[0].NodeIdHex);
    }

    [Fact]
    public void Backward_Compat_File_Without_AssignedIp_Loads()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"clients":[{"clientId":"c-000001","name":"old","network":"default","nodeIdHex":"00000000000000000000000000000001","pubKeyHex":"0000000000000000000000000000000000000000000000000000000000000001","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            var store = NewStore(path);
            var entry = store.FindByNodeId("default", "00000000000000000000000000000001");
            Assert.NotNull(entry);
            Assert.Null(entry!.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OverlaySubnet_OffsetOf_Validates_Bounds()
    {
        var subnet = OverlaySubnet.Parse("100.64.0.0/16");
        Assert.Equal(1u, subnet.OffsetOf("100.64.0.1"));
        Assert.Equal(256u, subnet.OffsetOf("100.64.1.0"));
        Assert.Null(subnet.OffsetOf("100.64.0.0")); // network address
        Assert.Null(subnet.OffsetOf("192.168.1.1")); // outside subnet
        Assert.Null(subnet.OffsetOf("not-an-ip"));
    }
}
