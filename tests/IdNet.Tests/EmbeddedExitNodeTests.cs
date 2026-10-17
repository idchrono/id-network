using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using IdNet.Server;
using Xunit;

namespace IdNet.Tests;

/// <summary>The embedded exit node (plan server-embedded-exit-node step 2.2) against a real CoordinationServer on ephemeral
/// ports, production store shape. Up path: the identity bootstrap (a real device record, 0600 key file), directory advertisement
/// (Gateway=true) WITH the Dns capability, and the NAT seam probe. Degradation: missing tun / refused join / registration
/// timeout land Disabled + reason while coordination keeps serving; a DNS bind failure withdraws the capability by
/// re-registration while the exit stays up. Root-free throughout: every case passes the tun-factory override, which is by
/// design also the "no host routing, no iptables, no port 53" switch.</summary>
public class EmbeddedExitNodeTests : IDisposable
{
    private static readonly byte[] Psk = Convert.FromHexString(new string('7', 64)); // 32 bytes — the default network's shared PSK

    private readonly string _dataDir;

    public EmbeddedExitNodeTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-exitnode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { /* temp dir is ours; best effort */ }
    }

    // The production store wiring minus the files that don't matter here: in-memory networks ("default" holds our PSK), clients.json inside the data dir.
    private NetworkStore Networks() => new(null, Psk);
    private ClientStore Clients(NetworkStore networks) => new(Path.Combine(_dataDir, "clients.json"), networks.Snapshot().Psk);

    /// <summary>A server wired like Program.cs (clientLookup + IP persistence — the restart test leans on the latter), on ephemeral loopback ports.</summary>
    private static CoordinationServer MakeServer(NetworkStore networks, ClientStore clients) => MakeServer(networks, clients, tcpPort: 0, udpPort: 0);

    /// <summary>The same wiring on EXPLICIT ports — the reassignment test rebinds the same ports across server restarts so the node's supervisor reconnect lands on the fresh instance.</summary>
    private static CoordinationServer MakeServer(NetworkStore networks, ClientStore clients, int tcpPort, int udpPort)
    {
        var server = new CoordinationServer(networks.Snapshot(), tcpPort, udpPort, clientLookup: clients.FindByNodeId,
            persistAssignedIp: clients.SetAssignedIp, assignedIps: clients.GetAssignedIps());
        server.Start();
        return server;
    }

    private static ITun FakeTun()
    {
        var (a, _) = LoopbackTun.CreatePair(); // in-memory device — no root, and the override is what skips host net config + NAT entirely
        return a;
    }

    /// <summary>Test gateway-dns builder the runner invokes instead of the production one: a test port (never 53) on loopback
    /// with a scripted DoH client shape (no foreign name is ever queried in these tests — the provider is never contacted).</summary>
    private static GatewayDns TestDns(int port) =>
        new("https://doh.test/dns-query", () => [], port, dohFactory: (url, diag) =>
            new DohClient(url, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag));

    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // the ctor binds immediately
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port; // released here — the component binds it moments later (the GatewayDohDnsTests idiom, test-only race window)
    }

    /// <summary>A silent viewer of the directory broadcasts: registered first, then every PeerJoined it hears (Gateway bit +
    /// Dns capability per frame) — the wire-level directory the capability rides.</summary>
    private static async Task<(TcpClient Conn, Func<Task<PeerEntry?>> NextPeerJoined)> WatchDirectoryAsync(CoordinationServer server, ClientStore clients, CancellationToken ct, Action<string>? log = null)
    {
        var kp = KeyPair.Generate();
        var rec = clients.EnsureClient("exit-watcher", Identity.Display(kp.Id), kp.Public.ToHex());
        log?.Invoke($"[watcher] {rec.ClientId} registered");
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(server, Identity.Display(kp.Id), kp.Public.ToHex(),
            Psk, NetworkInfo.DefaultNetworkId, "exit-watcher", ct);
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
    public async Task Up_Path_Registers_The_Gateway_Advertises_The_Dns_Capability_And_Probes_NAT()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        var natCalls = 0;
        var (watcher, nextPeer) = await WatchDirectoryAsync(server, clients, cts.Token, lines.Add);
        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            log: m => lines.Add(m),
            tunFactoryOverride: FakeTun,
            natSetupOverride: () => Interlocked.Increment(ref natCalls),
            dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()),
            dnsBindOverride: () => IPAddress.Loopback);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        Assert.True(runner.State.Status == ExitNodeStatus.Up, $"exit node did not come up (status {runner.State.Status}, reason '{runner.State.Reason}') — diag: {string.Join(" | ", lines)}");
        var ip = runner.State.OverlayIp;
        Assert.NotNull(ip); // Up always carries the assigned IP

        // The directory (management plane): a device named exit-node, online, flagging the gateway role…
        var exit = server.GetDevices().FirstOrDefault(d => d.Name == "exit-node" && d.Online);
        Assert.NotNull(exit);
        Assert.True(exit!.Gateway, "the embedded exit node does not advertise the gateway role");
        Assert.Equal(ip!.ToString(), exit.OverlayIp);

        // …and the wire directory (what full-tunnel clients steer by): Gateway=true WITH the Dns capability bit.
        var entry = await nextPeer().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(entry is { Gateway: true, Dns: true }, $"expected a PeerEntry carrying gateway+dns, got {entry?.ToString() ?? "null"}");

        // The NAT seam fired exactly once, after the overlay IP was up (the AC: the seam is invoked).
        Assert.Equal(1, natCalls);

        // Task-01-style bootstrap ran through the wiring: the credential file exists, is 0600, and its key owns the store's record.
        var keyPath = Path.Combine(_dataDir, "exit-node-key.json");
        Assert.True(File.Exists(keyPath), "the exit-node key file was not created by the launch");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        Assert.Contains(lines, l => l == $"[exit-node] exit node up at {ip}");
        Assert.Contains(lines, l => l.StartsWith("[exit-node] nat on:")); // setupNat ran (the probe) and was logged as up

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(keyPath));
        var rec = server.GetDevices().Single(d => d.Name == "exit-node").NodeIdHex; // the registered node id…
        Assert.Equal(rec, Identity.Display(KeyPair.FromPrivate( // …derives from the persisted key (the file's nodeKeyHex is the private half)
            Convert.FromHexString(doc.RootElement.GetProperty("nodeKeyHex").GetString()!)).Id));

        watcher.Dispose();
    }

    [Fact]
    public async Task Restart_Reuses_The_Persisted_Keypair_Same_Node_Id_Same_Ip()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var networks = Networks();
        var clients = Clients(networks);

        await using var server1 = MakeServer(networks, clients);
        await using var first = EmbeddedExitNode.Launch(clients, _dataDir, networks, server1.TcpPort, server1.UdpPort,
            tunFactoryOverride: FakeTun, dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()), dnsBindOverride: () => IPAddress.Loopback);
        await first.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        var nodeId1 = server1.GetDevices().Single(d => d.Name == "exit-node").NodeIdHex;
        var ip1 = first.State.OverlayIp;
        Assert.Equal(ExitNodeStatus.Up, first.State.Status);
        await first.DisposeAsync();

        // Simulated restart: everything re-built over the same data dir (clients.json + exit-node-key.json ride it).
        await using var server2 = MakeServer(networks, clients);
        await using var second = EmbeddedExitNode.Launch(clients, _dataDir, networks, server2.TcpPort, server2.UdpPort,
            tunFactoryOverride: FakeTun, dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()), dnsBindOverride: () => IPAddress.Loopback);
        await second.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        // EnsureClient re-use: SAME node id (the persisted keypair), same served IP (persisted assignment), exactly one device record.
        Assert.Equal(nodeId1, server2.GetDevices().Single(d => d.Name == "exit-node").NodeIdHex);
        Assert.Equal(ip1, second.State.OverlayIp);
        Assert.Single(clients.GetClients(), r => r.Name == "exit-node"); // one row total — re-registration never double-registers
    }

    [Fact]
    public async Task Missing_Tun_Disables_The_Exit_While_The_Server_Keeps_Serving()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        // Simulated missing /dev/net/tun: the factory throws exactly what LinuxTun would throw without root/CAP_NET_ADMIN.
        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            log: lines.Add, tunFactoryOverride: () => throw new TunException(2, "open /dev/net/tun failed (need root/CAP_NET_ADMIN?)"));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        Assert.Equal(ExitNodeStatus.Disabled, runner.State.Status);   // degraded state holder …
        Assert.NotNull(runner.State.Reason);                          // … with the reason …
        Assert.Contains(lines, l => l.Contains("[exit-node] embedded exit unavailable")); // … and its log line (AC wording)

        // The failure happened AFTER bootstrap: identity persisted, but no member named exit-node is online.
        Assert.True(File.Exists(Path.Combine(_dataDir, "exit-node-key.json")));
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "exit-node" && d.Online);

        // … and the server itself is untouched: a real (admitted) registration still answers on the same fixture.
        var probe = KeyPair.Generate();
        clients.EnsureClient("probe", Identity.Display(probe.Id), probe.Public.ToHex());
        var (_, reg, rej) = await ControlClient.RawRegisterAsync(server, Identity.Display(probe.Id), probe.Public.ToHex(),
            Psk, NetworkInfo.DefaultNetworkId, "probe", cts.Token);
        Assert.NotNull(reg); // an admitted register — coordination kept serving despite the exit node's failure (AC: never fatal)
        Assert.Null(rej);
    }

    [Fact]
    public async Task Refused_Join_Disables_With_The_Server_Reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        // Pre-seed a REVOKED record whose key the runner will load: the server must refuse the register.
        var kp = KeyPair.Generate();
        var revoked = clients.EnsureClient("exit-node", Identity.Display(kp.Id), kp.Public.ToHex());
        Assert.True(clients.RevokeClient(revoked.ClientId));
        File.WriteAllText(Path.Combine(_dataDir, "exit-node-key.json"),
            $$"""{"nodeKeyHex":"{{kp.Private.ToHex()}}","name":"exit-node"}""" + "\n"); // the exact file shape the runner persists

        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            log: lines.Add, tunFactoryOverride: FakeTun, dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()), dnsBindOverride: () => IPAddress.Loopback,
            registrationTimeout: TimeSpan.FromSeconds(5));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);

        Assert.Equal(ExitNodeStatus.Disabled, runner.State.Status);
        Assert.Contains("rejected", runner.State.Reason);     // the REAL server refusal surfaced (not a timeout masquerade)
        Assert.Contains("revoked", runner.State.Reason);
        Assert.Contains(lines, l => l.Contains("[exit-node] embedded exit unavailable"));
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "exit-node" && d.Online);
    }

    [Fact]
    public async Task No_Overlay_IP_In_Time_Disables_With_The_Timeout_Reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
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
            await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, holePort, server.UdpPort,
                log: lines.Add, tunFactoryOverride: FakeTun, dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()), dnsBindOverride: () => IPAddress.Loopback,
                registrationTimeout: TimeSpan.FromSeconds(2));
            await runner.Startup.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);

            Assert.Equal(ExitNodeStatus.Disabled, runner.State.Status);
            Assert.Contains("no overlay IP within 2 s", runner.State.Reason);
            Assert.Contains(lines, l => l.Contains("[exit-node] embedded exit unavailable"));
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
    public async Task Dns_Bind_Failure_Withdraws_The_Capability_Via_ReRegistration_And_Keeps_The_Exit()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        // Hold the test port before the launch: the DNS bind then fails for REAL (no mock) — the degrade path runs.
        using var blocker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var takenPort = ((IPEndPoint)blocker.Client.LocalEndPoint!)!.Port;

        var (watcher, nextPeer) = await WatchDirectoryAsync(server, clients, cts.Token, lines.Add);
        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            log: lines.Add,
            tunFactoryOverride: FakeTun,
            dnsFactoryOverride: _ => TestDns(takenPort),
            dnsBindOverride: () => IPAddress.Loopback);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);

        // The failure is logged, the exit service itself is UP — the degrade keeps exit egress, only DNS leaves.
        Assert.Contains(lines, l => l.Contains("[exit-node] could not bind mesh dns"));
        Assert.True(runner.State.Status == ExitNodeStatus.Up, $"state dropped to {runner.State.Status} ('{runner.State.Reason}') — only the DNS capability may degrade"); // Up with the IP held
        Assert.NotNull(runner.State.OverlayIp);

        // The directory reflects the lifecycle: first registration advertises gateway+dns, the forced re-registration
        // (SetServeDns(false) + ForceReconnect) withdraws the capability. Read the wire, bounded.
        var first = await nextPeer().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.True(first is { Gateway: true, Dns: true }, $"first advertisement should carry gateway+dns, got {first?.ToString() ?? "null"}");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        PeerEntry? withdrawn = null;
        while (withdrawn is null && DateTime.UtcNow < deadline && !cts.IsCancellationRequested)
        {
            var next = await nextPeer().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            if (next is { Gateway: true, Dns: false })
            {
                withdrawn = next;
            }
        }

        Assert.True(withdrawn is not null, $"the re-registration never arrived — diag: {string.Join(" | ", lines)}");

        // Still a live gateway member after all of it — exit egress kept (the AC).
        var exit = server.GetDevices().FirstOrDefault(d => d.Name == "exit-node" && d.Online);
        Assert.NotNull(exit);
        Assert.True(exit!.Gateway);

        watcher.Dispose();
    }

    [Fact]
    public async Task Stealth_Client_Reaches_The_Plain_Embedded_Exit_Over_The_Relay() // the pinned stealth decision, exercised
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        // The embedded exit: PLAIN (Stealth: false — the self-node's loopback decision; see the pin comment in EmbeddedExitNode).
        var (tunEx, obsEx) = LoopbackTun.CreatePair();
        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            tunFactoryOverride: () => tunEx, dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()), dnsBindOverride: () => IPAddress.Loopback);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.True(runner.State.Status == ExitNodeStatus.Up);
        var exitIp = runner.State.OverlayIp!;

        var egress = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsEx.RunAsync((pkt, len, _) => { egress.TrySetResult(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, len - 20))); return ValueTask.CompletedTask; }, cts.Token);

        // A STEALTH full-tunnel member of the same network: it seals its datagrams; the plain gateway must open them
        // (every member holds the PSK box — parse always, seal only when stealth is on) and answer plainly.
        var (tunC, obsC) = LoopbackTun.CreatePair();
        var cfg = clients.CreateClient("stealth-client", stealth: true, serverHost: "127.0.0.1");
        var client = new MeshNode(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)), Convert.FromHexString(cfg.PskHex), tunC,
            new MeshNode.Options(
                ServerControlTcp: new IPEndPoint(IPAddress.Loopback, server.TcpPort),
                ServerUdp: new IPEndPoint(IPAddress.Loopback, server.UdpPort),
                FullTunnel: true, Stealth: true, NetworkId: NetworkInfo.DefaultNetworkId, Name: "stealth-client"));
        await using var clientRef = client;
        await client.StartAsync(cts.Token);
        await ControlClient.WaitUntilAsync(() => client.HasGateway, cts.Token, 8_000); // the directory (with the exit role) is in

        obsC.Write(FakeIpv4(exitIp, "stealth-to-plain-embedded-exit")); // an ip packet bound for the exit node itself
        var arrived = await egress.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal("stealth-to-plain-embedded-exit", arrived); // the sealed handshake opened by the PLAIN node; the reply was understood
    }

    [Fact]
    public async Task Corrupt_Key_File_Disables_And_Is_Never_Overwritten()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        var path = Path.Combine(_dataDir, "exit-node-key.json");
        File.WriteAllText(path, "{ not json"); // torn/corrupt credential file: refuse rather than overwrite (recreating would orphan the device record)

        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            log: lines.Add, tunFactoryOverride: FakeTun, dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()), dnsBindOverride: () => IPAddress.Loopback);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        Assert.Equal(ExitNodeStatus.Disabled, runner.State.Status);
        Assert.Contains(lines, l => l.Contains("exit-node-key.json") && (l.Contains("could not be read") || l.Contains("is malformed")));
        Assert.Equal("{ not json", File.ReadAllText(path)); // untouched — no silent overwrite of credential material (AC)
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "exit-node" && d.Online);
    }

    [Fact]
    public async Task Dispose_Is_Idempotent_And_Completes_After_Disable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            tunFactoryOverride: () => throw new InvalidOperationException("simulated no-tun"));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10), cts.Token); // settles Disabled (the catch-all proves the reason path too)

        Assert.Equal(ExitNodeStatus.Disabled, runner.State.Status);
        await runner.DisposeAsync();    // first dispose after a failed startup …
        await runner.DisposeAsync();    // … and again: idempotent, no throw, no hang — Serve()'s finally plus test teardown both call it
    }

    [Fact]
    public async Task Dispose_Stops_An_Up_Node_And_Releases_The_Dns_Listener()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        var dnsPort = TakeFreeUdpPort();
        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort,
            tunFactoryOverride: FakeTun, dnsFactoryOverride: _ => TestDns(dnsPort), dnsBindOverride: () => IPAddress.Loopback);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
        Assert.Equal(ExitNodeStatus.Up, runner.State.Status);

        await runner.DisposeAsync(); // the node left the mesh; startup + watch both settled — nothing left to wait on

        // The server processes PeerLeft asynchronously — under full-suite load it can land after DisposeAsync returns, so wait for it instead of reading a mid-flight snapshot.
        await ControlClient.WaitUntilAsync(() => !server.GetDevices().Any(d => d.Name == "exit-node" && d.Online), cts.Token, 10_000);
        Assert.DoesNotContain(server.GetDevices(), d => d.Name == "exit-node" && d.Online); // clean PeerLeft, not a timeout eviction

        // The blocked-test-port idiom round-trips: the DNS listener's socket is released asynchronously by DisposeAsync — wait for the port to actually free (bounded bind polling) instead of binding blind against a still-held socket.
        UdpClient rebind;
        var bindDeadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                rebind = new UdpClient(new IPEndPoint(IPAddress.Loopback, dnsPort));
                break; // the released port accepts a fresh bind — teardown has landed
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && DateTime.UtcNow < bindDeadline)
            {
                await Task.Delay(50, cts.Token); // still held: poll again; past the deadline the exception propagates and names the contention
            }
        }

        using var _rebind = rebind; // held to end of test — a fresh bind on the released port succeeds once teardown lands (assertion strength unchanged)
    }

    [Fact]
    public async Task Overlay_Ip_Reassignment_Raises_The_Event_And_Survives_A_Throwing_Subscriber()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);

        var server1 = MakeServer(networks, clients);
        await using var runner = EmbeddedExitNode.Launch(clients, _dataDir, networks, server1.TcpPort, server1.UdpPort,
            log: lines.Add, tunFactoryOverride: FakeTun, dnsFactoryOverride: _ => TestDns(TakeFreeUdpPort()), dnsBindOverride: () => IPAddress.Loopback);
        var tcpPort = server1.TcpPort;
        var udpPort = server1.UdpPort;
        IPAddress ip1;
        try
        {
            await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20), cts.Token);
            Assert.True(runner.State.Status == ExitNodeStatus.Up, $"exit node did not come up (status {runner.State.Status}, reason '{runner.State.Reason}') — diag: {string.Join(" | ", lines)}");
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
            Assert.DoesNotContain(lines, l => l.Contains("[exit-node] ip watch stopped")); // the loop itself never died (its outer catch would log this)
        }
        finally
        {
            await server3.DisposeAsync();
        }

        await runner.DisposeAsync();
    }

    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options)
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }
}