using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client task 02 — <c>-h</c>/<c>--help</c> short-circuits the one-shot subcommands:
/// each prints its own usage and performs no action. Driven through the real command entry points
/// (<see cref="PeersCommand"/> et al., which <c>ClientHost</c> dispatches to verbatim), Console captured like
/// <c>ClientHostCliTests</c>. The no-action proof: peers/doctor run against a CLOSED loopback port (running the
/// action would exit 1 with "cannot reach"), the store commands run against a temp store path that must stay
/// uncreated and print no state. Serialized in engine-shared: this captures the process-wide Console.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class CliHelpTests : IDisposable
{
    private const string Binary = "idnet-client-test";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-help-cli-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    // ---- the CLI under test: the real entry points, Console captured -------------------------------------------

    private static (string Out, string Error, int Code) RunCli(Func<int> run)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = run(); // must complete before the writers are read — a tuple evaluates its elements in order
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    private static async Task<(string Out, string Error, int Code)> RunCliAsync(Func<Task<int>> run)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = await run();
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    /// <summary>A port a listener had and gave back — nothing can be listening on it (loopback: refused on connect).</summary>
    private static int ClosedPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private string TempPath(string name) => Path.Combine(_dir, name);

    // ---- AC 1: peers / doctor print usage on -h/--help and never reach the web ui -------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Peers_Prints_Its_Usage_On_Help_Without_Reaching_The_Web_Ui(string flag)
    {
        // --web-port rides AFTER the help flag: were the short-circuit gone, it would parse fine and the GET to the
        // closed port would exit 1 with "cannot reach" — exit 0 here proves the action never ran.
        var closed = ClosedPort();

        var (output, error, code) = await RunCliAsync(() => PeersCommand.RunAsync(["peers", flag, "--web-port", closed.ToString()], Binary));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} peers [--web-port N] [--web-host IP] [--web-token T | $IDNET_WEB_TOKEN]", output);
        Assert.Contains("mesh peers", output); // says what the command does, not just the flags
        Assert.Equal("", error);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Doctor_Prints_Its_Usage_On_Help_Without_Running_The_Checks(string flag)
    {
        var closed = ClosedPort();

        var (output, error, code) = await RunCliAsync(() => DiagCommand.RunAsync(["doctor", flag, "--web-port", closed.ToString()], Binary));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} doctor [--web-port N] [--web-host IP] [--web-token T | $IDNET_WEB_TOKEN] [--json | report [file]]", output); // plan #171: the verb grew its download sibling
        Assert.Contains("checklist", output); // says what the command does
        Assert.Equal("", error);
    }

    // ---- AC 1: the store commands print usage on -h/--help against a store path that stays untouched -------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("-h")]
    [InlineData("--help")]
    public void Rules_Prints_Its_Usage_On_Help_And_Creates_No_Store(string flag)
    {
        var path = TempPath($"er-{flag}.json");

        var (output, error, code) = RunCli(() => RulesCommand.Run(["rules", flag], Binary, null, path));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} rules list", output);
        Assert.DoesNotContain("observe on|off", output); // the capture subcommands are retired (#353) — every remaining subverb is still named
        Assert.DoesNotContain("add-from-capture", output);
        Assert.DoesNotContain("--group", output);
        Assert.DoesNotContain("domain rules:", output); // a bare list prints state — none did
        Assert.Equal("", error);
        Assert.False(File.Exists(path));
    }

    // #361: the access-rules and port-forwards commands left with the per-peer rules and the relay — the dispatch has
    // no case for them, so their args fall through to start-up handling exactly like any unknown command. With an
    // instance ahead of the single-instance gate the run stops at "already running" (exit 1, the ClientHostCliTests
    // bare-run proof) instead of ever reaching a command — and a dispatched command would have exited before the gate.
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("access-rules")]
    [InlineData("port-forwards")]
    public async Task Retired_Store_Commands_Are_Unknown_And_Fall_Through_Usage_Dispatch(string command)
    {
        using var owner = new UnixInstanceChannel();
        owner.TryBind(); // the default per-user channel; if a real client owns it, RunAsync still finds a non-owner and the asserts hold

        var (output, error, code) = await RunCliAsync(() => ClientHost.RunAsync([command, "list"], new ClientHostOptions(Binary, CliUsage.For(Binary, "idnet mesh client for test", includeRun: false), new RefusingPlatform())));

        Assert.Equal(1, code);
        Assert.DoesNotContain($"usage: {Binary} {command}", output); // no command usage was printed — there is no command
        Assert.Contains("already running", error);
        Assert.DoesNotContain(command, output); // the help text the fall-through could print names no such command either
    }

    /// <summary>A platform no fall-through run may reach: every member refuses by name, so the asserts above passing IS
    /// the proof the run stopped at the instance gate before anything OS-facing (the same stand-in ClientHostCliTests uses).</summary>
    private sealed class RefusingPlatform : IClientPlatform
    {
        public string Name => "test";
        public void CleanupRouting() => throw new PlatformNotSupportedException("an unknown-command test must not touch routing");
        public bool RoutingLeftoversPresent() => throw new PlatformNotSupportedException();
        public ITun CreateTun() => throw new PlatformNotSupportedException("an unknown-command test must not open a TUN");
        public void ConfigureInterface(string iface, System.Net.IPAddress ip, string subnet, System.Net.IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new PlatformNotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public string? ExitNodeUnsupported => "test platform";
        public void SetupExitNodeNat() => throw new PlatformNotSupportedException();
        public void SetupDnsRedirect(int localPort, System.Net.IPAddress? serverAddress = null) => throw new PlatformNotSupportedException();
        public void TeardownDnsRedirect() => throw new PlatformNotSupportedException();
        public string? LocalExitUnsupported => "test platform";
        public void SetupLocalExitBase(TunnelRouting routing) => throw new PlatformNotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void RemoveGlobalTunnelDefault() => throw new PlatformNotSupportedException();
        public void AddDirectRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void AddTunnelRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void RemoveDirectRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void RemoveTunnelRoute(System.Net.IPAddress destination) => throw new PlatformNotSupportedException();
        public void AddTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) => throw new PlatformNotSupportedException();
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new PlatformNotSupportedException();
    }
}
