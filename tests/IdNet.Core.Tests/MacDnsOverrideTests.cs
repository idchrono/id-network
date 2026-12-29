using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The pure data + seam-driven flows of the macOS network-service DNS override (spec #322): the default-route and
/// service-order parsers, the command lines as pinned data, the <c>-getdnsservers</c> answer parsing (including the
/// "There aren't any DNS Servers set…" shape), the state-file round-trip + 0600 mode, and the install / reapply / remove
/// sequencing over the exec seam. No test runs <c>networksetup</c>, <c>route</c>, <c>dscacheutil</c> or
/// <c>killall</c>, and no test touches a real network service: <see cref="MacDnsOverride.ExecOverride"/> is the whole
/// boundary, exactly like the Windows twin's exec seam.</summary>
public class MacDnsOverrideTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "idnet-macdnstests-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Override_Targets_Port_Fifty_Three_Because_A_Service_Dns_List_Has_No_Ports() =>
        Assert.Equal(53, MacDnsOverride.OverridePort); // apps always ask <server>:53 — a service's DNS list has no port field

    // ---- the default-route + service-order reads (pure) ---------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Default_Route_Interface_Is_Read_From_Its_Own_Line()
    {
        Assert.Equal("en0", MacDnsOverride.ParseDefaultRouteInterface(
            """
               route to: default
            destination: default
                   mask: default
                gateway: 192.168.1.1
              interface: en0
                  flags: <UP,GATEWAY,DONE,STATIC,PRCLONING>
            """));

        Assert.Null(MacDnsOverride.ParseDefaultRouteInterface("route: writing to routing socket: not in table")); // no default route: offline host
        Assert.Null(MacDnsOverride.ParseDefaultRouteInterface(""));                                                 // an empty answer is "no route" too
        Assert.Null(MacDnsOverride.ParseDefaultRouteInterface("interface:   "));                                    // a line without a device names nothing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Service_Order_Pairs_Names_With_Devices_And_Marks_Disabled_Services()
    {
        var entries = MacDnsOverride.ParseServiceOrder(
            """
            An asterisk (*) denotes that a network service is disabled.
            (1) Wi-Fi
            (Hardware Port: Wi-Fi, Device: en0)

            (2) USB 10/100/1000 LAN
            (Hardware Port: USB 10/100/1000 LAN, Device: en5)

            (*) Thunderbolt Bridge
            (Hardware Port: Thunderbolt Bridge, Device: bridge0)
            """);

        Assert.Equal(
            [new MacDnsOverride.ServiceEntry("Wi-Fi", "en0", true), new MacDnsOverride.ServiceEntry("USB 10/100/1000 LAN", "en5", true), new MacDnsOverride.ServiceEntry("Thunderbolt Bridge", "bridge0", false)],
            entries);

        Assert.Equal("Wi-Fi", MacDnsOverride.SelectServiceForDevice(entries, "en0"));   // the device behind the default route…
        Assert.Equal("USB 10/100/1000 LAN", MacDnsOverride.SelectServiceForDevice(entries, "en5")); // …maps to its enabled service, spaces and all
        Assert.Null(MacDnsOverride.SelectServiceForDevice(entries, "bridge0"));        // a DISABLED service is never an override target — the system resolver does not use it
        Assert.Null(MacDnsOverride.SelectServiceForDevice(entries, "utun3"));          // utun-only / offline: no service, nothing to override
        Assert.Null(MacDnsOverride.SelectServiceForDevice(entries, null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Service_Without_A_Hardware_Line_Is_Dropped()
    {
        var entries = MacDnsOverride.ParseServiceOrder("(1) Wi-Fi\n(2) Ethernet\n(Hardware Port: Ethernet, Device: en1)\n");

        Assert.Equal([new MacDnsOverride.ServiceEntry("Ethernet", "en1", true)], entries); // the unpaired name can never be matched to a device
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Dns_Server_Answer_Parses_The_No_Servers_Sentence_As_An_Empty_List()
    {
        Assert.True(MacDnsOverride.TryParseDnsServers("There aren't any DNS Servers set on Wi-Fi.\n", out var empty));
        Assert.Empty(empty); // no static servers: restore is "Empty" — NOT an empty static list, which the tool rejects

        Assert.True(MacDnsOverride.TryParseDnsServers("", out var blank));
        Assert.Empty(blank); // an empty answer is the same "nothing static" shape

        Assert.True(MacDnsOverride.TryParseDnsServers("1.1.1.1\n8.8.8.8\n", out var servers));
        Assert.Equal(["1.1.1.1", "8.8.8.8"], servers); // order preserved — restore writes it back list-for-list

        Assert.False(MacDnsOverride.TryParseDnsServers("Wi-Fi is not a recognized network service.", out var unrecognized));
        Assert.Empty(unrecognized); // a tool sentence must never be recorded as "the original server list"
    }

    // ---- the command lines: pinned data -------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Tool_Command_Lines_Are_Pinned()
    {
        Assert.Equal("-n get default", MacDnsOverride.DefaultRouteArguments);                 // numeric output: a dead gateway must not trigger a reverse lookup
        Assert.Equal("-listnetworkserviceorder", MacDnsOverride.ListServiceOrderArguments); // one dash — the tool's own spelling

        Assert.Equal("-getdnsservers \"Wi-Fi\"", MacDnsOverride.GetDnsArguments("Wi-Fi"));
        Assert.Equal("-setdnsservers \"Wi-Fi\" 127.0.0.1", MacDnsOverride.SetDnsArguments("Wi-Fi", ["127.0.0.1"]));
        Assert.Equal("-setdnsservers \"USB 10/100/1000 LAN\" 8.8.8.8 9.9.9.9", MacDnsOverride.SetDnsArguments("USB 10/100/1000 LAN", ["8.8.8.8", "9.9.9.9"])); // spaces survive inside the quoted name, list order preserved
        Assert.Equal("-setdnsservers \"Wi-Fi\" Empty", MacDnsOverride.SetDnsArguments("Wi-Fi", [])); // the empty restore — hand the service back to automatic DNS

        Assert.Equal([("dscacheutil", "-flushcache"), ("killall", "-HUP mDNSResponder")], MacDnsOverride.FlushCommands); // both best effort: a host without them must never fail an install
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Quoted_Service_Name_Survives_The_Runner_Tokenizer()
    {
        Assert.Equal(["-setdnsservers", "USB 10/100/1000 LAN", "127.0.0.1"], MacDnsOverride.SplitCommandLine(MacDnsOverride.SetDnsArguments("USB 10/100/1000 LAN", ["127.0.0.1"])));
        Assert.Equal(["-getdnsservers", "Wi-Fi"], MacDnsOverride.SplitCommandLine(MacDnsOverride.GetDnsArguments("Wi-Fi")));
    }

    // ---- the state file (crash-recovery memory) -----------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_State_File_Round_Trips_The_Pinned_Json_Shape()
    {
        var json = MacDnsOverride.SerializeState(new MacDnsOverride.State(
            [new MacDnsOverride.ServiceSnapshot("Wi-Fi", ["1.1.1.1", "8.8.8.8"]), new MacDnsOverride.ServiceSnapshot("Ethernet", [])]));

        Assert.Equal("""{"services":[{"name":"Wi-Fi","previous":["1.1.1.1","8.8.8.8"]},{"name":"Ethernet","previous":[]}]}""", json); // the shape cleanup-routing reads

        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(path, json);
        var loaded = MacDnsOverride.LoadState(path);
        Assert.NotNull(loaded);
        Assert.Equal(["Wi-Fi", "Ethernet"], [.. loaded!.Services.Select(s => s.Name)]);
        Assert.Equal(["1.1.1.1", "8.8.8.8"], loaded.Services[0].Previous);
        Assert.Empty(loaded.Services[1].Previous); // an empty list IS "restore Empty" — it must survive the round trip as empty, not disappear
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LoadState_Returns_Null_When_Missing_Corrupt_Or_Unusable()
    {
        Directory.CreateDirectory(_dir);
        Assert.Null(MacDnsOverride.LoadState(Path.Combine(_dir, "absent.json"))); // no file → nothing to restore

        var corrupt = Path.Combine(_dir, "corrupt.json");
        File.WriteAllText(corrupt, "{ not json ");
        Assert.Null(MacDnsOverride.LoadState(corrupt)); // a torn write reads as "no record", never throws into the teardown path

        var unnamed = Path.Combine(_dir, "unnamed.json");
        File.WriteAllText(unnamed, """{"services":[{"previous":["1.1.1.1"]}]}""");
        Assert.Null(MacDnsOverride.LoadState(unnamed)); // a service without a name can never be restored

        var withoutPrevious = Path.Combine(_dir, "no-previous.json");
        File.WriteAllText(withoutPrevious, """{"services":[{"name":"Wi-Fi","previous":null}]}""");
        Assert.Null(MacDnsOverride.LoadState(withoutPrevious)); // "an unknown original" is not restorable — refuse the record rather than guess
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void IsOurMarker_Recognizes_Only_The_Bind_Ladders_Own_Loopback_Addresses()
    {
        Assert.True(MacDnsOverride.IsOurMarker(["127.0.0.1"]));  // the crash + lost-state-file shape: our own dead resolver
        Assert.True(MacDnsOverride.IsOurMarker(["127.0.0.9"]));  // the ladder's last rung

        Assert.False(MacDnsOverride.IsOurMarker(null));
        Assert.False(MacDnsOverride.IsOurMarker([]));
        Assert.False(MacDnsOverride.IsOurMarker(["8.8.8.8"]));
        Assert.False(MacDnsOverride.IsOurMarker(["127.0.0.10"]));            // outside the ladder — not ours
        Assert.False(MacDnsOverride.IsOurMarker(["127.0.0.1", "8.8.8.8"])); // our marker PLUS something else: don't clobber a user's list
    }

    // ---- install -----------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Snapshots_The_Active_Service_Writes_The_State_File_First_And_Flushes()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var tools = new ScriptedTools();
        var stateExistedBeforeSet = false;
        var modeAtSet = (UnixFileMode?)null;
        tools.BeforeSet = _ =>
        {
            stateExistedBeforeSet = File.Exists(statePath); // the crash-recovery memory must be on disk before the service changes
            modeAtSet = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(statePath);
        };

        WithTools(tools, () =>
        {
            MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath);

            Assert.True(stateExistedBeforeSet);
            Assert.Equal(
                [("route", "-n get default"), ("networksetup", "-listnetworkserviceorder"), ("networksetup", "-getdnsservers \"Wi-Fi\""),
                 ("networksetup", "-setdnsservers \"Wi-Fi\" 127.0.0.1"), ("dscacheutil", "-flushcache"), ("killall", "-HUP mDNSResponder")],
                tools.Calls); // only the ACTIVE service is read and written; the flush follows the set

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, modeAtSet); // 0600: the snapshot names this host's resolver configuration
            }

            var state = MacDnsOverride.LoadState(statePath);
            Assert.NotNull(state);
            var snapshot = Assert.Single(state!.Services);
            Assert.Equal("Wi-Fi", snapshot.Name);
            Assert.Equal(["1.1.1.1", "8.8.8.8"], snapshot.Previous); // the original list, exactly as the tool answered
        });
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Refuses_A_Wrong_Port_And_Does_Nothing_At_All()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var tools = new ScriptedTools();

        WithTools(tools, () =>
        {
            var ex = Assert.Throws<Exception>(() => MacDnsOverride.Install(15353, statePath));
            Assert.Contains("port 53", ex.Message); // a service DNS list carries no port — anything else would point at nothing
        });

        Assert.Empty(tools.Calls);
        Assert.False(File.Exists(statePath));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Without_An_Active_Service_Is_A_No_Op()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");

        var offline = new ScriptedTools { Offline = true };
        WithTools(offline, () => MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath)); // no throw: an offline host has nothing to override
        Assert.Equal([("route", "-n get default")], offline.Calls);
        Assert.False(File.Exists(statePath));

        var tunnelOnly = new ScriptedTools { RouteDevice = "utun3" };
        WithTools(tunnelOnly, () => MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath)); // the default route is a utun: no network service matches
        Assert.Equal([("route", "-n get default"), ("networksetup", "-listnetworkserviceorder")], tunnelOnly.Calls);
        Assert.False(File.Exists(statePath));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Second_Install_Keeps_The_Recorded_Previous_List_And_The_Other_Services()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["8.8.8.8","9.9.9.9"]},{"name":"Ethernet","previous":[]}]}""");

        var tools = new ScriptedTools();
        WithTools(tools, () => MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath));

        Assert.DoesNotContain(tools.Calls, c => c.Args.StartsWith("-getdnsservers")); // a retry/crash must never re-snapshot the live value (it is our own loopback by now)
        Assert.Contains(("networksetup", "-setdnsservers \"Wi-Fi\" 127.0.0.1"), tools.Calls);

        var state = MacDnsOverride.LoadState(statePath);
        Assert.NotNull(state);
        Assert.Equal(["8.8.8.8", "9.9.9.9"], state!.Services.Single(s => s.Name == "Wi-Fi").Previous); // the ORIGINAL list survives the second install
        Assert.Empty(state.Services.Single(s => s.Name == "Ethernet").Previous); // and a still-overridden service is not forgotten — teardown must restore it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Stale_Marker_Without_A_Record_Snapshots_As_Automatic_Dns()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json"); // no state file: a crash lost the recovery memory
        var tools = new ScriptedTools();
        tools.Servers["Wi-Fi"] = "127.0.0.1\n"; // the live list IS our own stale resolver

        WithTools(tools, () => MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath));

        Assert.Empty(MacDnsOverride.LoadState(statePath)!.Services.Single().Previous); // restore falls back to automatic DNS — beats pointing DNS at our dead resolver forever
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Set_Restores_The_Service_Keeps_The_State_And_Rethrows_The_Tool_Error()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var tools = new ScriptedTools();
        tools.FailingSet.Add("Wi-Fi");

        WithTools(tools, () =>
        {
            var ex = Assert.Throws<Exception>(() => MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath));
            Assert.Contains("setting the DNS servers of network service Wi-Fi failed", ex.Message);
            Assert.Contains("The parameters were not valid", ex.Message); // the tool's own first line IS the actionable diagnosis
            Assert.DoesNotContain("CategoryInfo", ex.Message);
        });

        Assert.Equal(
            [("route", "-n get default"), ("networksetup", "-listnetworkserviceorder"), ("networksetup", "-getdnsservers \"Wi-Fi\""),
             ("networksetup", "-setdnsservers \"Wi-Fi\" 127.0.0.1"), ("networksetup", "-setdnsservers \"Wi-Fi\" 1.1.1.1 8.8.8.8")],
            tools.Calls); // the failed set is followed by a quiet restore of the original list — and no flush
        Assert.True(File.Exists(statePath)); // deliberately kept: a failed rollback must leave cleanup-routing its recovery memory
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Service_Order_Read_Throws_Instead_Of_Silently_Doing_Nothing()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var tools = new ScriptedTools { ServiceOrderExitCode = 4 };

        WithTools(tools, () =>
        {
            var ex = Assert.Throws<Exception>(() => MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath));
            Assert.Contains("reading the network service order failed", ex.Message); // a broken tool is not "no network" — it must be loud
        });

        Assert.False(File.Exists(statePath));
    }

    // ---- reapply (network change) ------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reapply_On_The_Same_Service_Only_Reapplies_The_Bound_Address()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["8.8.8.8"]}]}""");
        var tools = new ScriptedTools();

        bool applied = false;
        WithTools(tools, () => applied = MacDnsOverride.Reapply(statePath, System.Net.IPAddress.Parse("127.0.0.2")));

        Assert.True(applied);
        Assert.Equal(
            [("route", "-n get default"), ("networksetup", "-listnetworkserviceorder"),
             ("networksetup", "-setdnsservers \"Wi-Fi\" 127.0.0.2"), ("dscacheutil", "-flushcache"), ("killall", "-HUP mDNSResponder")],
            tools.Calls); // the recorded service is not re-snapshotted and not restored — only the address is re-asserted
        Assert.Equal(["8.8.8.8"], MacDnsOverride.LoadState(statePath)!.Services.Single().Previous);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reapply_Moves_To_The_New_Active_Service_And_Restores_The_Old_One()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["8.8.8.8"]}]}""");
        var tools = new ScriptedTools
        {
            RouteDevice = "en1",
            ServiceOrder = OrderOutput(("Wi-Fi", "en0", true), ("Ethernet", "en1", true)),
        };
        tools.Servers["Ethernet"] = "9.9.9.9\n";

        bool applied = false;
        WithTools(tools, () => applied = MacDnsOverride.Reapply(statePath, System.Net.IPAddress.Parse("127.0.0.2")));

        Assert.True(applied);
        Assert.Equal(
            [("route", "-n get default"), ("networksetup", "-listnetworkserviceorder"), ("networksetup", "-getdnsservers \"Ethernet\""),
             ("networksetup", "-setdnsservers \"Ethernet\" 127.0.0.2"), ("networksetup", "-setdnsservers \"Wi-Fi\" 8.8.8.8"),
             ("dscacheutil", "-flushcache"), ("killall", "-HUP mDNSResponder")],
            tools.Calls); // new service captured + set, the old service's own servers restored, then the flush

        var state = MacDnsOverride.LoadState(statePath);
        Assert.NotNull(state);
        var snapshot = Assert.Single(state!.Services); // the file lists exactly what is currently overridden
        Assert.Equal("Ethernet", snapshot.Name);
        Assert.Equal(["9.9.9.9"], snapshot.Previous);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reapply_Offline_Restores_Every_Saved_Service_And_Forgets_Them()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["8.8.8.8"]},{"name":"Ethernet","previous":[]}]}""");
        var tools = new ScriptedTools { Offline = true };

        bool applied = true;
        WithTools(tools, () => applied = MacDnsOverride.Reapply(statePath, System.Net.IPAddress.Parse("127.0.0.2")));

        Assert.False(applied);
        Assert.Equal(
            [("route", "-n get default"), ("networksetup", "-setdnsservers \"Wi-Fi\" 8.8.8.8"), ("networksetup", "-setdnsservers \"Ethernet\" Empty"),
             ("dscacheutil", "-flushcache"), ("killall", "-HUP mDNSResponder")],
            tools.Calls); // nobody routes through us while offline — every service gets its own servers back
        Assert.False(File.Exists(statePath)); // nothing is overridden any more
    }

    // ---- remove (teardown / cleanup-routing) --------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Restores_Every_Saved_Service_By_Name_Flushes_And_Deletes_The_Record()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["8.8.8.8","9.9.9.9"]},{"name":"USB 10/100/1000 LAN","previous":[]}]}""");
        var tools = new ScriptedTools();

        WithTools(tools, () => MacDnsOverride.Remove(statePath));

        Assert.Equal(
            [("networksetup", "-setdnsservers \"Wi-Fi\" 8.8.8.8 9.9.9.9"), ("networksetup", "-setdnsservers \"USB 10/100/1000 LAN\" Empty"),
             ("dscacheutil", "-flushcache"), ("killall", "-HUP mDNSResponder")],
            tools.Calls); // by NAME (a device may have been renamed since), exact lists, empty → Empty
        Assert.False(File.Exists(statePath));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Without_A_Record_Deletes_The_File_And_Touches_No_Service()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, "{ torn ");
        var tools = new ScriptedTools();

        WithTools(tools, () => MacDnsOverride.Remove(statePath)); // a corrupt file is "nothing to restore" — never a throw

        Assert.Empty(tools.Calls);
        Assert.False(File.Exists(statePath)); // the record is deleted either way: it must never point at a dead resolver
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Is_Best_Effort_A_Throwing_Tool_Never_Escapes()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        File.WriteAllText(statePath, """{"services":[{"name":"Wi-Fi","previous":["8.8.8.8"]}]}""");

        MacDnsOverride.ExecOverride = (_, _) => throw new Exception("networksetup is gone");
        try
        {
            MacDnsOverride.Remove(statePath); // teardown's contract: never throws, whatever the tool does
        }
        finally { MacDnsOverride.ExecOverride = null; }

        Assert.False(File.Exists(statePath));
    }

    // ---- the spec's §4 boundary: no pf DNS redirect on the macOS path --------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Pf_Command_Is_Ever_Produced()
    {
        Directory.CreateDirectory(_dir);
        var statePath = Path.Combine(_dir, "dns-override.json");
        var tools = new ScriptedTools();

        WithTools(tools, () =>
        {
            MacDnsOverride.Install(MacDnsOverride.OverridePort, statePath);
            MacDnsOverride.Reapply(statePath, System.Net.IPAddress.Parse("127.0.0.2"));
            MacDnsOverride.Remove(statePath);
        });

        Assert.NotEmpty(tools.Calls);
        Assert.DoesNotContain(tools.Calls, c => c.Exe.Contains("pfctl", StringComparison.OrdinalIgnoreCase)); // the pf DNS redirect leaves the macOS path (spec #322 §4)
        Assert.DoesNotContain(tools.Calls, c => c.Args.Contains("rdr", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(tools.Calls, c => c.Args.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("pf"));
    }

    // ---- the scripted exec seam ----------------------------------------------------------------------

    private static string OrderOutput(params (string Name, string Device, bool Enabled)[] entries) =>
        "An asterisk (*) denotes that a network service is disabled.\n" +
        string.Join("\n\n", entries.Select(e => $"({(e.Enabled ? "1" : "*")}) {e.Name}\n(Hardware Port: {e.Name}, Device: {e.Device})")) + "\n";

    private static string ServiceIn(string arguments)
    {
        var start = arguments.IndexOf('"');
        var end = arguments.IndexOf('"', start + 1);
        return arguments[(start + 1)..end];
    }

    private static void WithTools(ScriptedTools tools, Action body)
    {
        MacDnsOverride.ExecOverride = tools.Exec;
        try { body(); }
        finally { MacDnsOverride.ExecOverride = null; }
    }

    /// <summary>A scripted stand-in for <c>route</c> / <c>networksetup</c> / <c>dscacheutil</c> / <c>killall</c>: records
    /// every call and answers with this host's shape, so the whole install/reapply/remove sequencing runs without a real
    /// network service, a real route table, or the real tools.</summary>
    private sealed class ScriptedTools
    {
        public List<(string Exe, string Args)> Calls { get; } = [];

        public bool Offline { get; set; }

        public string RouteDevice { get; set; } = "en0";

        public string ServiceOrder { get; set; } = OrderOutput(("Wi-Fi", "en0", true));

        public int ServiceOrderExitCode { get; set; }

        public Dictionary<string, string> Servers { get; } = new() { ["Wi-Fi"] = "1.1.1.1\n8.8.8.8\n" };

        public HashSet<string> FailingSet { get; } = [];

        public Action<string>? BeforeSet { get; set; }

        public MacDnsOverride.ExecResult Exec(string exe, string args)
        {
            Calls.Add((exe, args));
            switch (exe)
            {
                case MacDnsOverride.RouteExe:
                    return Offline ? new MacDnsOverride.ExecResult(1, "route: writing to routing socket: not in table") : new MacDnsOverride.ExecResult(0, $"   route to: default\ndestination: default\n  interface: {RouteDevice}\n      flags: <UP,GATEWAY>\n");
                case MacDnsOverride.NetworksetupExe when args == MacDnsOverride.ListServiceOrderArguments:
                    return new MacDnsOverride.ExecResult(ServiceOrderExitCode, ServiceOrderExitCode == 0 ? ServiceOrder : "networksetup: cannot read the service order");
                case MacDnsOverride.NetworksetupExe when args.StartsWith("-getdnsservers", StringComparison.Ordinal):
                    var read = ServiceIn(args);
                    return new MacDnsOverride.ExecResult(0, Servers.TryGetValue(read, out var answer) ? answer : $"There aren't any DNS Servers set on {read}.\n");
                case MacDnsOverride.NetworksetupExe when args.StartsWith("-setdnsservers", StringComparison.Ordinal):
                    BeforeSet?.Invoke(args);
                    return FailingSet.Contains(ServiceIn(args))
                        ? new MacDnsOverride.ExecResult(1, "** Error: The parameters were not valid.\n")
                        : new MacDnsOverride.ExecResult(0, "");
                default:
                    return new MacDnsOverride.ExecResult(0, ""); // the flush tools: best effort, answer is ignored
            }
        }
    }
}
