using IdNet.Client.Cli;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The one-shot CLI side of plan route-mode-selector (two modes since plan full-tunnel-app-domain-rules) over a redirected routing path: <c>route-mode</c> get (with the
/// "inferred — not stored yet" note) / set / removed-name / bad-name, and <c>exit-rules</c> with its Domain rules switch <c>on|off</c> (aliases
/// <c>enable|disable</c>, plan traffic-rules-switches) and the <c>list</c> banner that follows the route mode and the switches.</summary>
[Collection("WatcherSerial")] // console-redirecting facts: keep Console.SetOut/SetError swaps from racing other CLI tests
public class RouteModeCliTests : IDisposable
{
    private readonly string _dir;
    private readonly string _path;

    public RouteModeCliTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-route-mode-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "routing.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp cleanup */ }
    }

    private static (string Out, string Error, int Code) Run(Func<int> command)
    {
        var @out = new StringWriter();
        var err = new StringWriter();
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        try
        {
            Console.SetOut(@out);
            Console.SetError(err);
            var code = command();
            return (@out.ToString(), err.ToString(), code);
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    private (string Out, string Error, int Code) RouteModeCli(params string[] args) =>
        Run(() => RouteModeCommand.Run(["route-mode", .. args], "idnet-client-test", _path));

    private (string Out, string Error, int Code) ExitRulesCli(params string[] args) =>
        Run(() => ExitRulesCommand.Run(["exit-rules", .. args], "idnet-client-test", _path));

    [Fact]
    public void RouteMode_Get_On_A_Fresh_File_Prints_Full_Without_The_Inferred_Note()
    {
        var (output, error, code) = RouteModeCli();

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Equal("route mode: full", output.Trim()); // no key IS how full is stored — nothing to freeze, so no note
    }

    [Fact]
    public void RouteMode_Get_Says_Inferred_Until_A_Set_Stores_The_Mode()
    {
        File.WriteAllText(_path, """{"AllowedApps":["firefox"],"FullTunnel":false}"""); // a pre-feature file: only FullTunnel:false infers (mesh)

        var (before, _, code) = RouteModeCli();
        Assert.Equal(0, code);
        Assert.Equal("route mode: mesh (inferred — not stored yet)", before.Trim());
        Assert.DoesNotContain("RouteMode", File.ReadAllText(_path)); // a get never writes

        var (set, setErr, setCode) = RouteModeCli("mesh");
        Assert.Equal(0, setCode);
        Assert.Equal("", setErr);
        Assert.Contains("route mode set to mesh — applies at the next connect", set);
        Assert.Contains("\"RouteMode\":\"mesh\"", File.ReadAllText(_path));

        var (after, _, _) = RouteModeCli();
        Assert.Equal("route mode: mesh", after.Trim()); // stored now — the note is gone
    }

    [Theory]
    [InlineData("full", RouteMode.Full)]
    [InlineData(" MESH ", RouteMode.Mesh)] // trimmed, case-insensitive like the API
    public void RouteMode_Set_Persists_The_Mode_And_Says_It_Applies_At_The_Next_Connect(string name, RouteMode expected)
    {
        var (output, error, code) = RouteModeCli(name);

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Contains($"route mode set to {expected.ToWire()} — applies at the next connect", output);
        using var reloaded = new RoutingSettings(_path); // what the CLI wrote is what the running instance reads at the next connect
        Assert.Equal(expected, reloaded.RouteMode);
        Assert.True(reloaded.RouteModeStored);
    }

    [Theory]
    [InlineData("apps")]
    [InlineData("domains")]
    [InlineData(" Domains ")]
    public void RouteMode_Removed_Name_Exits_2_With_The_Was_Removed_Message_And_Writes_Nothing(string name)
    {
        var (output, error, code) = RouteModeCli(name);

        Assert.Equal(2, code);
        Assert.Equal("", output);
        Assert.Equal($"error: route mode '{name.Trim()}' was removed — app and domain rules now apply in full tunnel; use 'route-mode full' or 'route-mode mesh'", error.Trim());
        Assert.False(File.Exists(_path)); // rejected before anything is written

        const string file = """{"FullTunnel":false}""";
        File.WriteAllText(_path, file);
        Assert.Equal(2, RouteModeCli(name).Code);
        Assert.Equal(file, File.ReadAllText(_path)); // an existing file is left exactly as stored
    }

    [Fact]
    public void RouteMode_Bad_Name_Exits_2_With_Usage_And_Writes_Nothing()
    {
        var (output, error, code) = RouteModeCli("proxy");

        Assert.Equal(2, code);
        Assert.Equal("", output);
        Assert.Contains("unknown route mode 'proxy' — use full or mesh", error);
        Assert.Contains("usage: idnet-client-test route-mode [full|mesh]", error);
        Assert.False(File.Exists(_path)); // rejected before anything is written

        var (_, extraErr, extraCode) = RouteModeCli("full", "extra"); // a stray argument is a usage error too
        Assert.Equal(2, extraCode);
        Assert.Contains("usage: idnet-client-test route-mode", extraErr);
    }

    [Theory]
    [InlineData("off", false)]
    [InlineData("disable", false)] // the old verbs are aliases now (plan traffic-rules-switches)
    [InlineData("on", true)]
    [InlineData("enable", true)]
    public void ExitRules_On_Off_And_Their_Aliases_Set_The_Domain_Rules_Switch(string verb, bool on)
    {
        // Start from the opposite state so every verb has something to change; the retired legacy key stays exactly as stored.
        File.WriteAllText(_path, on ? """{"ExitRulesEnabled":false,"DomainRulesEnabled":false}""" : """{"ExitRulesEnabled":false}""");

        var (output, error, code) = ExitRulesCli(verb);

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Contains(on ? "domain rules on" : "domain rules off — kept, not applied", output);
        Assert.Contains("a running client in full tunnel applies this live, no reconnect", output);
        using var reloaded = new RoutingSettings(_path); // what the CLI wrote is what the running instance hot-reloads
        Assert.Equal(on, reloaded.DomainRulesEnabled);
        Assert.False(reloaded.ExitRoutingEnabled);       // the retired switch is untouched
        Assert.Equal(!on, File.ReadAllText(_path).Contains("DomainRulesEnabled")); // on is written as NO key
    }

    [Fact]
    public void ExitRules_On_Off_Reject_A_Stray_Argument_And_Write_Nothing()
    {
        var (output, error, code) = ExitRulesCli("off", "now");

        Assert.Equal(2, code);
        Assert.Equal("", output);
        Assert.Contains("usage: idnet-client-test exit-rules on|off", error);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void ExitRules_On_In_Mesh_Says_Nothing_Applies_Until_Full()
    {
        Assert.Equal(0, RouteModeCli("mesh").Code);

        var (output, _, code) = ExitRulesCli("on");

        Assert.Equal(0, code);
        Assert.Contains("route mode is mesh — 'route-mode full' applies the rules", output);
    }

    [Fact]
    public void ExitRules_Usage_Lists_On_Off_With_The_Aliases()
    {
        var (_, error, code) = ExitRulesCli("bogus");

        Assert.Equal(2, code);
        Assert.Contains("usage: idnet-client-test exit-rules list", error);
        Assert.Contains("on|off (alias enable|disable)", error);
    }

    [Fact]
    public void ExitRules_List_Shows_The_Section_State_And_Marks_Switched_Off_Groups()
    {
        using (var store = new RoutingSettings(_path))
        {
            Assert.Null(store.MergeExitBlock(false, null,
                [new ExitNodeRule("", "a[.]", "gw-1", "Live"), new ExitNodeRule("", "b[.]", "gw-2", "Paused")],
                [new ExitNodeGroup("Live", "gw-1"), new ExitNodeGroup("Paused", "gw-2", Enabled: false), new ExitNodeGroup("Empty", "gw-3", Enabled: false)]));
        }

        var (onOut, onErr, onCode) = ExitRulesCli("list");
        Assert.Equal(0, onCode);
        Assert.Equal("", onErr);
        Assert.Contains("domain rules: on", onOut);
        Assert.DoesNotContain("Live (off)", onOut);
        Assert.Contains("Paused (off)", onOut); // in the groups table and on its member rule
        Assert.Contains("Empty (off)", onOut);  // a switched-off group without rules is listed too
        Assert.Equal(2, onOut.Split("Paused (off)").Length - 1);

        Assert.Equal(0, ExitRulesCli("off").Code);
        var (offOut, _, _) = ExitRulesCli("list");
        Assert.Contains("domain rules: (off — kept, not applied; 'exit-rules on' applies them)", offOut);
        Assert.Contains("a[.]", offOut); // the rules are still listed
    }

    [Fact]
    public void ExitRules_Add_Into_A_Switched_Off_Group_Works_And_Says_The_Group_Is_Off()
    {
        using (var store = new RoutingSettings(_path))
        {
            Assert.Null(store.MergeExitBlock(false, null, null, [new ExitNodeGroup("Paused", "gw-2", Enabled: false), new ExitNodeGroup("Live", "gw-1")]));
        }

        var (output, error, code) = ExitRulesCli("add", "gw-2", "--pattern", "x[.]", "--group", "paused");
        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Contains("added rule for 'x[.]'", output);
        Assert.Contains("note: group 'Paused' is off — the rule is kept but not applied until the group is switched on", output);
        using (var reloaded = new RoutingSettings(_path))
        {
            Assert.Equal("x[.]", Assert.Single(reloaded.ExitRules).Pattern);
        }

        var (live, _, _) = ExitRulesCli("add", "gw-1", "--pattern", "y[.]", "--group", "Live");
        Assert.DoesNotContain("note:", live); // an enabled group gets no note
    }

    [Fact]
    public void ExitRules_List_Banner_Says_Not_Applied_Only_In_Mesh()
    {
        Assert.Equal(0, RouteModeCli("mesh").Code);

        var (output, error, code) = ExitRulesCli("list");

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Contains("not applied — route mode is mesh; the settings below are kept, 'route-mode full' applies them", output);
        Assert.DoesNotContain("DISABLED", output); // the retired master-switch banner is gone
    }

    [Fact]
    public void ExitRules_List_Has_No_Banner_In_Full_Even_With_The_Legacy_Switch_Off()
    {
        File.WriteAllText(_path, """{"ExitRulesEnabled":false}""");
        Assert.Equal(0, RouteModeCli("full").Code);

        var (output, _, code) = ExitRulesCli("list");

        Assert.Equal(0, code);
        Assert.DoesNotContain("not applied", output); // the route mode — not the legacy switch — decides
        Assert.DoesNotContain("DISABLED", output);
        Assert.Contains("default exit-node:", output);
    }
}
