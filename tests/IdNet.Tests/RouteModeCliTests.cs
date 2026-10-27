using IdNet.Client.Cli;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The one-shot CLI side of plan route-mode-selector (two modes since plan full-tunnel-app-domain-rules) over a redirected routing path: <c>route-mode</c> get (with the
/// "inferred — not stored yet" note) / set / removed-name / bad-name, and <c>exit-rules</c> with its retired <c>enable|disable</c> switch and the
/// <c>list</c> banner that now follows the route mode.</summary>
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
    [InlineData("enable")]
    [InlineData("disable")]
    public void ExitRules_Enable_Disable_Are_Retired_Exit_2_And_Write_Nothing(string verb)
    {
        const string file = """{"ExitRulesEnabled":false}""";
        File.WriteAllText(_path, file);

        var (output, error, code) = ExitRulesCli(verb);

        Assert.Equal(2, code);
        Assert.Equal("", output);
        Assert.Contains("error: the exit-rules switch was replaced by route modes — use 'route-mode full' (rules apply in full tunnel)", error);
        Assert.Equal(file, File.ReadAllText(_path)); // the legacy switch is left exactly as stored
    }

    [Fact]
    public void ExitRules_Usage_No_Longer_Lists_Enable_Disable()
    {
        var (_, error, code) = ExitRulesCli("bogus");

        Assert.Equal(2, code);
        Assert.Contains("usage: idnet-client-test exit-rules list", error);
        Assert.DoesNotContain("enable|disable", error);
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
