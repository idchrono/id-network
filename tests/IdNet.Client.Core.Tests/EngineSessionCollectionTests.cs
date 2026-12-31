using System.Text.RegularExpressions;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #617 step 4 / AC: the structural assertion over the engine-session split's collection membership.
/// The old single <c>engine-session</c> collection serialized 40 classes; the inventory of what they ACTUALLY share
/// process-wide splits them into two lanes plus one free class:
/// <list type="bullet">
/// <item><description><c>engine-shared</c> — every class that touches a process-wide client static: the AppLog
/// surface (ring reads/counts, the level switch, the unobserved-task hook/store ClientHost installs, the
/// "routing rules inert" domain-row lines), the <c>ConfigPaths</c> override, the shared <c>Console</c>, or the
/// Windows ACL / <c>ServiceRuntime</c> seams. xUnit allows ONE collection per test class (CS0579), and these
/// states are transitively connected — the CLI classes share several at once (a ConfigPaths swapper that also
/// captures the Console and runs ClientHost.RunAsync) — so the lane holds the whole connected component, the old
/// <c>config-paths</c> collection folded in.</description></item>
/// <item><description><c>engine-session</c> — the engine-only lane: classes that run a real Engine/DesktopApp
/// session but share NO process-wide static (verified signal-free), kept in the lane the original collection's
/// engine discipline asked for.</description></item>
/// <item><description>no collection — a class that neither shares a static nor runs a session (StatsTests: its
/// engines are built for property reads and never started).</description></item>
/// </list>
/// A mis-split (a class serialized for state it does not touch, or a state-touching class left unserialized) fails
/// this test over the static-state signals above — the AppLog/UnobservedTaskLogging/ClientHost.RunAsync/
/// RouteMatchKind.Domain surface, the <c>ConfigPaths</c> override, <c>Console.SetOut/SetError</c> and the ACL/
/// ServiceRuntime seams. Known limitation: the guard sees static-state USE, not AppLog EMISSION — a class whose
/// engine WRITES lines a parallel reader asserts on would pollute that reader's window without tripping any signal
/// checked here. <see cref="LinkJournalEmitters"/> names the emitters of the control-link journal lines and rides
/// them in <c>engine-shared</c> with the readers that order them, so the one known emission contamination (#639,
/// ControlLinkLossOverlayTests' flaps vs ReconnectFailureJournalTests' first-match ordering) is serialized; a NEW
/// emitter still needs naming here until emission becomes a detectable signal.</summary>
public sealed class EngineSessionCollectionTests
{
    private const string Shared = "engine-shared";
    private const string Session = "engine-session";

    /// <summary>The classes the old single <c>engine-session</c> collection serialized, plus the old
    /// <c>config-paths</c> collection's members (folded into <c>engine-shared</c>) — the completeness direction
    /// below recomputes each one's lane from its source and pins it.</summary>
    private static readonly string[] FormerMembers =
    [
        // the old engine-session's 40
        "AndroidDnsObservationTests", "AppLogFileLoggingTests", "CleanupRoutingCommandTests", "ClientDnsModesTests",
        "ClientHostCliTests", "ClientLogLevelCleanArchiveTests", "CliHelpTests", "CliOptionsStrictTests", "CliRulesTests",
        "CliUsageTests", "ControlLinkLossOverlayTests", "DesiredConnectionSupervisorTests", "DesktopAlwaysSealedTests",
        "DesktopOffMeshTriggerTests", "DisconnectStateFrameTests", "DnsWishIntegrationTests", "EngineConnectFailureTests",
        "EngineReconnectCancellationTests", "EngineSetupCancellationTests", "ExitNatTeardownTests", "ExitNodeAdvertiseTests",
        "ExitRoleStateTests", "FullTunnelEngineTests", "LeakGuardLifecycleTests", "LegacyRuleFilesTests", "MacNetworkMonitorTests",
        "ManageCliTests", "OneShotTokenFallbackTests", "ReconnectFailureJournalTests", "ReleaseManifestToolTests",
        "RoutingDnsEgressTests", "ServiceModeBootstrapTests", "ServiceStartRoutingDrainTests", "ShutdownTeardownCompletionTests",
        "StartupWarningsTests", "StatsTests", "TestPortsTests", "UnixTokenFileTests", "UnobservedTaskHookTests",
        "UpdateServiceOffMeshTests",
        // the old config-paths collection's other members (folded into engine-shared by the split)
        "ConfigPathsTests", "WindowsSecretAclTests", "ServiceInstallWindowsTests", "OpenWrtPlatformTests",
        "SelfUpdateInstallTests", "OpenWrtGatewayTests",
    ];

