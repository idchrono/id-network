using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Coordination;
using IdNet.Core.Tun;
using IdNet.Server;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>Embedded self-node wiring (plan server-mesh-web-ui task 02) against a real CoordinationServer on ephemeral ports with the production store shape
/// (NetworkStore + file-backed ClientStore in a temp data dir). Happy path: tun-factory override → after Startup completes, the roster shows the identity's device
/// name online in network "default" with an overlay IP and SelfNodeState is Up with that same IP. Degradation: a throwing tun factory (simulated missing
/// /dev/net/tun) lands Disabled + Reason + "[mesh-ui] self-node unavailable", while coordination AND the web API keep serving from the same fixture. Root-free:
/// host net config (address/route) is skipped by design whenever the factory was overridden, so these tests never touch kernel routing.</summary>
public class SelfMeshWiringTests : IDisposable
{
    private static readonly byte[] Psk = Convert.FromHexString(new string('7', 64)); // 32 bytes — the default network's shared PSK

    private readonly string _dataDir;

    public SelfMeshWiringTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-selfmesh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { /* temp dir is ours; best effort */ }
    }

    // The production store wiring minus the files that don't matter here: in-memory networks ("default" holds our PSK), clients.json inside the data dir.
    private NetworkStore Networks() => new(null, Psk);
    private ClientStore Clients(NetworkStore networks) => new(Path.Combine(_dataDir, "clients.json"), 7443, 7443, id => networks.Snapshot().First(n => n.Id == id).Psk);

    /// <summary>A server wired like Program.cs (clientLookup), on ephemeral loopback ports — the fixture pattern of ClientSplitIntegrationTests.</summary>
    private static CoordinationServer MakeServer(NetworkStore networks, ClientStore clients)
    {
        var server = new CoordinationServer(networks.Snapshot(), tcpPort: 0, udpPort: 0, clientLookup: clients.FindByNodeId);
        server.Start();
        return server;
    }

    private static ITun FakeTun()
    {
        var (a, _) = LoopbackTun.CreatePair(); // in-memory device — no root, and the override is what skips host net config entirely
        return a;
    }

    [Fact]
    public async Task Embedded_Self_Node_Joins_Own_Mesh_And_Reports_Up()
    {
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        await using var runner = SelfMeshNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort, log: lines.Add, tunFactoryOverride: FakeTun);
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(20)); // RunAsync never faults — it completes once the node is up or disabled

        Assert.True(runner.State.Status == SelfNodeStatus.Up, $"self-node did not come up (status {runner.State.Status}, reason '{runner.State.Reason}') — diag: {string.Join(" | ", lines)}");
        var ip = runner.State.OverlayIp;
        Assert.NotNull(ip); // Up always carries the assigned IP

        // The roster task 03 renders (INetworkRegistry.GetDevices): our device online in "default" with exactly that overlay IP. Fresh dir → no name collision, so it is the base name from task 01.
        var self = server.GetDevices("default").FirstOrDefault(d => d.Name == "idnet-server");
        Assert.NotNull(self); // registered under the identity's device name in network 'default'
        Assert.True(self.Online, "self-node member is not online on its own coordination server");
        Assert.Equal(ip!.ToString(), self.OverlayIp);

        // Task-01 bootstrap ran through the wiring (identity file persisted), and the success line names the IP — both are contracts for task 03/04.
        Assert.True(File.Exists(Path.Combine(_dataDir, "server-node.json")), "the identity credential file was not created by the launch");
        Assert.Contains(lines, l => l == $"[mesh-ui] server node up at {ip}");
    }

    [Fact]
    public async Task Missing_Tun_Disables_Self_Node_While_Server_And_Web_Keep_Serving()
    {
        var lines = new List<string>();
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        // The admin surface on the same live registry/stores — "server keeps serving" is proven over real HTTP, not just an object still alive.
        const string token = "selfmesh-degraded-token";
        await using var web = new WebServer(new WebOptions(0, token, server, networks, clients));
        web.Start();

        // Simulated missing /dev/net/tun: the factory throws exactly what LinuxTun would throw without root/CAP_NET_ADMIN.
        await using var runner = SelfMeshNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort, log: lines.Add, tunFactoryOverride: () => throw new TunException(2, "open /dev/net/tun failed (need root/CAP_NET_ADMIN?)"));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SelfNodeStatus.Disabled, runner.State.Status); // degraded state holder for task 03 …
        Assert.NotNull(runner.State.Reason);                        // … with the reason set
        Assert.Contains(lines, l => l.Contains("[mesh-ui] self-node unavailable")); // … and its log line (AC wording)

        // The failure happened before any join: identity was persisted (bootstrap ran), but no member named idnet-server is online.
        Assert.True(File.Exists(Path.Combine(_dataDir, "server-node.json")));
        Assert.DoesNotContain(server.GetDevices("default"), d => d.Name == "idnet-server" && d.Online);

        // … and the server + web API are unaffected: same route WebApiTests pins shapes on answers 200 with the token.
        using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await http.GetAsync("/api/networks");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode); // coordination + admin surface keep serving despite the self-node failure (AC: never fatal)
    }

    [Fact]
    public async Task Dispose_Is_Idempotent_And_Completes_After_Disable()
    {
        var networks = Networks();
        var clients = Clients(networks);
        await using var server = MakeServer(networks, clients);

        await using var runner = SelfMeshNode.Launch(clients, _dataDir, networks, server.TcpPort, server.UdpPort, tunFactoryOverride: () => throw new InvalidOperationException("simulated no-tun"));
        await runner.Startup.WaitAsync(TimeSpan.FromSeconds(10)); // settles Disabled (the catch-all proves the reason path too)

        Assert.Equal(SelfNodeStatus.Disabled, runner.State.Status);
        await runner.DisposeAsync();    // first dispose after a failed startup …
        await runner.DisposeAsync();    // … and again: idempotent, no throw, no hang — Serve()'s finally plus test teardown both call it
    }
}
