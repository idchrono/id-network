using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.Cli;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client task 02 — <c>-h</c>/<c>--help</c> short-circuits the one-shot subcommands:
/// each prints its own usage and performs no action. Driven through the real command entry points
/// (<see cref="PeersCommand"/> et al., which <c>ClientHost</c> dispatches to verbatim), Console captured like
/// <c>ClientHostCliTests</c>. The no-action proof: peers/doctor run against a CLOSED loopback port (running the
/// action would exit 1 with "cannot reach"), the store commands run against a temp store path that must stay
/// uncreated and print no state. Serialized in engine-session: this captures the process-wide Console.</summary>
[Collection("engine-session")]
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

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Peers_Prints_Its_Usage_On_Help_Without_Reaching_The_Web_Ui(string flag)
    {
        // --web-port rides AFTER the help flag: were the short-circuit gone, it would parse fine and the GET to the
        // closed port would exit 1 with "cannot reach" — exit 0 here proves the action never ran.
        var closed = ClosedPort();

        var (output, error, code) = await RunCliAsync(() => PeersCommand.RunAsync(["peers", flag, "--web-port", closed.ToString()], Binary));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} peers [--web-port N] [--web-token T | $IDNET_WEB_TOKEN]", output);
        Assert.Contains("mesh peers", output); // says what the command does, not just the flags
        Assert.Equal("", error);
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Doctor_Prints_Its_Usage_On_Help_Without_Running_The_Checks(string flag)
    {
        var closed = ClosedPort();

        var (output, error, code) = await RunCliAsync(() => DiagCommand.RunAsync(["doctor", flag, "--web-port", closed.ToString()], Binary));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} doctor [--web-port N] [--web-token T | $IDNET_WEB_TOKEN] [--json]", output);
        Assert.Contains("checklist", output); // says what the command does
        Assert.Equal("", error);
    }

    // ---- AC 1: the store commands print usage on -h/--help against a store path that stays untouched -------------

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public void RouteMode_Prints_Its_Usage_On_Help_And_Creates_No_Store(string flag)
    {
        var path = TempPath($"rm-{flag}.json");

        var (output, error, code) = RunCli(() => RouteModeCommand.Run(["route-mode", flag], Binary, path));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} route-mode [full|mesh]", output);
        Assert.DoesNotContain("route mode: ", output); // a bare list prints the live mode — none did
        Assert.Equal("", error);
        Assert.False(File.Exists(path)); // the store was never opened
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public void AccessRules_Prints_Its_Usage_On_Help_And_Creates_No_Store(string flag)
    {
        var path = TempPath($"ar-{flag}.json");

        var (output, error, code) = RunCli(() => AccessRulesCommand.Run(["access-rules", flag], Binary, path));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} access-rules list | add <nodeId|*> allow|block [--ports 22,80-90] | remove <ruleId|nodeId>", output);
        Assert.DoesNotContain("no access rules", output); // a bare list prints state — none did
        Assert.Equal("", error);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public void ExitRules_Prints_Its_Usage_On_Help_And_Creates_No_Store(string flag)
    {
        var path = TempPath($"er-{flag}.json");

        var (output, error, code) = RunCli(() => ExitRulesCommand.Run(["exit-rules", flag], Binary, path));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} exit-rules list | add <nodeId>", output);
        Assert.Contains("add-from-capture <nodeId> --group <name> [--all|--domain a,b]", output); // every subverb is named
        Assert.DoesNotContain("domain rules:", output); // a bare list prints state — none did
        Assert.Equal("", error);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public void PortForwards_Prints_Its_Usage_On_Help_And_Creates_No_Store(string flag)
    {
        var path = TempPath($"pf-{flag}.json");

        var (output, error, code) = RunCli(() => PortForwardsCommand.Run(["port-forwards", flag], Binary, path));

        Assert.Equal(0, code);
        Assert.Contains($"usage: {Binary} port-forwards list | add <listenPort> <targetIp> <targetPort> | update <id>", output);
        Assert.DoesNotContain("no port forwards", output); // a bare list prints state — none did
        Assert.Equal("", error);
        Assert.False(File.Exists(path));
    }

    // ---- AC 2: the idempotent add-from-capture no-op counts the domains with no stray '$' -------------------------

    [Fact]
    public void ExitRules_AddFromCapture_Idempotent_Rerun_Counts_Domains_Without_A_Dollar_Sign()
    {
        // The capture file lives at CapturedDomainsFile.DefaultPath — redirected through the Android seam
        // (ConfigPaths.OverrideDirectory), the ConfigPathsTests save/restore pattern, so the real config dir is untouched.
        var prev = ConfigPaths.OverrideDirectory;
        try
        {
            ConfigPaths.OverrideDirectory = _dir;
            CapturedDomainsFile.Write(CapturedDomainsFile.DefaultPath,
            [
                new IpDomainMap.CapturedDomain("one.example", 3, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow),
                new IpDomainMap.CapturedDomain("two.example", 1, DateTime.UtcNow, DateTime.UtcNow),
            ]);

            var routing = TempPath("routing-add-from-capture.json");
            using (var seed = new RoutingSettings(routing))
            {
                Assert.Null(seed.SetExitNodes(null, [], [new ExitNodeGroup("Batch", "gw-1")])); // the group the adds join
            }

            var (firstOut, _, firstCode) = RunCli(() => ExitRulesCommand.Run(["exit-rules", "add-from-capture", "gw-1", "--group", "Batch", "--all"], Binary, routing));
            Assert.Equal(0, firstCode);
            Assert.Contains("+2 rule(s)", firstOut); // both captured domains became rules

            var (secondOut, _, secondCode) = RunCli(() => ExitRulesCommand.Run(["exit-rules", "add-from-capture", "gw-1", "--group", "Batch", "--all"], Binary, routing));
            Assert.Equal(0, secondCode); // an idempotent no-op re-run is still success
            var line = Assert.Single(secondOut.Split('\n'), l => l.StartsWith("nothing to add", StringComparison.Ordinal));
            Assert.Contains("all 2 selected domain(s)", line); // the count reads as a count…
            Assert.DoesNotContain("$", line); // …not "$2" — the literal '$' before {res.Skipped} is gone
        }
        finally
        {
            ConfigPaths.OverrideDirectory = prev;
        }
    }
}
