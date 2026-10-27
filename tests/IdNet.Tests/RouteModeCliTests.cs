using IdNet.Client.Cli;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The one-shot CLI side of plan route-mode-selector over a redirected routing path: <c>route-mode</c> get (with the
/// "inferred — not stored yet" note) / set / bad-name, and <c>exit-rules</c> with its retired <c>enable|disable</c> switch and the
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
        File.WriteAllText(_path, """{"AllowedApps":["firefox"]}"""); // a pre-feature file: a non-empty allowlist infers apps

        var (before, _, code) = RouteModeCli();
        Assert.Equal(0, code);
        Assert.Equal("route mode: apps (inferred — not stored yet)", before.Trim());
        Assert.DoesNotContain("RouteMode", File.ReadAllText(_path)); // a get never writes

        var (set, setErr, setCode) = RouteModeCli("apps");
        Assert.Equal(0, setCode);
        Assert.Equal("", setErr);
        Assert.Contains("route mode set to apps — applies at the next connect", set);
        Assert.Contains("\"RouteMode\":\"apps\"", File.ReadAllText(_path));

        var (after, _, _) = RouteModeCli();
        Assert.Equal("route mode: apps", after.Trim()); // stored now — the note is gone
    }

    [Theory]
    [InlineData("domains", RouteMode.Domains)]
    [InlineData(" MESH ", RouteMode.Mesh)] // trimmed, case-insensitive like the API
    [InlineData("apps", RouteMode.Apps)]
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

    [Fact]
    public void RouteMode_Bad_Name_Exits_2_With_Usage_And_Writes_Nothing()
    {
        var (output, error, code) = RouteModeCli("proxy");

        Assert.Equal(2, code);
        Assert.Equal("", output);
        Assert.Contains("unknown route mode 'proxy' — use full, apps, domains or mesh", error);
        Assert.Contains("usage: idnet-client-test route-mode [full|apps|domains|mesh]", error);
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
        Assert.Contains("error: the exit-rules switch was replaced by route modes — use 'route-mode domains' or 'route-mode full'", error);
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

    [Theory]
    [InlineData("full")]
    [InlineData("apps")]
    [InlineData("mesh")]
    public void ExitRules_List_Banner_Says_Not_Applied_Outside_Domains(string mode)
    {
        Assert.Equal(0, RouteModeCli(mode).Code);

        var (output, error, code) = ExitRulesCli("list");

        Assert.Equal(0, code);
        Assert.Equal("", error);
        Assert.Contains($"not applied — route mode is {mode}", output);
        Assert.DoesNotContain("DISABLED", output); // the retired master-switch banner is gone
    }

    [Fact]
    public void ExitRules_List_Has_No_Banner_In_Domains_Even_With_The_Legacy_Switch_Off()
    {
        File.WriteAllText(_path, """{"ExitRulesEnabled":false}""");
        Assert.Equal(0, RouteModeCli("domains").Code);

        var (output, _, code) = ExitRulesCli("list");

        Assert.Equal(0, code);
        Assert.DoesNotContain("not applied", output); // the route mode — not the legacy switch — decides
        Assert.DoesNotContain("DISABLED", output);
        Assert.Contains("default exit-node:", output);
    }
}
