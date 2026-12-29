using IdNet.Client.Cli;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan one-routing-table #283 — the one <c>rules</c> command over the shared routing file: list/add/move/
/// enable/disable/remove/default/test. Driven through the real
/// entry point with Console captured (the <c>CliHelpTests</c> pattern), always against a redirected temp store — a
/// missing store seeds the one LAN row in memory and writes nothing until the first accepted edit. Serialized in
/// engine-shared: this captures the process-wide Console.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public class CliRulesTests : IDisposable
{
    private const string Binary = "idnet-client-test";

    private readonly string _dir = Directory.CreateTempSubdirectory("idnet-rules-cli-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
    }

    private string TempPath(string tag) => Path.Combine(_dir, $"routing-{tag}-{Guid.NewGuid():N}.json");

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

    /// <summary>One <c>rules …</c> invocation against the redirected store.</summary>
    private static (string Out, string Error, int Code) Run(string path, params string[] rest)
    {
        var args = new List<string> { "rules" };
        args.AddRange(rest);
        return RunCli(() => RulesCommand.Run([.. args], Binary, null, path));
    }

    /// <summary>The same on a host whose platform gate refuses app→block rows (plan refuse-app-block-on-linux #285).</summary>
    private static (string Out, string Error, int Code) RunGated(string path, string appBlockReason, params string[] rest)
    {
        var args = new List<string> { "rules" };
        args.AddRange(rest);
        return RunCli(() => RulesCommand.Run([.. args], Binary, appBlockReason, path));
    }

    /// <summary>The stored row ids in file order — the CLI speaks ids (prefixes), the tests need them.</summary>
    private static List<string> Ids(string path)
    {
        using var store = new RoutingSettings(path);
        return store.Rules.Select(r => r.Id).ToList();
    }

    // ---- list / seed ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void List_On_A_Missing_Store_Prints_The_Seed_Row_And_Writes_Nothing()
    {
        var path = TempPath("seed");
        var (o, e, code) = Run(path, "list");

        Assert.Equal(0, code);
        Assert.Equal("", e);
        Assert.Contains("default: (auto — the ordinary exit pick)", o);
        Assert.Contains("192.168.1.0/24", o); // the seed LAN row is listed in file order…
        Assert.Contains("local", o); // …and its action reads plainly
        Assert.False(File.Exists(path)); // a read never seeds the file
    }

    // ---- add / test ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Add_Domain_Block_Persists_And_Test_Answers_The_Winning_Row()
    {
        // AC6/#283: `rules add domain '^ads\.' block` persists; `rules test --domain ads.example.com` names the row.
        var path = TempPath("addblock");
        var (o, e, code) = Run(path, "add", "domain", "^ads\\.", "block");
        Assert.Equal(0, code);
        Assert.Equal("", e);
        Assert.Contains("added: domain “^ads\\.” → block", o);
        Assert.Contains("note: this row sits after local rows", o); // the seed LAN row precedes it — the CLI narrates the order

        var raw = File.ReadAllText(path);
        Assert.Contains("\"Kind\":\"domain\"", raw);
        Assert.Contains("\"Action\":\"block\"", raw);

        (o, e, code) = Run(path, "test", "--domain", "ads.example.com");
        Assert.Equal(0, code);
        Assert.Contains("→ block — refused (rule #2)", o); // the seed is row 1 — file order is the policy
        (o, _, code) = Run(path, "test", "--domain", "ok.example.com");
        Assert.Contains("→ auto — the ordinary exit pick", o); // with no default set, a miss is the ordinary exit pick
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Add_App_Block_On_A_Gated_Host_Names_The_Reason_And_Writes_Nothing()
    {
        // plan refuse-app-block-on-linux #285: on a host whose platform gate refuses app→block, `rules add` fails with the
        // SAME reason the API answers 400 — and the store is never touched.
        const string Reason = "the kernel split carries no per-flow identity, so an app “block” row cannot be enforced here";
        var path = TempPath("gateappblock");
        Assert.Equal(0, Run(path, "add", "domain", "^ads\\.", "block").Code); // a store with one accepted row first — "no write" must be provable
        var raw = File.ReadAllText(path);

        var (o, e, code) = RunGated(path, Reason, "add", "app", "firefox", "block");
        Assert.Equal(1, code);
        Assert.Contains($"error: {Reason}", e); // AC3/#285: the reason, verbatim
        Assert.Equal("", o);
        Assert.Equal(raw, File.ReadAllText(path)); // the store stands byte-identical

        // the gate is app-block-specific: on the same host ip/domain refusals and app gateways still pass.
        Assert.Equal(0, RunGated(path, Reason, "add", "ip", "9.9.9.9/32", "block").Code);
        Assert.Equal(0, RunGated(path, Reason, "add", "app", "firefox", "gateway:abcd1234").Code);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Add_Gateway_Names_Its_Node_And_Test_Prints_It_With_The_Row_Number()
    {
        var path = TempPath("addgw");
        var (o, e, code) = Run(path, "add", "domain", "mail\\.", "gateway:abcd1234");
        Assert.Equal(0, code);
        Assert.Contains("added: domain “mail\\.” → gateway abcd1234", o);

        (o, e, code) = Run(path, "test", "--domain", "mail.example.com");
        Assert.Equal(0, code);
        Assert.Contains("→ gateway abcd1234 (rule #2)", o);

        // an ip probe answers ip rows only — the domain row stays silent, the seed LAN row answers its own range.
        (o, e, code) = Run(path, "test", "--ip", "192.168.1.50");
        Assert.Equal(0, code);
        Assert.Contains("→ local — off the tunnel (rule #1)", o);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Add_Ip_Gateway_RoundTrips_Through_List_And_Test()
    {
        // issue #622: the CLI inherits the lifted ban — `rules add ip … gateway:<id>` stores the row and
        // `rules test --ip …` answers it (the spec's usage example, end to end through the real entry point).
        var path = TempPath("ipgw");
        var (o, e, code) = Run(path, "add", "ip", "203.0.113.0/24", "gateway:7b508c3f3076b473cba99cfc0fda4c51");
        Assert.Equal(0, code);
        Assert.Contains("added: ip “203.0.113.0/24” → gateway 7b508c3f3076b473cba99cfc0fda4c51", o);

        (o, e, code) = Run(path, "test", "--ip", "203.0.113.5");
        Assert.Equal(0, code);
        Assert.Contains("→ gateway 7b508c3f3076b473cba99cfc0fda4c51 (rule #2) — ip 203.0.113.5", o);

        // the row is stored in the table and listed with its node
        Assert.Contains("gateway 7b508c3f3076b473cba99cfc0fda4c51", Run(path, "list").Out);
        var row = new RoutingSettings(path).Rules.Single(r => r.Kind == "ip" && r.Match == "203.0.113.0/24");
        Assert.Equal("gateway", row.Action);
        Assert.Equal("7b508c3f3076b473cba99cfc0fda4c51", row.NodeId);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Add_Before_Places_The_Row_And_Unknown_Flags_Ids_And_Kinds_Fail_Loudly()
    {
        var path = TempPath("before");
        Assert.Equal(0, Run(path, "add", "domain", "b\\.", "block").Code);
        var flowId = Ids(path)[1]; // seed local first, then the domain row

        var (_, _, code2) = Run(path, "add", "domain", "a\\.", "block", "--before", flowId[..8]);
        Assert.Equal(0, code2);
        using (var check = new RoutingSettings(path))
        {
            Assert.Equal(["a\\.", "b\\."], check.Rules.Where(r => r.Kind == "domain").Select(r => r.Match)); // --before by the 8-char id prefix
        }

        var (_, e, code3) = Run(path, "add", "domain", "c\\.", "block", "--nope");
        Assert.Equal(2, code3);
        Assert.Contains("unknown flag: --nope", e);
        (_, e, code3) = Run(path, "add", "protocol", "x", "block");
        Assert.Equal(2, code3);
        Assert.Contains("kind must be app, domain or ip", e);
        (_, e, code3) = Run(path, "add", "domain", "x", "gateway");
        Assert.Equal(2, code3);
        Assert.Contains("a gateway action names the node: gateway:<nodeId>", e);
        (_, e, code3) = Run(path, "fly", "x");
        Assert.Equal(2, code3);
        Assert.Contains($"usage: {Binary} rules list", e); // an unknown verb prints the whole usage on stderr
    }

    // ---- move / enable / disable / remove --------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Move_Changes_Which_Row_Wins_The_Test()
    {
        var path = TempPath("move");
        Assert.Equal(0, Run(path, "add", "domain", "example\\.", "gateway:aaaa1111").Code);
        Assert.Equal(0, Run(path, "add", "domain", "example\\.", "gateway:bbbb2222").Code);

        Assert.Contains("→ gateway aaaa1111 (rule #2)", Run(path, "test", "--domain", "x.example.com").Out);

        var (o, e, code2) = Run(path, "move", Ids(path)[2], "up"); // the second domain row climbs above the first — the seed stays first
        Assert.Equal(0, code2);
        Assert.Equal("", e);
        Assert.Contains("moved to position 2 of 3", o);

        Assert.Contains("→ gateway bbbb2222 (rule #2)", Run(path, "test", "--domain", "x.example.com").Out); // the order IS the policy — the test answer followed

        (_, e, var cbad) = Run(path, "move", "deadbeef", "up");
        Assert.Equal(1, cbad);
        Assert.Contains("no rule id matches 'deadbeef'", e);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Disable_Keeps_The_Row_But_Off_And_The_List_Shows_It()
    {
        var path = TempPath("disable");
        Assert.Equal(0, Run(path, "add", "domain", "^ads\\.", "block").Code);
        var id = Ids(path)[1];

        var (o, e, code) = Run(path, "disable", id);
        Assert.Equal(0, code);
        Assert.Contains("disabled — kept, not applied", o);
        Assert.Contains("(off)", Run(path, "list").Out); // list still shows the row, marked off
        Assert.Contains("→ auto — the ordinary exit pick", Run(path, "test", "--domain", "ads.example.com").Out); // it answers nothing anymore
        Assert.Contains("\"Enabled\":false", File.ReadAllText(path)); // persisted as the explicit off, not a deletion

        (o, e, code) = Run(path, "enable", id[..8]);
        Assert.Equal(0, code);
        Assert.Contains("enabled", o);
        Assert.Contains("→ block — refused (rule #2)", Run(path, "test", "--domain", "ads.example.com").Out); // back in force
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Remove_Takes_The_Row_Out_Of_The_Table()
    {
        var path = TempPath("remove");
        Assert.Equal(0, Run(path, "add", "domain", "^x\\.", "block").Code);
        Assert.True(File.Exists(path)); // the accepted edit created the store — the seed row was written with it

        var (o, e, code2) = Run(path, "remove", Ids(path)[1]);
        Assert.Equal(0, code2);
        Assert.Contains("removed: domain “^x\\.”", o);
        using (var check = new RoutingSettings(path))
        {
            Assert.Single(check.Rules); // only the seed row stands
        }

        (o, e, code2) = Run(path, "remove", Ids(path)[0]);
        Assert.Equal(0, code2);
        Assert.Contains("no rules — all traffic uses the default.", Run(path, "list").Out);
        using var empty = new RoutingSettings(path);
        Assert.Empty(empty.Rules); // an explicit empty table survives a reload — it is a choice, not a missing file
    }

    // ---- default ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Local_Block_And_Clear_Roundtrip_And_The_Block_Law_Guards_From_The_CLI()
    {
        var path = TempPath("default");
        var (o, e, code) = Run(path, "default", "local");
        Assert.Equal(0, code);
        Assert.Contains("default: local", o);

        // AC2/#283 from the CLI too: with "local" as the default a block row has no tunnel to ride — the save refuses.
        (_, e, code) = Run(path, "add", "app", "firefox", "block");
        Assert.Equal(1, code);
        Assert.Contains("needs the tunnel as default", e);

        (_, _, code) = Run(path, "default", "clear");
        Assert.Equal(0, code);
        Assert.Contains("default: (auto", Run(path, "list").Out);
        using (var check = new RoutingSettings(path))
        {
            Assert.Null(check.Default);
        }

        (_, e, code) = Run(path, "default", "gateway");
        Assert.Equal(2, code);
        Assert.Contains("default names the gateway itself", e);
        (_, e, code) = Run(path, "default", "some host name!");
        Assert.Equal(2, code);
        Assert.Contains("default must be a node id, local, block or clear", e);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Node_Id_Answers_Unmatched_Probes_As_The_Default_Row()
    {
        var path = TempPath("defgw");
        Assert.Equal(0, Run(path, "default", "abcd1234").Code);
        var (o, _, code) = Run(path, "test", "--domain", "anything.example");
        Assert.Equal(0, code);
        Assert.Contains("→ gateway abcd1234 (the default)", o); // a miss answers the Default — named, not a row
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Accepts_A_Real_32_Hex_Node_Id()
    {
        // Identity.Display is 32 hex chars — 128 bits, wider than any numeric parse can hold; the hex-digit check must
        // take every REAL id while junk like "some host name!" still bounces (pinned next door)
        var path = TempPath("defid");
        const string id = "0a1b2c3d4e5f60718293a4b5c6d7e8f9";
        var (o, e, code) = Run(path, "default", id);
        Assert.Equal(0, code);
        Assert.Contains($"default: {id}", o);
        using (var check = new RoutingSettings(path))
        {
            Assert.Equal(id, check.Default);
        }

        (_, e, code) = Run(path, "default", "not-hex-32-chars-zzzz");
        Assert.Equal(2, code);
        Assert.Contains("default must be a node id", e);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Uppercase_Hex_Folds_To_Lowercase_So_The_Stored_Value_Roundtrips()
    {
        // The pick compares the lowercase NodeIdHex — an uppercase hex id stored verbatim would never match it.
        // The CLI folds a hex value like ParseAction does, so the accepted input round-trips into the file.
        var path = TempPath("defupper");
        const string upper = "0A1B2C3D4E5F60718293A4B5C6D7E8F9";
        var (o, e, code) = Run(path, "default", upper);
        Assert.Equal(0, code);
        Assert.Equal("", e);
        Assert.Contains("default: 0a1b2c3d4e5f60718293a4b5c6d7e8f9", o); // the echo reads the folded value too
        using (var check = new RoutingSettings(path))
        {
            Assert.Equal("0a1b2c3d4e5f60718293a4b5c6d7e8f9", check.Default);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Gateway_Local_Sets_A_Local_Row_Never_A_Gateway_Named_Local()
    {
        // "local" is the sentinel for this machine's own internet, not a node id — a gateway row carrying it would be a
        // dead row on the packet path; the CLI maps the shape to a local row and the store refuses it outright
        var path = TempPath("localgw");
        var (o, _, code) = Run(path, "add", "domain", "^local\\.", "gateway:local");
        Assert.Equal(0, code);
        Assert.Contains("→ local", o);
        using (var check = new RoutingSettings(path))
        {
            var row = check.Rules[^1];
            Assert.Equal("local", row.Action);
            Assert.Null(row.NodeId);
        }

        var err = RoutingSettings.Validate(
        [
            new RoutingSettings.RuleRecord("seed", "ip", "192.168.1.0/24", "local"),
            new RoutingSettings.RuleRecord("x1", "app", "firefox", "gateway", "local"),
        ], null);
        Assert.Contains("is this device, not a node", err);
    }

    // ---- the ordering law -------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Local_Row_Appended_Behind_A_Flow_Row_Is_Refused_Naming_The_Row()
    {
        var path = TempPath("orderlaw");
        Assert.Equal(0, Run(path, "add", "domain", "^mail\\.", "gateway:aaaa1111").Code);

        var (_, e, code) = Run(path, "add", "ip", "10.0.0.0/8", "local");
        Assert.Equal(1, code); // appended at the end — behind the flow row the kernel can never reach
        Assert.Contains("must come before every flow row", e);
        using var check = new RoutingSettings(path);
        Assert.Equal(2, check.Rules.Count); // nothing half-saved: seed + domain row stand
    }
}
