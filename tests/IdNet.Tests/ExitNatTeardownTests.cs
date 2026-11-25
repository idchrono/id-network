using System.Net;
using System.Net.Sockets;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Install;
using IdNet.Core.Net;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>#247 (uninstall and exit-role changes must remove host state), the Core half: <see cref="ExitNode.TeardownNat"/>
/// is the exact counterpart of <see cref="ExitNode.SetupNat"/> — jump deletes first, then flush + chain delete, every
/// command best-effort (an absent jump/chain is a silent success, which is what makes the teardown idempotent). Proved
/// through a recording <see cref="IProcessRunner"/>: no iptables is ever spawned from tests.</summary>
public class ExitNatTeardownCommandTests
{
    private static readonly string[] ExpectedCommands =
    [
        "iptables -t nat -D POSTROUTING -j IDNET",
        "iptables -t nat -D POSTROUTING -g IDNET",
        "iptables -t nat -F IDNET",
        "iptables -t nat -X IDNET",
        "iptables -D FORWARD -j IDFWD",
        "iptables -D FORWARD -g IDFWD",
        "iptables -F IDFWD",
        "iptables -X IDFWD",
    ];

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<string> Calls { get; } = [];

        public Func<ProcessResult>? Answer { get; init; }

        public bool Throw { get; init; }

        public ProcessResult Run(string fileName, IReadOnlyList<string> args, string? standardInput = null)
        {
            Calls.Add($"{fileName} {string.Join(' ', args)}");
            if (Throw)
            {
                throw new InvalidOperationException("cannot spawn iptables");
            }

            return Answer?.Invoke() ?? new ProcessResult(0, "", "");
        }
    }

    [Fact]
    public void Teardown_nat_emits_the_exact_command_sequence()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // a documented no-op off Linux — the spawn-shape contract is the Linux one
        }

        var runner = new RecordingRunner();
        ExitNode.TeardownNat(runner);
        Assert.Equal(ExpectedCommands, runner.Calls);
        Assert.Equal(ExpectedCommands, ExitNode.TeardownNatCommands().Select(c => c.ToString())); // execution matches the declared list
    }

    [Fact]
    public void Teardown_nat_is_idempotent_when_the_host_holds_nothing()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var runner = new RecordingRunner { Answer = () => new ProcessResult(1, "", "No chain/target/match by that name") };
        var first = Record.Exception(() => ExitNode.TeardownNat(runner));
        var second = Record.Exception(() => ExitNode.TeardownNat(runner));
        Assert.Null(first);
        Assert.Null(second); // deleting absent jumps/chains never throws — twice in a row is still fine
        Assert.Equal(ExpectedCommands.Length * 2, runner.Calls.Count);
    }

    [Fact]
    public void Teardown_nat_survives_a_runner_that_throws()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var runner = new RecordingRunner { Throw = true };
        Assert.Null(Record.Exception(() => ExitNode.TeardownNat(runner))); // best effort by contract
        Assert.Equal(ExpectedCommands.Length, runner.Calls.Count); // a failing command never aborts the drain
    }
}

/// <summary>#247, the engine half: role-off = the exit-role session's end. Every session-end path funnels through
/// <c>Engine.TeardownAsync</c>, so a disconnect of an exit-role session tears the NAT down exactly once, a reconnect
/// re-runs the (idempotent) setup — "toggling off tears down, on re-converges" — and a full-tunnel session never
/// touches the exit NAT. Real DesktopApp/Engine over the mesh fixture with a fake platform (the ExitRoleStateTests
/// template).</summary>
[Collection("engine-session")] // real Engines against a live CoordinationServer — serialized with the other engine classes
public sealed class ExitNatSessionTeardownTests
{
    [Fact]
    public async Task Ending_an_exit_role_session_tears_the_nat_down_and_a_reconnect_reconverges()
    {
        await using var fx = MeshServerFixture.Create();
        var (app, dir) = CreateApp(out var platform, fx, "exit-nat-teardown");
        try
        {
            app.ExitNode = true; // the process role ClientHost stamps from --exit-node / IDNET_EXIT_NODE
            Assert.Null(app.RequestConnect());
            await WaitConnected(app);
            Assert.Equal(1, platform.NatSetups);
            Assert.Equal(0, platform.NatTeardowns);

            await app.Engine.DisconnectAsync();
            Assert.Equal(1, platform.NatTeardowns); // role off → the NAT leaves with the session

            Assert.Null(app.RequestConnect()); // role on again → setup re-converges
            await WaitConnected(app);
            Assert.Equal(2, platform.NatSetups);
            await app.Engine.DisconnectAsync();
            Assert.Equal(2, platform.NatTeardowns); // once per session end — never zero, never doubled
        }
        finally { DisposeApp(app, dir); }
    }

