using System.Text.RegularExpressions;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan manage-running-client task 06 — the start warnings and <c>--version --verbose</c>. The capability
/// and exposure lines are pinned at their pure halves (probe decision, wording, the one-line rule) because the real
/// root-vs-setcap-vs-unprivileged starts and a real 0.0.0.0 bind are machine-state manual checks; the version
/// surface runs through the real <see cref="ClientHost.RunAsync"/> dispatch with the Console captured (the version
/// case exits before any binding, so hosting it here is safe). Serialized in engine-shared: like
/// <c>ClientHostCliTests</c> this captures the process-wide Console and redirects <see cref="ConfigPaths"/>.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class StartupWarningsTests : IDisposable
{
    private const string Binary = "idnet-client-test";
    private const string Usage = "idnet-client-test  start: profiles + web UI | cleanup-routing | -h | -v";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-start-warn-").FullName;
    private readonly string? _prevConfigDir = ConfigPaths.OverrideDirectory;

    public void Dispose()
    {
        ConfigPaths.OverrideDirectory = _prevConfigDir;
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    /// <summary>Runs the host dispatch with the process-wide Console captured. AppLog mirrors every Info+ line to
    /// Console.Error process-wide (the journald shape), so under a parallel suite a SIBLING test's log line can land
    /// in this window (issue #628: an "update: downloaded + hash-verified" Info line from a parallel update test broke
    /// the version surface's byte-exact empty-stderr claim). The mirror lines are the ring's own "HH:mm:ss.fff message"
    /// render and the host dispatch never writes that shape to stderr, so the capture drops them and keeps everything
    /// else byte-exact: the version surface's own stderr claim is asserted against the host's output, not the
    /// process's log mirror.</summary>
    private static async Task<(string Out, string Error, int Code)> RunHostAsync(params string[] args)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = await ClientHost.RunAsync(args, new ClientHostOptions(Binary, Usage, NoClientPlatform.Instance));
            return (@out.ToString(), DropLogMirrorLines(err.ToString()), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    /// <summary>The AppLog stderr-mirror line shape: the ring's legacy "HH:mm:ss.fff message" render (AppLog.Log).</summary>
    private static readonly Regex LogMirrorLine = new(@"^\d{2}:\d{2}:\d{2}\.\d{3} ", RegexOptions.CultureInvariant);

    /// <summary>Removes the process-wide AppLog stderr-mirror lines from a captured stderr — a sibling test's log
    /// landing in the capture window is the process's noise, not this dispatch's output.</summary>
    private static string DropLogMirrorLines(string error) =>
        string.Join("\n", error.Split('\n').Where(l => !LogMirrorLine.IsMatch(l)));

    // ---- AC 1: the capability probe decision and the exact one line ----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capability_Decision_Follows_Root_Or_Effective_NetAdmin()
    {
        Assert.True(StartupWarnings.HasTunCapability(0, false)); // root without any capability still opens a TUN
        Assert.True(StartupWarnings.HasTunCapability(1000, true)); // the setcap cap_net_admin+ep install shape
        Assert.False(StartupWarnings.HasTunCapability(1000, false)); // the plain unprivileged user
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Capability_Line_Prints_Only_With_The_Web_Ui_Running_And_No_Capability()
    {
        var line = StartupWarnings.CapabilityWarningFor(canGetTun: false, webRunning: true);

        Assert.Equal("web UI will run but connect needs root or CAP_NET_ADMIN — sudo or setcap", line); // the plan's wording, verbatim
        Assert.DoesNotContain('\n', line!); // exactly one line
        Assert.Null(StartupWarnings.CapabilityWarningFor(canGetTun: true, webRunning: true)); // root/capable → no line
        Assert.Null(StartupWarnings.CapabilityWarningFor(canGetTun: false, webRunning: false)); // --web off → the line's premise is false
    }

    // ---- AC 2: the exposure decision -----------------------------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("0.0.0.0")] // the AC's --web-host 0.0.0.0
    [InlineData("::")] // bind-any, IPv6
    [InlineData("10.0.0.5")] // a routable address
    public void Exposure_Line_Names_The_Host_And_The_Token_Guard(string host)
    {
        var line = StartupWarnings.ExposureWarningFor(host);

        Assert.NotNull(line);
        Assert.Contains(host, line);
        Assert.Contains("exposed on the network", line);
        Assert.Contains("token guards it", line);
        Assert.DoesNotContain('\n', line!);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.53.53")] // loopback beyond .1 stays quiet — any 127/8
    [InlineData("::1")]
    public void Loopback_Binds_Print_No_Exposure_Line(string host)
    {
        Assert.Null(StartupWarnings.ExposureWarningFor(host));
    }

    // ---- AC 3: the version surface through the real dispatch ------------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("-v")]
    [InlineData("--version")]
    public async Task Bare_Version_Stays_One_Line(string flag)
    {
        var (output, error, code) = await RunHostAsync(flag);

        Assert.Equal(0, code);
        Assert.Equal($"{Binary} v{AppVersion.Current}\n", output); // byte-identical: one line, no verbose block
        Assert.Equal("", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Version_Verbose_Prints_Version_Config_Dir_Uid_Cgroup_And_Transport()
    {
        ConfigPaths.OverrideDirectory = _dir; // redirects BOTH reported config dir and the routing.json read
        using (var seed = new RoutingSettings(RoutingSettings.DefaultPath))
        {
            Assert.Null(seed.SetTransport("tcp")); // the transport line must echo the real store
        }

        var (output, error, code) = await RunHostAsync("--version", "--verbose");

        Assert.Equal(0, code);
        var lines = output.TrimEnd('\n').Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.Equal($"{Binary} v{AppVersion.Current}", lines[0]); // same version line bare -v prints
        Assert.Equal($"config dir: {_dir}", lines[1]);
        Assert.Matches(@"^uid: (\d+|n/a)$", lines[2]); // the live uid — this machine's value is a manual check
        Assert.Matches(@"^cgroup v2: (yes|no)$", lines[3]); // the live /sys/fs/cgroup probe — same machine check
        Assert.Equal("transport: tcp", lines[4]);
        Assert.Equal("", error);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Version_Verbose_Reads_Absent_Routing_As_Udp()
    {
        ConfigPaths.OverrideDirectory = _dir; // no routing.json at all — the same default the connect path sees

        var (output, _, code) = await RunHostAsync("--version", "--verbose");

        Assert.Equal(0, code);
        Assert.Contains("transport: udp\n", output);
    }
}