    /// <summary>The process-wide client statics, as source signals over the comment-stripped file: the AppLog
    /// surface (ring reads, the level switch, the hook ClientHost installs, the domain-row lines whose "routing
    /// rules inert" warning its readers count), the ConfigPaths override, the shared Console, and the Windows
    /// ACL / ServiceRuntime seams.</summary>
    private static readonly Regex[] StaticSignals =
    [
        new(@"AppLog\.|UnobservedTaskLogging\.|ClientHost\.RunAsync|RouteMatchKind\.Domain", RegexOptions.CultureInvariant),
        new(@"ConfigPaths\.", RegexOptions.CultureInvariant),
        new(@"Console\.(SetOut|SetError)", RegexOptions.CultureInvariant),
        new(@"InstallDirApplierOverride|ServiceRuntime\.IsServiceMode", RegexOptions.CultureInvariant),
    ];

    /// <summary>A class that really runs an Engine/DesktopApp session (the engine-only lane's discipline).</summary>
    private static readonly Regex RunsEngine = new(
        @"TestClientApp\.Create\(|\.Connect\(|\.StartAsync\(|RequestConnect|fx\.Node\(|MeshServerFixture\.Create", RegexOptions.CultureInvariant);

    /// <summary>Classes that touch no process-wide static but whose ENGINE emits the control-link journal lines
    /// ("control link lost (…) / control reconnect attempt #N failed — … / control link restored after …") into the
    /// shared AppLog ring — the exact lines <c>ReconnectFailureJournalTests</c> (engine-shared) orders by first-match
    /// over the ring. The static signals above see USE, not EMISSION; an emitter left in engine-session runs in
    /// parallel with a reader and, under load, its lines land inside the reader's outage window and break the
    /// ordering claim (#639). Each emitter therefore rides engine-shared — serialized with the readers — for the
    /// emission it cannot avoid, not for a static it touches.</summary>
    private static readonly string[] LinkJournalEmitters =
    [
        "ControlLinkLossOverlayTests", // drives a real Engine through server-killed flap cycles — the #639 contaminator
    ];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Every_Engine_Collection_Member_Shows_The_State_Its_Collection_Names()
    {
        var violations = new List<string>();
        foreach (var file in TestSourceScanner.EnumerateTestSources())
        {
            var name = TestSourceScanner.NameOf(file);
            var className = Path.GetFileNameWithoutExtension(name); // LinkJournalEmitters names classes, as FormerMembers does
            var source = File.ReadAllText(file);
            var code = TestSourceScanner.StripComments(source);
            var memberships = MembershipsOf(source);
            foreach (var collection in memberships)
            {
                var touchesStatic = StaticSignals.Any(s => s.IsMatch(code));
                if (collection == Shared)
                {
                    if (!touchesStatic && !LinkJournalEmitters.Contains(className))
                    {
                        violations.Add($"{name}: in {Shared} but touches no process-wide client static");
                    }
                }
                else if (collection == Session)
                {
                    if (touchesStatic)
                    {
                        violations.Add($"{name}: in {Session} but touches a process-wide static — belongs in {Shared}");
                    }
                    if (LinkJournalEmitters.Contains(className))
                    {
                        violations.Add($"{name}: in {Session} but its engine emits the control-link journal lines a {Shared} reader orders — belongs in {Shared}");
                    }
                    if (!RunsEngine.IsMatch(code))
                    {
                        violations.Add($"{name}: in {Session} but runs no Engine/DesktopApp session");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, "engine collection membership does not match the state each collection names:\n" + string.Join("\n", violations));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Former_Members_Each_Land_In_Exactly_The_Lane_Their_State_Names()
    {
        var byFile = TestSourceScanner.EnumerateTestSources()
            .GroupBy(TestSourceScanner.NameOf)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var violations = new List<string>();
        foreach (var former in FormerMembers)
        {
            var file = byFile.TryGetValue(former + ".cs", out var f) ? f : null;
            Assert.NotNull(file); // every former member is still a test source
            var source = File.ReadAllText(file!);
            var code = TestSourceScanner.StripComments(source);

            // The expected lane: engine-shared when the class touches ANY process-wide static OR its engine emits
            // the control-link journal lines a shared reader orders; else the engine-only lane when it runs a
            // session; else no collection at all.
            var expected = StaticSignals.Any(s => s.IsMatch(code)) || LinkJournalEmitters.Contains(former)
                ? Shared
                : RunsEngine.IsMatch(code) ? Session
                : null;

            var actual = MembershipsOf(source).FirstOrDefault();
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                violations.Add($"{former}.cs: expected lane [{expected ?? "none"}], actual [{actual ?? "none"}]");
            }
        }

        Assert.True(violations.Count == 0, "the engine-session split's membership drifted from the state inventory:\n" + string.Join("\n", violations));
    }

    /// <summary>The collections a test source file names via <c>[Collection("…")]</c> (file-level: a file's
    /// attribute-carrying class(es) are the unit the split tracks).</summary>
    private static List<string> MembershipsOf(string source)
    {
        var code = TestSourceScanner.StripComments(source);
        return Regex.Matches(code, @"\[Collection\(""([a-z-]+)""\)\]")
            .Select(m => m.Groups[1].Value)
            .Where(n => n is Shared or Session)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
    }
}