    [Fact]
    public async Task A_full_tunnel_session_never_touches_the_exit_nat()
    {
        await using var fx = MeshServerFixture.Create();
        var (app, dir) = CreateApp(out var platform, fx, "full-tunnel-nat");
        try
        {
            app.ExitNode = false;
            Assert.Null(app.RequestConnect());
            await WaitConnected(app);
            await app.Engine.DisconnectAsync();
            Assert.Equal(0, platform.NatSetups);
            Assert.Equal(0, platform.NatTeardowns); // the default interface member keeps the role's teardown a no-op here
        }
        finally { DisposeApp(app, dir); }
    }

    // ---- harness (the ExitRoleStateTests template, stripped to the seams this test records) ------------------

    private static async Task WaitConnected(DesktopApp app)
        => await ControlClient.WaitUntilAsync(() => app.Engine.State == TunnelState.Connected, CancellationToken.None, 20_000);

    private static void DisposeApp(DesktopApp app, string dir)
    {
        try { app.Engine.Shutdown(); } catch { }
        app.Dispose();
        try { Directory.Delete(dir, true); } catch { /* temp cleanup */ }
    }

    private static (DesktopApp App, string Dir) CreateApp(out ExitNatPlatform platform, MeshServerFixture fx, string name)
    {
        var dir = Directory.CreateTempSubdirectory("idnet-exit-nat-").FullName;
        var profilesPath = Path.Combine(dir, "profiles.json");
        var (cfg, _) = fx.Mint(name: name);
        fx.Clients.SetApprovedGateway(cfg.ClientId!, true); // the exit role carries the gateway-role record (#213 gate)
        File.WriteAllText(profilesPath,
            $$"""{"Profiles":[{"Id":"p1","Name":"{{name}}","Host":"127.0.0.1","TcpPort":{{fx.Server.TcpPort}},"UdpPort":{{fx.Server.UdpPort}},"ServerPubHex":"{{cfg.ServerPubHex}}","NodeKeyHex":"{{cfg.NodeKeyHex}}","ClientId":"{{cfg.ClientId}}","Network":"{{cfg.Network}}","DeviceName":""}],"Active":"p1"}""");
        platform = new ExitNatPlatform();
        var app = new DesktopApp(profilesPath, Path.Combine(dir, "stats.json"),
            Path.Combine(dir, "rules.json"), Path.Combine(dir, "port-forwards.json"), Path.Combine(dir, "routing.json"), platform, Path.Combine(dir, "update-settings.json"));
        app.Engine.CapturedDomainsPath = Path.Combine(dir, "captured-domains.json");
        app.Engine.DohProviderRoutesStatePath = Path.Combine(dir, "doh-routes.json");
        app.Engine.LocalExitStatePath = Path.Combine(dir, "local-exit.json");
        app.Engine.ProviderHostResolver = _ => [];
        app.Engine.DnsBindPort = FreeLoopbackPort();
        return (app, dir);
    }

    private static int FreeLoopbackPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>Recording platform with the two NAT seams #247 cares about: setup and teardown counters.</summary>
    private sealed class ExitNatPlatform : IClientPlatform
    {
        public int NatSetups;
        public int NatTeardowns;

        public string Name => "exit-nat-fake";
        public ITun CreateTun() => LoopbackTun.CreatePair().A;
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) { }
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => null; // the role is supported here — the gate must let it through
        public void SetupExitNodeNat() => NatSetups++;
        public void TeardownExitNodeNat() => NatTeardowns++;
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
