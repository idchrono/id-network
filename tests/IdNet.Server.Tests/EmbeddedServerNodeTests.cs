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
/// advertisement WITH the gateway claim — a claim only, so the unapproved record stays a plain member (#213). The exit NAT
/// rides the same up path behind its seam (success + failure are both non-fatal). Degradation: missing tun / refused join /
/// registration timeout land Disabled + reason while coordination keeps serving. Root-free throughout: every case passes the
/// tun-factory override, which is by design also the "no host state" switch (no net config, no iptables).</summary>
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

    /// <summary>The same wiring on EXPLICIT ports — the reassignment test rebinds the same ports across server restarts so the node's supervisor reconnect lands on the fresh instance. <paramref name="floodGuard"/> shrinks the admission budget for the retry test (#433); null = production defaults.</summary>
    private static CoordinationServer MakeServer(NetworkStore networks, ClientStore clients, int tcpPort, int udpPort, FloodGuardOptions? floodGuard = null)
    {
        var server = new CoordinationServer(networks.Snapshot(), ServerKey, tcpPort, udpPort, clientLookup: clients.FindByNodeId,
            persistAssignedIp: clients.SetAssignedIp, assignedIps: clients.GetAssignedIps(), floodGuard: floodGuard);
        server.Start();
        return server;
    }

    private static ITun FakeTun()
    {
        var (a, _) = LoopbackTun.CreatePair(); // in-memory device — no root, and the override is what skips host net config + NAT entirely
        return a;
    }

    /// <summary>The kernel read-back a healthy Linux host answers: forwarding on, both chains present. Injected so the
    /// NAT outcome tests never spawn iptables — the probe seam is the point of #334's fix.</summary>
    private static ExitNatEvidence PassingNatProbe() =>
        new(IpForwardOn: true, NatChainPresent: true, FilterChainPresent: true,
            Detail: "ip_forward=1; nat chain IDNET present; filter chain IDFWD present");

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    [UnsupportedOSPlatform("windows")] // the key-file 0600 assertion below is Unix-only (CA1416 context) — xunit runs this on Linux/macOS runners, where it executes normally
    public async Task Up_Path_Registers_The_Node_With_The_Gateway_Claim()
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

        // The directory (management plane): a device named server, online, CLAIMING the gateway role — but the record is
        // unapproved, so the effective role stays false (#213: claim && approval).
        var row = server.GetDevices().FirstOrDefault(d => d.Name == "server" && d.Online);
        Assert.NotNull(row);
        Assert.True(row!.GatewayClaimed, "the embedded node must always advertise the gateway claim — it is the mesh's built-in exit");
        Assert.False(row.Gateway, "an unapproved claim is not a role — the node stays a plain member until the operator approves it");
        Assert.Equal(ip!.ToString(), row.OverlayIp);

        // …and the wire directory (what clients see): a PeerEntry WITHOUT the gateway bit — the effective role.
        var entry = await nextPeer().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(entry is { Gateway: false }, $"expected a PeerEntry with no gateway flag, got {entry?.ToString() ?? "null"}");

        // Task-01-style bootstrap ran through the wiring: the credential file exists, is 0600, and its key owns the store's record.
        var keyPath = Path.Combine(_dataDir, "server-node-key.json");
        Assert.True(File.Exists(keyPath), "the server-node key file was not created by the launch");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        Assert.Contains(lines, l => l == $"[server-node] server node up at {ip}");
        Assert.DoesNotContain(lines, l => l.Contains("nat on:")); // the tun override is also the "no host state" switch — no NAT seam, no NAT step
        Assert.Null(runner.State.ExitNat); // …and the status surface says so: the step never ran

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(keyPath));
        var rec = server.GetDevices().Single(d => d.Name == "server").NodeIdHex; // the registered node id…
        Assert.Equal(rec, Identity.Display(KeyPair.FromPrivate( // …derives from the persisted key (the file's nodeKeyHex is the private half)
            Convert.FromHexString(doc.RootElement.GetProperty("nodeKeyHex").GetString()!)).Id));

        watcher.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Nat_Setup_Runs_Once_On_The_Up_Path_And_Dispose_Tears_It_Down_Once()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        var setups = 0;
        var teardowns = 0;
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (_, m) => lines.Add(m), tunFactoryOverride: FakeTun,
            natSetupOverride: () => { setups++; return (string?)null; }, natTeardownOverride: () => teardowns++,
            natProbeOverride: PassingNatProbe); // the outcome is the kernel read-back, not the absence of a throw (#334)
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        Assert.Equal(ServerNodeStatus.Up, runner.State.Status);
        Assert.Equal(1, setups);   // exactly once on the up path
        Assert.Equal(0, teardowns); // teardown belongs to shutdown, never to the up path
        Assert.Contains(lines, l => l == "[server-node] nat on: forwarding + MASQUERADE for 100.64.0.0/10 enabled");
        Assert.Equal(new ServerNodeState.ExitNatOutcome(true, null), runner.State.ExitNat); // the status surface carries the outcome

        await runner.DisposeAsync();
        Assert.Equal(1, teardowns);  // exactly once when the node goes down
        await runner.DisposeAsync(); // idempotent: a second dispose never tears down twice
        Assert.Equal(1, teardowns);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Probe_Reporting_Failure_Records_Degraded_Nat_And_Leaves_The_Node_Up()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<string>();
        var leveled = new List<(LogLevel Level, string Message)>();
        var setups = 0;
        var teardowns = 0;
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        // The #334 shape this guards: SetupNat returns without a throw (every spawn is best-effort) while the kernel says
        // egress is broken — forwarding off, both chains present. The read-back must win over the no-throw.
        const string detail = "ip_forward=0; nat chain IDNET present; filter chain IDFWD present";
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (l, m) => { lines.Add(m); leveled.Add((l, m)); }, tunFactoryOverride: FakeTun,
            natSetupOverride: () => { setups++; return (string?)null; },
            natTeardownOverride: () => teardowns++,
            natProbeOverride: () => new ExitNatEvidence(IpForwardOn: false, NatChainPresent: true, FilterChainPresent: true, detail));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        // Broken egress is never a broken node: still Up on its overlay IP, still registered — only the outcome degrades.
        Assert.Equal(ServerNodeStatus.Up, runner.State.Status);
        Assert.NotNull(runner.State.OverlayIp);
        Assert.Contains(server.GetDevices(), d => d.Name == "server" && d.Online);
        Assert.Equal(1, setups); // the setup still ran; it is the probe that found the host broken

        var exitNat = runner.State.ExitNat;
        Assert.NotNull(exitNat);
        Assert.False(exitNat!.Ok);
        Assert.Equal(detail, exitNat.Reason);
        Assert.Contains(leveled, e => e.Level == LogLevel.Error && e.Message.Contains("nat off:") && e.Message.Contains("ip_forward=0"));
        Assert.DoesNotContain(lines, l => l.Contains("nat on:")); // never claimed enabled on a broken host

        await runner.DisposeAsync();
        Assert.Equal(1, teardowns); // the attempted setup still gets its one best-effort teardown
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Throwing_Nat_Teardown_Does_Not_Escape_Dispose()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            tunFactoryOverride: FakeTun,
            natSetupOverride: () => (string?)null,
            natTeardownOverride: () => throw new InvalidOperationException("iptables: permission denied"),
            natProbeOverride: PassingNatProbe);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal(ServerNodeStatus.Up, runner.State.Status);

        await runner.DisposeAsync(); // shutdown is best-effort all the way down: the throw is swallowed
        await runner.DisposeAsync(); // …and stays idempotent
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Node_That_Never_Reached_The_Nat_Step_Is_Not_Torn_Down()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        var setups = 0;
        var teardowns = 0;
        // Disabled before the NAT step (the tun factory throws) — the seams exist, but nothing was ever attempted on the host.
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            tunFactoryOverride: () => throw new TunException(2, "open /dev/net/tun failed (need root/CAP_NET_ADMIN?)"),
            natSetupOverride: () => { setups++; return (string?)null; },
            natTeardownOverride: () => teardowns++,
            natProbeOverride: PassingNatProbe);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        Assert.Equal(ServerNodeStatus.Disabled, runner.State.Status);
        Assert.Null(runner.State.ExitNat); // the step never ran, so there is no outcome to report
        await runner.DisposeAsync();
        Assert.Equal(0, setups);
        Assert.Equal(0, teardowns); // #334 F2: no setup, no drain
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Throwing_Nat_Setup_Logs_Error_And_Leaves_The_Node_Up()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<string>();
        var leveled = new List<(LogLevel Level, string Message)>();
        var teardowns = 0;
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (l, m) => { lines.Add(m); leveled.Add((l, m)); }, tunFactoryOverride: FakeTun,
            natSetupOverride: () => throw new InvalidOperationException("iptables: permission denied"),
            natTeardownOverride: () => teardowns++);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        // Broken egress is never a broken node: still Up on its overlay IP, still registered in the directory.
        Assert.Equal(ServerNodeStatus.Up, runner.State.Status);
        Assert.NotNull(runner.State.OverlayIp);
        Assert.Contains(server.GetDevices(), d => d.Name == "server" && d.Online);

        var exitNat = runner.State.ExitNat;
        Assert.NotNull(exitNat);
        Assert.False(exitNat!.Ok);
        Assert.Contains("permission denied", exitNat.Reason);
        Assert.Contains(leveled, e => e.Level == LogLevel.Error && e.Message.Contains("nat off:") && e.Message.Contains("permission denied"));
        Assert.DoesNotContain(lines, l => l.Contains("nat on:"));

        await runner.DisposeAsync();
        Assert.Equal(1, teardowns); // a failed setup still gets its one best-effort teardown (partial chains drain)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Key_File_Is_Born_0600_And_A_Planted_Loose_Tmp_Survives_Unadopted()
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
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath)); // born 0600, no chmod window — the planted 0644 temp was never adopted (#442: it survives as debris the *.tmp reclaimer owns)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Missing_Tun_Disables_The_Node_While_The_Server_Keeps_Serving()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients);

        // (#433) The missing tun is a TERMINAL failure — the node must NOT enter the join-retry ladder, so no
        // registration attempt is ever made. Count every connection the accept loop takes from here on: the seam is
        // read per accept-loop iteration, so one warm connection first wakes the loop's pre-seam blocked call (that
        // one may or may not ride the seam — the reset below makes the count timing-proof), and every LATER
        // connection is counted. No join attempt can exist before the launch below, so restarting the count there is
        // clean: whatever arrives afterwards is either a (forbidden) join attempt or the probe.
        var realAccept = server.AcceptCall;
        var admitted = 0;
        server.AcceptCall = ct => { Interlocked.Increment(ref admitted); return realAccept(ct); };
        using (var warm = new TcpClient())
        {
            await warm.ConnectAsync(IPAddress.Loopback, server.TcpPort, cts.Token); // silent: its handler times out on the first-frame bound; it only wakes the loop
        }
        await Task.Delay(250, cts.Token); // the loop re-enters the accept call — now through the wrapped delegate
        Interlocked.Exchange(ref admitted, 0);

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

        // (#433) Past the 1 s + 2 s first backoff rungs a retried join would have dialled by now — the terminal tun
        // failure never retries: zero connections taken since the count restarted.
        await Task.Delay(TimeSpan.FromSeconds(3), cts.Token);  // a documented margin beat
        Assert.Equal(0, Volatile.Read(ref admitted));

        // … and the server itself is untouched: a real (admitted) registration still answers on the same fixture.
        var probe = KeyPair.Generate();
        clients.EnsureClient("probe", Identity.Display(probe.Id), probe.Public.ToHex());
        var (probeConn, reg, rej) = await ControlClient.RawRegisterAsync(server, probe, ServerKey.Public, NetworkInfo.DefaultNetworkId, "probe", cts.Token);
        using var probeScope = probeConn;
        Assert.NotNull(reg); // an admitted register — coordination kept serving despite the server node's failure (AC: never fatal)
        Assert.Null(rej);
        Assert.Equal(1, Volatile.Read(ref admitted)); // the probe is the ONLY connection taken through the seam — the node never tried to join
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    /// <summary>Spec #433: a refused join is no longer terminal. The accept budget is spent exactly for the node's
    /// first joins (one global burst token, then half a connection per second): Startup settles Disabled with the
    /// refusal as the state BETWEEN attempts — but the join climbs the <see cref="MeshNode.ReconnectBackoff"/> ladder
    /// (1 s, 2 s …) and the refilled bucket admits the third attempt, so the node comes Up and the late success
    /// reaches the mesh-listener hook through <see cref="EmbeddedServerNode.OverlayIpChanged"/> (Startup already
    /// settled — Program.cs binds from the event, exactly as a reassignment would).</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Join_Refused_By_The_Accept_Budget_Is_Retried_And_The_Node_Comes_Up()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients();
        await using var server = MakeServer(networks, clients, tcpPort: 0, udpPort: 0,
            floodGuard: new FloodGuardOptions { NewConnectionsBurstGlobal = 1, NewConnectionsPerSecondGlobal = 0.5 });
        // Take the LAST burst token through a real connection just before the launch (the missing-tun test's warm-connection
        // shape): the accept loop is FIFO, so this connection is admitted — spending the only global token — before the node's
        // first join is, and the first join attempt finds the bucket empty. (Spec #624: CoordinationServer.Flood is a
        // Core-internal seam; a raw loopback connection spends the token through the public accept path instead. The
        // per-source bucket — 20 burst by default — has room for the node's joins from the same loopback source.)
        using var warm = new TcpClient();
        await warm.ConnectAsync(IPAddress.Loopback, server.TcpPort, cts.Token);

        var joined = new TaskCompletionSource<IPAddress>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runner = EmbeddedServerNode.Launch(clients, _dataDir, ServerKey.Public, server.TcpPort, server.UdpPort,
            log: (_, m) => lines.Add(m), tunFactoryOverride: FakeTun);
        runner.OverlayIpChanged += ip => joined.TrySetResult(ip);

        // Startup settles on the FIRST join failure — the refusal is the state between attempts, not a dead end (#433).
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        Assert.Equal(ServerNodeStatus.Disabled, runner.State.Status);
        Assert.Equal(MeshNode.HandshakeRefusedMessage, runner.State.Reason);

        // …and the ladder climbs: attempts 1–2 land inside the empty window (0.5 tokens/s cannot afford a connection
        // before ~2 s), the bucket refills past the 1 s + 2 s rungs, and the third attempt gets in.
        await ControlClient.WaitUntilAsync(() => runner.State.Status == ServerNodeStatus.Up, cts.Token, 20_000);
        Assert.NotNull(runner.State.OverlayIp);
        Assert.Contains(server.GetDevices(), d => d.Name == "server" && d.Online);

        // The late success reaches the mesh listener: Startup settled Disabled before the node came Up, so the bind
        // follows the event — the same hook a reassignment rides (Program.cs's mesh-listener block).
        var raised = await joined.Task.WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
        Assert.Equal(runner.State.OverlayIp, raised);
        Assert.Contains(lines, l => l == $"[server-node] server node up at {raised}");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
