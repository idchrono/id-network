using IdNet.Client.App;
using IdNet.Client.Cli;
using IdNet.Client.Platform;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client task 01 — the <c>-h</c> command table of <see cref="CliUsage"/> is honest:
/// every dispatched command is listed with its real subverbs and required flags (the one <c>rules</c> table owns
/// routing.json (plan one-routing-table #283); #361: the retired <c>access-rules</c>/<c>port-forwards</c> rows are
/// gone with the commands — the table names no command the dispatch does not have),
/// removed route modes are gone, the new one-shot session commands appear with the status-echo vs doctor-suite
/// distinction, token acquisition reads flag/env/token-file, and the Linux-only <c>run</c> row is toggled per
/// platform. The pinned table is then printed for real through <see cref="ClientHost.RunAsync"/> with the
/// <c>-h</c>/<c>--help</c> arguments — the same path the binary takes.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class CliUsageTests
{
    private const string Binary = "idnet-client-linux";
    private const string Tagline = "idnet mesh client for Linux";
    private static readonly string Usage = CliUsage.For(Binary, Tagline, includeRun: true);

    // ---- criterion 1: the pinned command table ------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_Names_No_Retired_Store_Command()
    {
        // #361: the access rules and the port forwards left end to end — the help table carries no row for either
        // command any more (the dispatch has no case for them; CliHelpTests pins the fall-through).
        Assert.DoesNotContain("access-rules", Usage);
        Assert.DoesNotContain("port-forwards", Usage);
        Assert.Null(CmdLine("access-rules"));
        Assert.Null(CmdLine("port-forwards"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_Keeps_The_One_Rules_Table_Self_Contained()
    {
        // Plan one-routing-table #283: ONE command owns the file — the old exit-rules/internet-filter rows are gone.
        var block = Block("rules");

        Assert.Contains("add <app|domain|ip> <match> <local|block|gateway[:nodeId]> [--before ruleId]", block);
        Assert.Contains("move <ruleId> up|down|before <targetId>", block);
        Assert.Contains("test [--app id] [--domain name] [--ip addr]", block);
        Assert.DoesNotContain("observe on|off", block); // the capture subcommands are retired (#353)
        Assert.DoesNotContain("add-from-capture", block);
        Assert.DoesNotContain("exit-rules", Usage);
        Assert.DoesNotContain("internet-filter", Usage);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_Lists_The_OneShot_Session_Commands()
    {
        // Task 03 implements them; the table already carries them — a command with no row is a command that does not exist.
        Assert.NotNull(CmdLine("status"));
        Assert.NotNull(CmdLine("connect [profile-name]"));
        Assert.NotNull(CmdLine("disconnect"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_Keeps_Status_A_Pure_Echo_And_Doctor_The_Active_Suite()
    {
        // The plan's risk note: status overlaps doctor — each line must tell echo from active checks.
        Assert.Contains("pure state echo", Block("status"));
        Assert.Contains("doctor", Block("status"));
        Assert.Contains("ACTIVE connectivity checklist suite", Block("doctor"));
        Assert.Contains("status only", Block("doctor")); // doctor says what status does NOT do
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_Phrases_The_Web_Token_As_Flag_Env_Or_Token_File()
    {
        // Task 04 persists the generated token to <config dir>/web-token — "token printed at start" would go stale.
        // `peers` documents all three sources; `doctor` defers to it, the Options block repeats the resolution order.
        var block = Block("peers");
        Assert.Contains("--web-token", block);
        Assert.Contains("$IDNET_WEB_TOKEN", block);
        Assert.Contains("<config dir>/web-token", block);
        Assert.Contains("port/token as for peers", Block("doctor"));
        Assert.Contains("--web-token TOKEN", Usage);
        Assert.Contains("<config dir>/web-token", Usage.Split("--web-token TOKEN")[1]); // the option line itself names env + token file
        Assert.DoesNotContain("token printed at start", Usage);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_Names_The_One_Shot_Web_Host_Flag()
    {
        // #447: the one-shot target resolves --web-host > the token file's URL line > 127.0.0.1 — the table's
        // one-shot row names the host flag beside the port and token flags it joins.
        Assert.Contains("peers [--web-port N] [--web-host IP] [--web-token T]", Usage);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Run_Row_Is_Toggled_Per_Platform_And_Rows_Carry_The_Binary_Name()
    {
        Assert.Contains("run <desktop-id> [-- cmd args]", Usage); // Linux dispatches `run` (Program.cs)

        var other = CliUsage.For("idnet-client-mac", "idnet mesh client for macOS", includeRun: false);
        Assert.DoesNotContain("run <desktop-id>", other);
        Assert.StartsWith("idnet-client-mac — idnet mesh client for macOS", other);
        Assert.Contains("  idnet-client-mac status", other); // every command row names the binary it belongs to
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Usage_Keeps_The_Options_Block_And_The_Privileges_Footer()
    {
        Assert.Contains("cleanup-routing", Usage);
        Assert.Contains("--config FILE|URL", Usage);
        Assert.Contains("--web [PORT]", Usage);
        Assert.Contains("--web-host HOST", Usage);
        Assert.Contains("--exit-node", Usage);
        Assert.Contains("--auto-update ON|OFF", Usage);
        Assert.Contains("--transport UDP|TCP", Usage);
        Assert.Contains("--log-level LEVEL", Usage);
        Assert.Contains("-v, --version", Usage);
        Assert.Contains("-h, --help", Usage);
        Assert.Contains("Needs root or CAP_NET_ADMIN (TUN + routing): run with sudo, or `setcap cap_net_admin+ep` the binary.", Usage);
    }

    // ---- criteria 2+3: the binary prints that table for -h/--help -------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("-h")]
    [InlineData("--help")]
    public async Task Help_Prints_The_Command_Table_And_Exits_Zero(string flag)
    {
        // The real entry point with the text idnet-client-linux's Program.cs passes into ClientHostOptions.
        var (@out, _, code) = await RunHostAsync(new ClientHostOptions(Binary, Usage, new UsagePlatform()), flag);

        Assert.Equal(0, code);
        Assert.Contains(Usage, @out); // the whole table, header to footer
        Assert.DoesNotContain("access-rules", @out); // #361: the retired commands' rows are gone from the printed table too
        Assert.DoesNotContain("port-forwards", @out);
        Assert.Contains("Needs root or CAP_NET_ADMIN", @out); // Options + footer survive the rebuild
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    /// <summary>The command's table block: its own row plus the sub-verb/continuation rows under it (up to the next
    /// command row) — the table section a reader associates with the command.</summary>
    private static string Block(string command)
    {
        var lines = Usage.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var start = Array.FindIndex(lines, l => l.TrimStart().StartsWith($"{Binary} {command}", StringComparison.Ordinal));
        Assert.True(start >= 0, $"no '{command}' row in the usage table:\n{Usage}");
        var end = start + 1;
        while (end < lines.Length && lines[end].StartsWith("      ") && lines[end].Trim().Length > 0)
        {
            end++;
        }
        return string.Join("\n", lines[start..end]);
    }

    private static string? CmdLine(string command) =>
        Usage.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.TrimStart().StartsWith($"{Binary} {command} ", StringComparison.Ordinal));

    private static async Task<(string Out, string Error, int Code)> RunHostAsync(ClientHostOptions o, params string[] args)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = await ClientHost.RunAsync(args, o);
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    /// <summary>A platform the usage tests must never reach: every kernel-touching member refuses by name, so a help
    /// path that touched anything OS-facing fails the test instead of simulating it.</summary>
    private sealed class UsagePlatform : IClientPlatform
    {
        public string Name => "test";
        public void CleanupRouting() => throw new PlatformNotSupportedException("a help test must not touch routing");
        public bool RoutingLeftoversPresent() => throw new PlatformNotSupportedException();
        public ITun CreateTun() => throw new PlatformNotSupportedException("a help test must not open a TUN");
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
