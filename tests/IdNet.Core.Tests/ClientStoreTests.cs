using Xunit;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;

namespace IdNet.Tests;

/// <summary>ClientStore (plan SPLIT T1, revised): clients.json persistence, node-keypair allocation on "Add device",
/// name uniqueness, revocation, and the server-only read (FindByNodeId) the registration path builds on. There is NO
/// per-client secret — a client's identity is its node key, proven by the session handshake against the server's
/// public key (stamped into the config). File-backed cases use a temp file; the store is the single writer of it.</summary>
public class ClientStoreTests
{
    private static readonly KeyPair ServerKey = KeyPair.Generate(); // the server static key (production: server-key.json)

    private static string TempPath() => Path.Combine(TestTempDir.Create("clients"), $"idnet-clients-{Guid.NewGuid():N}.json");

    private static ClientStore NewStore(string? path, int tcpPort = 7443, int udpPort = 7443) => new(path, ServerKey.Public, tcpPort, udpPort);

    private static ClientConfig CreateIn(ClientStore store, string name = "phone") =>
        store.CreateClient(name, serverHost: "vps.example.com");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CreateClient_Generates_NodeKey_Stamped_With_Server_Key_And_Parsable_Config()
    {
        var store = NewStore(null);
        var cfg = CreateIn(store);

        Assert.Equal(("vps.example.com", NetworkInfo.DefaultNetworkId, "phone"), (cfg.Server, cfg.Network, cfg.Name));
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^c-[0-9a-f]{6}$"), cfg.ClientId);
        Assert.NotNull(cfg.NodeKeyHex);
        var key = Convert.FromHexString(cfg.NodeKeyHex);
        Assert.Equal(32, key.Length);
        Assert.Equal(ServerKey.Public.ToHex(), cfg.ServerPubHex); // the handshake target, not a shared network secret
        Assert.DoesNotContain("pskHex", cfg.ToJson()); // per-client keys (#17): a minted config carries no network-wide secret

        // The config round-trips through the client-side parser (this is what `up --config` and Android import do),
        // and the identity it implies matches the stored record: the session handshake proves exactly this
        // keypair, so a mismatch here means the client would be refused at registration.
        var reparsed = ClientConfig.Parse(cfg.ToJson());
        Assert.Equal(cfg.NodeKeyHex, reparsed.NodeKeyHex);
        var kp = KeyPair.FromPrivate(key);
        var record = store.FindByNodeId(Identity.Display(kp.Id));
        Assert.NotNull(record);
        Assert.Equal(kp.Public.ToHex(), record!.PubKeyHex);
        Assert.Equal(cfg.ClientId, record.ClientId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Minted_Configs_Carry_The_Server_Public_Key_And_PubKey_Lookup_Finds_The_Record()
    {
        // Plan per-client-keys #17: every minted config names the server's static public key (the client's session
        // handshake target), and the admission path finds the record by the static key the handshake authenticated.
        var store = NewStore(null);
        var a = CreateIn(store, "phone");
        var b = CreateIn(store, "laptop");
        Assert.Equal(ServerKey.Public.ToHex(), a.ServerPubHex);
        Assert.Equal(ServerKey.Public.ToHex(), b.ServerPubHex); // one server key for every client — only the node key is per-client
        Assert.Equal(a.ServerPubHex, ClientConfig.Parse(a.ToJson()).ServerPubHex); // survives the client-side parser

        var kpA = KeyPair.FromPrivate(Convert.FromHexString(a.NodeKeyHex));
        var byPub = store.FindByPubKey(kpA.Public);
        Assert.NotNull(byPub);
        Assert.Equal(a.ClientId, byPub!.ClientId);
        Assert.Equal(store.FindByNodeId(Identity.Display(kpA.Id)), byPub); // same record as the node-id lookup
        Assert.Null(store.FindByPubKey(KeyPair.Generate().Public)); // an unknown key has no record

        Assert.True(store.RevokeClient(a.ClientId));
        Assert.True(store.FindByPubKey(kpA.Public)!.Revoked); // a revoked record is still found — admission refuses it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Constructor_Rejects_A_Server_Public_Key_That_Is_Not_32_Bytes()
        => Assert.Throws<ArgumentException>(() => new ClientStore(null, new byte[31]));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Minted_Config_Carries_No_Stealth_Field()
    {
        // Sealing is unconditional on every client, so the config has no stealth switch to mint.
        var cfg = CreateIn(NewStore(null));
        Assert.DoesNotContain("stealth", cfg.ToJson());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void EnsureClient_Registers_Existing_Keypair_Idempotently()
    {
        // An existing keypair not minted through CreateClient (e.g. generated elsewhere and persisted) is registered
        // by EnsureClient like any per-client device, idempotently across restarts.
        var store = NewStore(null);
        var kp = KeyPair.Generate();
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();

        var first = store.EnsureClient("exit-node", nodeId, pub);
        Assert.Equal(("exit-node", nodeId, pub), (first.Name, first.NodeIdHex, first.PubKeyHex));
        Assert.False(first.Revoked);
        Assert.Matches(new System.Text.RegularExpressions.Regex(@"^c-[0-9a-f]{6}$"), first.ClientId);

        // Idempotent: the same node id returns the SAME record (a restart re-runs EnsureClient with the same key).
        var again = store.EnsureClient("exit-node", nodeId, pub);
        Assert.Equal(first.ClientId, again.ClientId);
        Assert.Single(store.GetClients());

        // The record is usable for registration lookups exactly like a minted one.
        var found = store.FindByNodeId(nodeId);
        Assert.Equal(first.ClientId, found!.ClientId);

        // A different keypair under the same ACTIVE name is refused (name uniqueness, like CreateClient); under a
        // free name it creates a new record.
        var other = KeyPair.Generate();
        Assert.Throws<ArgumentException>(() => store.EnsureClient("exit-node", Identity.Display(other.Id), other.Public.ToHex()));
        var otherRec = store.EnsureClient("gw-2", Identity.Display(other.Id), other.Public.ToHex());
        Assert.NotEqual(first.ClientId, otherRec.ClientId);
        Assert.Equal(2, store.GetClients().Count);

        // Bad node id and unsafe names fail.
        Assert.ThrowsAny<Exception>(() => store.EnsureClient("x", "aa", pub)); // not 16 bytes
        Assert.Throws<ArgumentException>(() => store.EnsureClient("Bad Name", nodeId, pub));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CreateClient_Rejects_Duplicate_Active_Name_But_Allows_Reuse_After_Revoke()
    {
        var store = NewStore(null);
        var original = CreateIn(store, name: "office-phone");
        Assert.Throws<ArgumentException>(() => CreateIn(store, name: "Office-Phone")); // case-insensitive duplicate
        Assert.Throws<ArgumentException>(() => CreateIn(store, name: "bad name")); // not a DNS-safe label
        Assert.Throws<ArgumentException>(() => store.CreateClient("ok", " ")); // serverHost required

        Assert.True(store.RevokeClient(original.ClientId!));
        var cfg = CreateIn(store, name: "office-phone"); // a revoked holder's name may be reused
        Assert.NotEqual(original.ClientId, cfg.ClientId);
        Assert.True(store.RevokeClient(cfg.ClientId!));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void GetClients_Returns_Records_Without_Secrets_In_Creation_Order()
    {
        var store = NewStore(null);
        var first = CreateIn(store, name: "first");
        var second = CreateIn(store, name: "second");

        var list = store.GetClients();
        Assert.Equal(2, list.Count);
        Assert.Equal((first.ClientId, "first"), (list[0].ClientId, list[0].Name));
        Assert.Equal(second.ClientId, list[1].ClientId);
        Assert.All(list, r => Assert.False(r.Revoked));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Revoke_Is_Idempotent_And_Fires_Once()
    {
        var store = NewStore(null);
        var cfg = CreateIn(store);
        var events = new List<ClientRevokedEvent>();
        store.ClientRevoked += e => events.Add(e);

        Assert.True(store.RevokeClient(cfg.ClientId!));
        Assert.True(store.RevokeClient(cfg.ClientId!)); // idempotent
        Assert.False(store.RevokeClient("c-deadbeef")); // unknown

        var e = Assert.Single(events);
        Assert.Equal(cfg.ClientId, e.ClientId);
        Assert.Equal(FindNodeId(store, cfg.ClientId!), e.NodeIdHex);

        Assert.All(store.GetClients(), r => Assert.True(r.Revoked));
    }

    private static string FindNodeId(ClientStore store, string clientId) =>
        Assert.Single(store.GetClients(), r => r.ClientId == clientId).NodeIdHex;

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Persistence_Survives_Reload()
    {
        var path = TempPath();
        try
        {
            var cfg = NewStore(path, tcpPort: 7500, udpPort: 7501).CreateClient("phone", "vps.example.com");
            Assert.True(File.Exists(path));

            var reloaded = NewStore(path);
            var record = Assert.Single(reloaded.GetClients());
            var entry = reloaded.FindByNodeId(record.NodeIdHex);
            Assert.NotNull(entry);
            Assert.Equal(cfg.ClientId, entry!.ClientId); // the record survived the round trip — the client can still register
            Assert.Equal(PubKeyOf(cfg.NodeKeyHex), entry.PubKeyHex);

            reloaded.RevokeClient(cfg.ClientId!);
            var afterRevoke = NewStore(path);
            Assert.All(afterRevoke.GetClients(), r => Assert.True(r.Revoked));
        }
        finally { File.Delete(path); }
    }

    private static string PubKeyOf(string nodeKeyHex) => KeyPair.FromPrivate(Convert.FromHexString(nodeKeyHex)).Public.ToHex();

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Persisted_File_Matches_Spec_Flat_Format_No_Per_Client_Secret()
    {
        var path = TempPath();
        try
        {
            var cfg = NewStore(path).CreateClient("phone", "vps.example.com");
            var raw = File.ReadAllText(path);

            // The file is the spec's flat shape: no computed/nested "entry" object, and NO secret beyond the
            // public key (the private node key leaves the server once, inside the config). Rows carry no network
            // field anymore — the server hosts exactly one network.
            Assert.DoesNotContain("\"entry\"", raw);
            Assert.DoesNotContain("\"pskHex\"", raw);
            Assert.DoesNotContain("\"network\"", raw);
            foreach (var field in new[] { "\"clientId\"", "\"name\"", "\"nodeIdHex\"", "\"pubKeyHex\"", "\"createdAtUtc\"", "\"revoked\"" })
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Old_File_With_Network_Fields_Loads_And_Works()
    {
        // An old clients.json rows carry a "network" field — tolerated on load (the field is dropped on the next
        // rewrite), never a crash.
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"clients":[{"clientId":"c-000001","name":"old","network":"default","nodeIdHex":"00000000000000000000000000000001","pubKeyHex":"0000000000000000000000000000000000000000000000000000000000000001","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            var store = NewStore(path);
            var entry = store.FindByNodeId("00000000000000000000000000000001");
            Assert.NotNull(entry);
            Assert.Equal("old", entry!.Name);
            Assert.Null(entry.AssignedIp);

            // The store keeps working over the loaded rows: mint + revoke persist cleanly.
            var cfg = store.CreateClient("new", "vps.example.com");
            Assert.True(store.RevokeClient(cfg.ClientId!));
            Assert.Equal(2, store.GetClients().Count);

            var reloaded = NewStore(path);
            Assert.Equal(2, reloaded.GetClients().Count);
            Assert.DoesNotContain("\"network\"", File.ReadAllText(path)); // the next rewrite dropped the old field
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ctor_Rejects_Corrupt_Or_Garbage_Files()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<Exception>(() => NewStore(path));

            File.WriteAllText(path, """{"clients":[{"clientId":"c-000000","name":"a","nodeIdHex":"aa","pubKeyHex":"00","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false},{"clientId":"c-000000","name":"b","nodeIdHex":"bb","pubKeyHex":"00","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            Assert.ThrowsAny<Exception>(() => NewStore(path)); // duplicate client id

            File.WriteAllText(path, """{"clients":[{"clientId":"c-000000","name":"Bad Name","nodeIdHex":"aa","pubKeyHex":"00","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            Assert.ThrowsAny<Exception>(() => NewStore(path)); // unsafe label

            File.WriteAllText(path, """{"clients":[{"clientId":"c-000000","name":"a","nodeIdHex":"aa","pubKeyHex":"zz","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            Assert.ThrowsAny<Exception>(() => NewStore(path)); // garbage pubkey hex
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SetAssignedIp_Persists_And_Survives_Reload()
    {
        var path = TempPath();
        try
        {
            var store = NewStore(path);
            var cfg = CreateIn(store);
            var entry = store.FindByNodeId(Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id))!;
            Assert.Null(entry.AssignedIp);

            store.SetAssignedIp(entry.NodeIdHex, "100.64.0.5");
            var updated = store.FindByNodeId(entry.NodeIdHex)!;
            Assert.Equal("100.64.0.5", updated.AssignedIp);

            var reloaded = NewStore(path);
            var afterReload = reloaded.FindByNodeId(entry.NodeIdHex)!;
            Assert.Equal("100.64.0.5", afterReload.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SetAssignedIp_Skips_The_Write_When_The_Address_Is_Unchanged()
    {
        // #432: a reconnect reuses the address its record already holds — rewriting clients.json for it would put
        // disk latency on the registration path, so the write happens only when the address actually changed.
        var path = TempPath();
        try
        {
            var store = NewStore(path);
            var cfg = CreateIn(store);
            var entry = store.FindByNodeId(Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id))!;
            var writes = store.PersistCount; // the record itself was written once by CreateClient

            store.SetAssignedIp(entry.NodeIdHex, "100.64.0.7");
            Assert.Equal(writes + 1, store.PersistCount); // a changed address is written
            Assert.Equal("100.64.0.7", store.FindByNodeId(entry.NodeIdHex)!.AssignedIp);

            store.SetAssignedIp(entry.NodeIdHex, "100.64.0.7");
            Assert.Equal(writes + 1, store.PersistCount); // the same address again: nothing written
            Assert.Equal("100.64.0.7", store.FindByNodeId(entry.NodeIdHex)!.AssignedIp); // and the value stays

            store.SetAssignedIp(entry.NodeIdHex, "100.64.0.8");
            Assert.Equal(writes + 2, store.PersistCount); // a different address is written again
            Assert.Equal("100.64.0.8", store.FindByNodeId(entry.NodeIdHex)!.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rotate_Of_A_Joined_Record_Keeps_Metadata_And_Assigned_Ip_And_Fires_Once()
    {
        // #197: a joined identity may be rotated on purpose (the admin confirmed the replacement). The record keeps what
        // makes it the same device — clientId, name, created date, overlay IP — and swaps only the keypair, so the old
        // config can never register again while the new one lands on the same address.
        var path = TempPath();
        try
        {
            var store = NewStore(path);
            var cfg = CreateIn(store);
            var clientId = cfg.ClientId!;
            var oldNodeId = FindNodeId(store, clientId);
            var oldPub = store.FindByNodeId(oldNodeId)!.PubKeyHex;
            var createdAt = store.GetClients().Single(r => r.ClientId == clientId).CreatedAtUtc;
            store.SetAssignedIp(oldNodeId, "100.64.0.7"); // a real registration persisted this — the durable joined proof

            var events = new List<ClientIdentityRotatedEvent>();
            store.ClientIdentityRotated += e => events.Add(e);

            var rotated = store.RotateClientIdentity(clientId, "vps.example.com");

            var record = store.GetClients().Single(r => r.ClientId == clientId);
            var e = Assert.Single(events);
            Assert.Equal((clientId, oldNodeId), (e.ClientId, e.OldNodeIdHex));
            Assert.Equal(record.NodeIdHex, e.NewNodeIdHex);
            Assert.NotEqual(oldNodeId, record.NodeIdHex);
            Assert.Equal((cfg.ClientId, "phone", createdAt), (rotated.ClientId, rotated.Name, record.CreatedAtUtc));
            Assert.True(record.EverConnected);
            Assert.Null(store.FindByNodeId(oldNodeId)); // the old identity no longer resolves → its next handshake is refused
            var entry = store.FindByNodeId(record.NodeIdHex)!;
            Assert.Equal("100.64.0.7", entry.AssignedIp); // the rotated identity keeps the device's overlay IP
            Assert.NotEqual(oldPub, entry.PubKeyHex);
            Assert.Equal(record.NodeIdHex, Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(rotated.NodeKeyHex!)).Id));

            var reloaded = NewStore(path); // persisted before the event fired — a stale key must never come back
            Assert.Null(reloaded.FindByNodeId(oldNodeId));
            Assert.Equal("100.64.0.7", reloaded.FindByNodeId(record.NodeIdHex)!.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rotate_Refuses_A_Revoked_Record_And_Fires_No_Event()
    {
        var store = NewStore(null);
        var cfg = CreateIn(store);
        store.RevokeClient(cfg.ClientId!);

        var events = new List<ClientIdentityRotatedEvent>();
        store.ClientIdentityRotated += e => events.Add(e);

        var ex = Assert.Throws<InvalidOperationException>(() => store.RotateClientIdentity(cfg.ClientId!, "vps.example.com"));
        Assert.Contains("revoked", ex.Message);
        Assert.Empty(events);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void GetClients_Reports_EverConnected_From_The_Persisted_Assigned_Ip()
    {
        var store = NewStore(null);
        var cfg = CreateIn(store);
        Assert.False(store.GetClients().Single().EverConnected); // added but never joined

        store.SetAssignedIp(FindNodeId(store, cfg.ClientId!), "100.64.0.9");
        Assert.True(store.GetClients().Single().EverConnected); // a registration persisted its address
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Revoke_Clears_AssignedIp()
    {
        var path = TempPath();
        try
        {
            var store = NewStore(path);
            var cfg = CreateIn(store);
            var entry = store.FindByNodeId(Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)).Id))!;
            store.SetAssignedIp(entry.NodeIdHex, "100.64.0.10");
            Assert.Equal("100.64.0.10", store.FindByNodeId(entry.NodeIdHex)!.AssignedIp);

            store.RevokeClient(cfg.ClientId!);
            var revoked = store.FindByNodeId(entry.NodeIdHex)!;
            Assert.Null(revoked.AssignedIp);

            var reloaded = NewStore(path);
            Assert.Null(reloaded.FindByNodeId(entry.NodeIdHex)!.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void GetAssignedIps_Returns_Non_Revoked_Only()
    {
        var store = NewStore(null);
        var c1 = CreateIn(store, name: "a");
        var c2 = CreateIn(store, name: "b");
        var e1 = store.FindByNodeId(Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(c1.NodeKeyHex)).Id))!;
        var e2 = store.FindByNodeId(Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(c2.NodeKeyHex)).Id))!;
        store.SetAssignedIp(e1.NodeIdHex, "100.64.0.1");
        store.SetAssignedIp(e2.NodeIdHex, "100.64.0.2");

        var ips = store.GetAssignedIps();
        Assert.Equal(2, ips.Count);

        store.RevokeClient(c1.ClientId!);
        ips = store.GetAssignedIps();
        Assert.Single(ips);
        Assert.Equal(e2.NodeIdHex, ips[0].NodeIdHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Old_Format_File_Without_AssignedIp_Loads()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"clients":[{"clientId":"c-000001","name":"old","network":"default","nodeIdHex":"00000000000000000000000000000001","pubKeyHex":"0000000000000000000000000000000000000000000000000000000000000001","createdAtUtc":"2026-01-01T00:00:00Z","revoked":false}]}""");
            var store = NewStore(path);
            var entry = store.FindByNodeId("00000000000000000000000000000001");
            Assert.NotNull(entry);
            Assert.Null(entry!.AssignedIp);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void OverlaySubnet_OffsetOf_Validates_Bounds()
    {
        var subnet = OverlaySubnet.Parse("100.64.0.0/16");
        Assert.Equal(1u, subnet.OffsetOf("100.64.0.1"));
        Assert.Equal(256u, subnet.OffsetOf("100.64.1.0"));
        Assert.Null(subnet.OffsetOf("100.64.0.0")); // network address
        Assert.Null(subnet.OffsetOf("192.168.1.1")); // outside subnet
        Assert.Null(subnet.OffsetOf("not-an-ip"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rename_Persists_Survives_Reload_And_Frees_The_Old_Name()
    {
        // The rename use case (plan #83): an admin renames a device and the record comes back renamed after a server
        // restart (reload of the same clients.json) with its identity intact — metadata-only, the client can still register.
        var path = TempPath();
        try
        {
            var store = NewStore(path);
            IClientAdmin admin = store;
            var cfg = admin.CreateClient("phone", "vps.example.com");
            var nodeIdBefore = Assert.Single(store.GetClients(), r => r.ClientId == cfg.ClientId).NodeIdHex;

            admin.RenameClient(cfg.ClientId!, "phone"); // the name it already holds: a no-op success, never a self-collision
            admin.RenameClient(cfg.ClientId!, "nanas-phone");
            Assert.Equal("nanas-phone", Assert.Single(store.GetClients(), r => r.ClientId == cfg.ClientId).Name);

            var reloaded = NewStore(path); // the restart AC: same file, fresh store
            var record = Assert.Single(reloaded.GetClients());
            Assert.Equal("nanas-phone", record.Name);
            Assert.Equal(nodeIdBefore, record.NodeIdHex); // the rename never touched the identity
            Assert.NotNull(reloaded.FindByNodeId(record.NodeIdHex)); // the registration lookup still finds the client

            // The old name is free again: an active client's rename releases it for reuse by "Add device".
            var fresh = store.CreateClient("phone", "vps.example.com");
            Assert.NotEqual(cfg.ClientId, fresh.ClientId);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rename_Refuses_Duplicate_Active_Name_Unknown_Id_And_Revoked_Record()
    {
        var store = NewStore(null);
        IClientAdmin admin = store;
        var a = CreateIn(store, "alpha");
        CreateIn(store, "beta");
        var b = Assert.Single(store.GetClients(), r => r.Name == "beta");

        Assert.Throws<ArgumentException>(() => admin.RenameClient(b.ClientId, "alpha")); // a name an ACTIVE client already holds
        Assert.Throws<ArgumentException>(() => admin.RenameClient(b.ClientId, "bad name")); // not a DNS-safe label
        Assert.Throws<ArgumentException>(() => admin.RenameClient(b.ClientId, "")); // missing name
        Assert.Throws<KeyNotFoundException>(() => admin.RenameClient("c-deadbeef", "free-name")); // unknown id
        Assert.Equal("beta", Assert.Single(store.GetClients(), r => r.ClientId == b.ClientId).Name); // refusals changed nothing

        admin.RevokeClient(a.ClientId!);
        Assert.Throws<InvalidOperationException>(() => admin.RenameClient(a.ClientId!, "zombie")); // revoked rows are audit-only
        admin.RenameClient(b.ClientId, "alpha"); // a revoked holder's name may be reused — and the identity survives the rename
        Assert.Equal(b.NodeIdHex, Assert.Single(store.GetClients(), r => r.ClientId == b.ClientId).NodeIdHex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Saved_File_Is_Born_0600_And_Republish_Keeps_It()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        var path = TempPath();
        try
        {
            var store = NewStore(path);
            CreateIn(store, "phone"); // first write lands on disk
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path)); // #211: born 0600, not the umask's 0644
            CreateIn(store, "laptop"); // tmp+move republish must not re-expose the file at umask mode
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        finally { File.Delete(path); }
    }
}
