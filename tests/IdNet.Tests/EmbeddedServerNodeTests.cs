using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Server;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server's embedded mesh node (plan server-embedded-exit-node step 2.2) against a real CoordinationServer on ephemeral
/// ports, production store shape. Up path: the identity bootstrap (a real device record, 0600 key file) and directory
/// advertisement WITHOUT the gateway role (the node is not the mesh's exit). Degradation: missing tun / refused join / registration
/// timeout land Disabled + reason while coordination keeps serving. Root-free throughout: every case passes the
/// tun-factory override, which is by design also the "no host routing" switch.</summary>
public class EmbeddedServerNodeTests : IDisposable
{
    private static readonly KeyPair ServerKey = KeyPair.Generate(); // the server static key (production: server-key.json) — one per run, so a restart test reuses it like a data dir would

    private readonly string _dataDir;

    public EmbeddedServerNodeTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-servernode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { /* temp dir is ours; best effort */ }
    }

    // The production store wiring minus the files that don't matter here: in-memory networks, clients.json inside the data dir.
    private NetworkStore Networks() => new(null);
    private ClientStore Clients() => new(Path.Combine(_dataDir, "clients.json"), ServerKey.Public);

    /// <summary>A server wired like Program.cs (clientLookup + IP persistence — the restart test leans on the latter), on ephemeral loopback ports.</summary>
    private static CoordinationServer MakeServer(NetworkStore networks, ClientStore clients) => MakeServer(networks, clients, tcpPort: 0, udpPort: 0);

    /// <summary>The same wiring on EXPLICIT ports — the reassignment test rebinds the same ports across server restarts so the node's supervisor reconnect lands on the fresh instance.</summary>
    private static CoordinationServer MakeServer(NetworkStore networks, ClientStore clients, int tcpPort, int udpPort)
    {
        var server = new CoordinationServer(networks.Snapshot(), ServerKey, tcpPort, udpPort, clientLookup: clients.FindByNodeId,
            persistAssignedIp: clients.SetAssignedIp, assignedIps: clients.GetAssignedIps());
        server.Start();
        return server;
    }

    private static ITun FakeTun()
    {
        var (a, _) = LoopbackTun.CreatePair(); // in-memory device — no root, and the override is what skips host net config + NAT entirely
        return a;
    }

    /// <summary>A silent viewer of the directory broadcasts: registered first, then every PeerJoined it hears (Gateway bit
    /// per frame) — the wire-level directory members ride.</summary>
    private static async Task<(RawControlConn Conn, Func<Task<PeerEntry?>> NextPeerJoined)> WatchDirectoryAsync(CoordinationServer server, ClientStore clients, CancellationToken ct, Action<string>? log = null)
    {
        var kp = KeyPair.Generate();
        var rec = clients.EnsureClient("dir-watcher", Identity.Display(kp.Id), kp.Public.ToHex());
        log?.Invoke($"[watcher] {rec.ClientId} registered");
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, kp, ServerKey.Public, NetworkInfo.DefaultNetworkId, "dir-watcher", ct);
        Assert.NotNull(reg);
        Assert.Null(rej);
        var stream = conn.GetStream();

        async Task<PeerEntry?> Next()
        {
            var frame = await ControlFraming.ReadAsync(stream, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            while (frame is PeerLeft) // skip leftovers (none expected — a single-node relay scene)
            {
                frame = await ControlFraming.ReadAsync(stream, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            return (frame as PeerJoined)?.Peer;
        }

        return (conn, Next);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")] // the key-file 0600 assertion below is Unix-only (CA1416 context) — xunit runs this on Linux/macOS runners, where it executes normally
    public async Task Up_Path_Registers_The_Node_Without_The_Gateway_Role()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        var (watcher, nextPeer) = await WatchDirectoryAsync(server, clients, cts.Token, lines.Add);
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (_, m) => lines.Add(m),
            tunFactoryOverride: FakeTun);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        Assert.True(runner.State.Status == ServerNodeStatus.Up, $"server node did not come up (status {runner.State.Status}, reason '{runner.State.Reason}') — diag: {string.Join(" | ", lines)}");
        var ip = runner.State.OverlayIp;
        Assert.NotNull(ip); // Up always carries the assigned IP

        // The directory (management plane): a device named server, online, NOT flagging the gateway role…
        var row = server.GetDevices().FirstOrDefault(d => d.Name == "server" && d.Online);
        Assert.NotNull(row);
        Assert.False(row!.Gateway, "the embedded node must not advertise the gateway role — it is not the mesh's exit");
        Assert.Equal(ip!.ToString(), row.OverlayIp);

        // …and the wire directory (what clients see): a PeerEntry WITHOUT the gateway bit.
        var entry = await nextPeer().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(entry is { Gateway: false }, $"expected a PeerEntry with no gateway flag, got {entry?.ToString() ?? "null"}");

        // Task-01-style bootstrap ran through the wiring: the credential file exists, is 0600, and its key owns the store's record.
        var keyPath = Path.Combine(_dataDir, "server-node-key.json");
        Assert.True(File.Exists(keyPath), "the server-node key file was not created by the launch");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        Assert.Contains(lines, l => l == $"[server-node] server node up at {ip}");
        Assert.DoesNotContain(lines, l => l.Contains("nat on:")); // the NAT step is gone — nothing to set up, nothing to log

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(keyPath));
        var rec = server.GetDevices().Single(d => d.Name == "server").NodeIdHex; // the registered node id…
        Assert.Equal(rec, Identity.Display(KeyPair.FromPrivate( // …derives from the persisted key (the file's nodeKeyHex is the private half)
            Convert.FromHexString(doc.RootElement.GetProperty("nodeKeyHex").GetString()!)).Id));

        watcher.Dispose();
    }

    [Fact]
    public void Key_File_Is_Born_0600_And_A_Planted_Loose_Tmp_Leaves_Nothing_Readable()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix mode bits have no Windows meaning
        }

        var clients = Clients();
        // The #211 finding shape: an attacker/umask plants a readable tmp the writer could be fooled into reusing.
        var plantedTmp = Path.Combine(_dataDir, "server-node-key.json.tmp");
        File.WriteAllText(plantedTmp, "{}");
        File.SetUnixFileMode(plantedTmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead); // 0644

        var identity = ServerNodeIdentity.TryLoadOrCreate(clients, _dataDir, diag: null);

        Assert.NotNull(identity);
        var keyPath = Path.Combine(_dataDir, "server-node-key.json");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath)); // born 0600, no chmod window
        Assert.False(File.Exists(plantedTmp)); // the stale tmp is deleted, not adopted — nothing loose survives the write
    }

    [Fact]
    public async Task Restart_Reuses_The_Persisted_Keypair_Same_Node_Id_Same_Ip()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var networks = Networks();
        var clients = Clients();

        await using var server1 = MakeServer(networks, clients);
        await using var first = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server1.TcpPort, server1.UdpPort,
            tunFactoryOverride: FakeTun);
        await first.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        var nodeId1 = server1.GetDevices().Single(d => d.Name == "server").NodeIdHex;
        var ip1 = first.State.OverlayIp;
        Assert.Equal(ServerNodeStatus.Up, first.State.Status);
        await first.DisposeAsync();

        // Simulated restart: everything re-built over the same data dir (clients.json + server-node-key.json ride it).
        await using var server2 = MakeServer(networks, clients);
        await using var second = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server2.TcpPort, server2.UdpPort,
            tunFactoryOverride: FakeTun);
        await second.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        // EnsureClient re-use: SAME node id (the persisted keypair), same served IP (persisted assignment), exactly one device record.
        Assert.Equal(nodeId1, server2.GetDevices().Single(d => d.Name == "server").NodeIdHex);
        Assert.Equal(ip1, second.State.OverlayIp);
        Assert.Single(clients.GetClients(), r => r.Name == "server"); // one row total — re-registration never double-registers
    }

    [Fact]
    public async Task Leftover_Exit_Node_Key_File_Is_Ignored_And_Left_Untouched()
    {
        // The #189 rename: a deployment upgraded over the old <data>/exit-node-key.json neither reads nor cleans it —
        // the node boots as a fresh `server` identity (had the file still been consulted, its bogus key would have
        // disabled the node). Cleanup is operator work, not startup work.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        var legacy = Path.Combine(_dataDir, "exit-node-key.json");
        const string legacyBytes = """{"nodeKeyHex":"deadbeef","name":"exit-node"}""" + "\n";
        File.WriteAllText(legacy, legacyBytes);

        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (_, m) => lines.Add(m), tunFactoryOverride: FakeTun);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        Assert.True(runner.State.Status == ServerNodeStatus.Up, $"node did not come up (status {runner.State.Status}, reason '{runner.State.Reason}') — diag: {string.Join(" | ", lines)}");
        Assert.Equal(legacyBytes, File.ReadAllText(legacy)); // byte-identical: never read into, never rewritten, never deleted
        Assert.True(File.Exists(Path.Combine(_dataDir, "server-node-key.json"))); // the fresh identity lives in the new file
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "exit-node"); // the legacy identity never registers
        Assert.Contains(server.GetDevices(), d => d.Name == "server" && d.Online);
    }

    [Fact]
    public async Task Collision_On_The_Server_Name_Wins_A_Suffixed_Self_Name_And_Persists_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var networks = Networks();
        var clients = Clients();

        var squatter = KeyPair.Generate(); // an ACTIVE device already holding the name the node asks for
        clients.EnsureClient("server", Identity.Display(squatter.Id), squatter.Public.ToHex());

        await using var server1 = MakeServer(networks, clients);
        var first = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server1.TcpPort, server1.UdpPort,
            tunFactoryOverride: FakeTun);
        await first.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal(ServerNodeStatus.Up, first.State.Status);

        var won = Assert.Single(server1.GetDevices(), d => d.Online && d.Name != "server"); // the squatter stays offline; the node came up under the suffixed self-name
        Assert.Matches("^server-[0-9a-f]{8}$", won.Name);
        await first.DisposeAsync();

        // The WON name is the persisted one — a restart re-registers under it, not a fresh collision roll.
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(_dataDir, "server-node-key.json"))))
        {
            Assert.Equal(won.Name, doc.RootElement.GetProperty("name").GetString());
        }

        await using var server2 = MakeServer(networks, clients);
        await using var second = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server2.TcpPort, server2.UdpPort,
            tunFactoryOverride: FakeTun);
        await second.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal(won.NodeIdHex, server2.GetDevices().Single(d => d.Name == won.Name && d.Online).NodeIdHex);
    }

    [Fact]
    public async Task Missing_Tun_Disables_The_Node_While_The_Server_Keeps_Serving()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        // Simulated missing /dev/net/tun: the factory throws exactly what LinuxTun would throw without root/CAP_NET_ADMIN.
        var leveled = new List<(LogLevel Level, string Message)>();
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (l, m) => { lines.Add(m); leveled.Add((l, m)); }, tunFactoryOverride: () => throw new TunException(2, "open /dev/net/tun failed (need root/CAP_NET_ADMIN?)"));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        Assert.Equal(ServerNodeStatus.Disabled, runner.State.Status);   // degraded state holder …
        Assert.NotNull(runner.State.Reason);                          // … with the reason …
        Assert.Contains(lines, l => l.Contains("[server-node] embedded server node unavailable")); // … and its log line (AC wording)
        Assert.Contains(leveled, e => e.Level == LogLevel.Warn && e.Message.Contains("[server-node] embedded server node unavailable")); // a degradation (coordination keeps running) → Warn
        Assert.Contains(leveled, e => e.Level == LogLevel.Debug && e.Message.StartsWith("[server-node] registered device")); // identity bootstrap = diag channel → Debug (component prefix kept)

        // The failure happened AFTER bootstrap: identity persisted, but no member named server is online.
        Assert.True(File.Exists(Path.Combine(_dataDir, "server-node-key.json")));
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "server" && d.Online);

        // … and the server itself is untouched: a real (admitted) registration still answers on the same fixture.
        var probe = KeyPair.Generate();
        clients.EnsureClient("probe", Identity.Display(probe.Id), probe.Public.ToHex());
        var (probeConn, reg, rej) = await ControlClient.RawRegisterAsync(server, probe, ServerKey.Public, NetworkInfo.DefaultNetworkId, "probe", cts.Token);
        using var probeScope = probeConn;
        Assert.NotNull(reg); // an admitted register — coordination kept serving despite the server node's failure (AC: never fatal)
        Assert.Null(rej);
    }

    [Fact]
    public async Task Refused_Join_Disables_With_The_Server_Reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        // Pre-seed a REVOKED record whose key the runner will load: the server must refuse the handshake (silently — plan per-client-keys).
        var kp = KeyPair.Generate();
        var revoked = clients.EnsureClient("server", Identity.Display(kp.Id), kp.Public.ToHex());
        Assert.True(clients.RevokeClient(revoked.ClientId));
        File.WriteAllText(Path.Combine(_dataDir, "server-node-key.json"),
            $$"""{"nodeKeyHex":"{{kp.Private.ToHex()}}","name":"server"}""" + "\n"); // the exact file shape the runner persists

        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (_, m) => lines.Add(m), tunFactoryOverride: FakeTun,
            registrationTimeout: TimeSpan.FromSeconds(5));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);

        Assert.Equal(ServerNodeStatus.Disabled, runner.State.Status);
        Assert.Equal(MeshNode.HandshakeRefusedMessage, runner.State.Reason); // the REAL server refusal surfaced (not a timeout masquerade) — the server names no reason on the wire any more
        Assert.Contains(lines, l => l.Contains("[server-node] embedded server node unavailable"));
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "server" && d.Online);
    }

    [Fact]
    public async Task No_Overlay_IP_In_Time_Disables_With_The_Timeout_Reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients); // up, but the node below never reaches it

        // A black-hole control port: accepts and holds, never answers a register — the "server did not answer" shape.
        var hole = new TcpListener(IPAddress.Loopback, 0);
        hole.Start();
        var accepted = new List<TcpClient>();
        var acceptLoop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var c = await hole.AcceptTcpClientAsync(cts.Token);
                    lock (accepted) { accepted.Add(c); } // held: nobody answers
                }
            }
            catch (OperationCanceledException) { /* teardown */ }
            catch (ObjectDisposedException) { /* listener stopped first */ }
        });

        try
        {
            var holePort = ((IPEndPoint)hole.LocalEndpoint).Port;
            await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, holePort, server.UdpPort,
                log: (_, m) => lines.Add(m), tunFactoryOverride: FakeTun,
                registrationTimeout: TimeSpan.FromSeconds(2));
            await runner.Startup.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);

            Assert.Equal(ServerNodeStatus.Disabled, runner.State.Status);
            Assert.Contains("no overlay IP within 2 s", runner.State.Reason);
            Assert.Contains(lines, l => l.Contains("[server-node] embedded server node unavailable"));
            await runner.DisposeAsync(); // the hung registration must not block teardown
        }
        finally
        {
            cts.Cancel();
            hole.Stop();
            lock (accepted) { foreach (var c in accepted) { c.Dispose(); } }
        }
    }

    [Fact]
    public async Task Udp_Client_Reaches_The_Server_Node_On_Its_Data_Link_Through_The_Session_Relay()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        // The embedded server node: on the tcp transport — its datagrams ride the loopback data-link (no UDP presence).
        var (tunEx, obsEx) = LoopbackTun.CreatePair();
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            tunFactoryOverride: () => tunEx);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.True(runner.State.Status == ServerNodeStatus.Up);
        var nodeIp = runner.State.OverlayIp!;

        var egress = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsEx.RunAsync((pkt, len, _) => { egress.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, len - 20))); return ValueTask.CompletedTask; }, cts.Token);

        // A UDP full-tunnel member: its datagrams are sealed under ITS session; the server opens them and re-seals them under
        // the node's session onto its data-link, and its replies take the reverse way (plan per-client-keys).
        var (tunC, obsC) = LoopbackTun.CreatePair();
        var cfg = clients.CreateClient("udp-client", serverHost: "127.0.0.1");
        var client = new MeshNode(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)), Convert.FromHexString(cfg.ServerPubHex), tunC,

            new MeshNode.Options(
                ServerControlTcp: new IPEndPoint(IPAddress.Loopback, server.TcpPort),
                ServerUdp: new IPEndPoint(IPAddress.Loopback, server.UdpPort),
                FullTunnel: true, NetworkId: NetworkInfo.DefaultNetworkId, Name: "udp-client"));
        await using var clientRef = client;
        await client.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => client.GetPeers().Any(p => p.OverlayIp == nodeIp.ToString()), cts.Token, 8_000); // the directory with the embedded node's overlay IP is in

        obsC.Write(FakeIpv4(nodeIp, "udp-to-server-node", src: client.OverlayIp)); // an ip packet bound for the node itself
        var arrived = await egress.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal("udp-to-server-node", arrived); // the peer handshake completed across both sessions; the reply was understood
    }

    [Fact]
    public async Task Corrupt_Key_File_Disables_And_Is_Never_Overwritten()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        var path = Path.Combine(_dataDir, "server-node-key.json");
        File.WriteAllText(path, "{ not json"); // torn/corrupt credential file: refuse rather than overwrite (recreating would orphan the device record)

        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (_, m) => lines.Add(m), tunFactoryOverride: FakeTun);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        Assert.Equal(ServerNodeStatus.Disabled, runner.State.Status);
        Assert.Contains(lines, l => l.Contains("server-node-key.json") && (l.Contains("could not be read") || l.Contains("is malformed")));
        Assert.Equal("{ not json", File.ReadAllText(path)); // untouched — no silent overwrite of credential material (AC)
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "server" && d.Online);
    }

    [Fact]
    public async Task Dispose_Is_Idempotent_And_Completes_After_Disable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            tunFactoryOverride: () => throw new InvalidOperationException("simulated no-tun"));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10), cts.Token); // settles Disabled (the catch-all proves the reason path too)

        Assert.Equal(ServerNodeStatus.Disabled, runner.State.Status);
        await runner.DisposeAsync();    // first dispose after a failed startup …
        await runner.DisposeAsync();    // … and again: idempotent, no throw, no hang — Serve()'s finally plus test teardown both call it
    }

    [Fact]
    public async Task Dispose_Stops_An_Up_Node_And_Cleans_Up_The_Membership()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            tunFactoryOverride: FakeTun);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal(ServerNodeStatus.Up, runner.State.Status);

        await runner.DisposeAsync(); // the node left the mesh; startup + watch both settled — nothing left to wait on

        // The server processes PeerLeft asynchronously — under full-suite load it can land after DisposeAsync returns, so wait for it instead of reading a mid-flight snapshot.
        await ControlClient.WaitUntilAsync(() => !server.GetDevices().Any(d => d.Name == "server" && d.Online), cts.Token, 10_000);
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "server" && d.Online); // clean PeerLeft, not a timeout eviction
    }

    [Fact]
    public async Task Overlay_Ip_Reassignment_Raises_The_Event_And_Survives_A_Throwing_Subscriber()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();

        var server1 = MakeServer(networks, clients);
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server1.TcpPort, server1.UdpPort,
            log: (_, m) => lines.Add(m), tunFactoryOverride: FakeTun);
        var tcpPort = server1.TcpPort;
        var udpPort = server1.UdpPort;
        IPAddress ip1;
        try
        {
            await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.True(runner.State.Status == ServerNodeStatus.Up, $"server node did not come up (status {runner.State.Status}, reason '{runner.State.Reason}') — diag: {string.Join(" | ", lines)}");
            ip1 = runner.State.OverlayIp!;
            Assert.NotNull(ip1);
            Assert.NotNull(runner.NodeIdHex);
        }
        finally
        {
            await server1.DisposeAsync(); // its sockets die → the node's supervisor reconnects to the restarted server below
        }

        // The reassignments: persist an adjacent lease for the node, restart the server on the SAME ports (the watch-loop
        // comment's exact scenario — a server restart resets its IP allocator), and let the supervisor's reconnect
        // re-register. The fresh server's AddMemberLocked honors the persisted lease, so the new IP is deterministic;
        // the tun-factory override keeps every step root-free (no host routing is ever touched).
        var subnet = OverlaySubnet.Parse(networks.Snapshot().Subnet);
        var offset = subnet.OffsetOf(ip1.ToString())!.Value;
        var ip2 = IPAddress.Parse(subnet.IpAt(offset + 1));
        var ip3 = IPAddress.Parse(subnet.IpAt(offset + 2));
        clients.SetAssignedIp(runner.NodeIdHex!, ip2.ToString());

        // The raise is best-effort per subscriber: the thrower is logged + skipped, the capture still runs, the watch keeps polling.
        runner.OverlayIpChanged += _ => throw new InvalidOperationException("subscriber boom");
        var changed1 = new TaskCompletionSource<IPAddress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed2 = new TaskCompletionSource<IPAddress>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<IPAddress> capture1 = ip => changed1.TrySetResult(ip);
        Action<IPAddress> capture2 = ip => changed2.TrySetResult(ip);
        runner.OverlayIpChanged += capture1;

        var server2 = MakeServer(networks, clients, tcpPort, udpPort); // same ports — the reconnect lands here
        try
        {
            var raised = await changed1.Task.WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
            Assert.Equal(ip2, raised);
            Assert.Equal(ip2, runner.State.OverlayIp); // the event rides AFTER the state applied the new address

            // The throwing subscriber neither killed the watch loop nor starved the capture — a SECOND reassignment still raises.
            runner.OverlayIpChanged -= capture1; // capture1 rode raise #1; raise #2 must be observed fresh
            runner.OverlayIpChanged += capture2;
            clients.SetAssignedIp(runner.NodeIdHex!, ip3.ToString());
        }
        finally
        {
            await server2.DisposeAsync();
        }

        var server3 = MakeServer(networks, clients, tcpPort, udpPort); // same ports again
        try
        {
            var raised = await changed2.Task.WaitAsync(TimeSpan.FromSeconds(30), cts.Token);
            Assert.Equal(ip3, raised);
            Assert.Equal(ip3, runner.State.OverlayIp);

            Assert.Contains(lines, l => l.Contains("overlay-ip change handler failed") && l.Contains("subscriber boom")); // the throw was caught + logged, not propagated
            Assert.DoesNotContain(lines, l => l.Contains("[server-node] ip watch stopped")); // the loop itself never died (its outer catch would log this)
        }
        finally
        {
            await server3.DisposeAsync();
        }

        await runner.DisposeAsync();
    }

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }
}
