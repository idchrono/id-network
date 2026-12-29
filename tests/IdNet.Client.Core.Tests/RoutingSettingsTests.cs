using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using System.Net;
using System.Threading;
using Xunit;
using RR = IdNet.Client.Storage.RoutingSettings.RuleRecord;

namespace IdNet.Tests;

/// <summary>The machine-local routing settings store (<c>~/.config/idnet/routing.json</c>): the ONE ordered routing
/// table (plan one-routing-table #283 — flat rows, first match wins, plus the <c>Default</c> for unmatched traffic)
/// and the machine-wide DNS egress + transport choices. Covers the seed row, roundtrip and file shape, save-time
/// validation (the action/matcher matrix, the local-prefix ordering law, the block-needs-the-tunnel default) with a
/// byte-identical file on a rejection, lenient LOAD of hand edits, the silent drop of the retired keys
/// (<c>ExitNodes</c>/<c>InternetFilter</c>/<c>LocalSubnets</c> + switches — losing old settings is policy, #5), and
/// the hot reload into the shared compiled <see cref="RoutingSettings.Policy"/>. Old per-profile keys are read by no
/// one and reappear on no save.</summary>
public class RoutingSettingsTests
{
    private static string TempPath(string tag = "routing") => Path.Combine(TestTempDir.Create(tag), $"{tag}-{Guid.NewGuid():N}.json");

    private static RR Row(string id, string kind, string match, string action, string? node = null, bool? enabled = null) =>
        new(id, kind, match, action, node, enabled);

    // ---- the seed table ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Missing_File_Seeds_The_One_Lan_Row_And_Writes_Nothing()
    {
        var path = TempPath();
        using var r = new RoutingSettings(path);
        var row = Assert.Single(r.Rules);
        Assert.Equal("ip", row.Kind);
        Assert.Equal(RoutingSettings.DefaultLan, row.Match);
        Assert.Equal("local", row.Action);
        Assert.Null(r.Default);          // auto: the ordinary exit pick
        Assert.False(File.Exists(path)); // nothing seeds routing.json — the first save will
        Assert.Equal(RoutingSettings.DefaultLan, Assert.Single(r.Policy.Plan().DirectCidrs)); // …and the kernel prefix is the seed row
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Corrupt_File_Reseeds_The_Seed_Row()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json at all");
            using var r = new RoutingSettings(path);
            var row = Assert.Single(r.Rules);
            Assert.Equal("ip", row.Kind);
            Assert.Equal(RoutingSettings.DefaultLan, row.Match);
        }
        finally { File.Delete(path); }
    }

    // ---- roundtrip + file shape ---------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MergeRules_Roundtrips_The_Whole_Table_In_File_Order()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules(
            [
                Row("l1", "ip", "192.168.1.0/24", "local"),
                Row("d1", "domain", "^mail\\.", "gateway", "gw-mail"),
                Row("a1", "app", "org.example.browser", "block"),
            ], setDefault: true, defaultRaw: "gw-9"));

            using var reloaded = new RoutingSettings(path);
            Assert.Equal(["l1", "d1", "a1"], reloaded.Rules.Select(x => x.Id)); // file order is the policy — preserved
            Assert.Equal([("domain", "^mail\\.", "gateway", "gw-mail")], reloaded.Rules.Where(x => x.Kind == "domain").Select(x => (x.Kind, x.Match, x.Action, x.NodeId)));
            Assert.Equal("gw-9", reloaded.Default);

            var raw = File.ReadAllText(path); // the store's own shape (PascalCase, like profiles.json)
            Assert.Contains("\"Rules\":[{", raw);
            Assert.Contains("\"Kind\":\"ip\"", raw);
            Assert.Contains("\"Default\":\"gw-9\"", raw);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MergeRules_Absent_Rules_Keep_Stored_Present_Replace_Wholesale_And_An_Empty_Table_Empties()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules([Row("d1", "domain", "^a\\.", "block")], setDefault: true, defaultRaw: "block"));
            Assert.Null(r.MergeRules(null, setDefault: false, defaultRaw: null)); // both tri-states absent → nothing moves
            Assert.Single(r.Rules);
            Assert.Equal("block", r.Default);

            Assert.Null(r.MergeRules([], setDefault: true, defaultRaw: "auto")); // present-empty replaces; "auto" reads as unset
            Assert.Empty(r.Rules);
            Assert.Null(r.Default);
            Assert.DoesNotContain("Default", File.ReadAllText(path)); // the key is written only when set…
            Assert.Contains("\"Rules\":[]", File.ReadAllText(path));   // …the empty table stays explicit
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_File_Without_A_Rules_Key_Reads_With_The_Seed_Row()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"DnsMode":"system"}""");
            using var r = new RoutingSettings(path);
            var row = Assert.Single(r.Rules); // #345: a parsed file with NO Rules key is a pre-#283 file — the seed returns (#307's empty-table load reverted for the key-absent case)
            Assert.Equal("ip", row.Kind);
            Assert.Equal(RoutingSettings.DefaultLan, row.Match);
            Assert.Equal("local", row.Action);
            Assert.Equal(RoutingSettings.DefaultLan, Assert.Single(r.Policy.Plan().DirectCidrs)); // the kernel prefix comes back with it
            Assert.Null(r.Default);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Explicit_Empty_Rules_Table_Loads_Empty_And_Is_Never_Re_Seeded()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"Rules":[],"DnsMode":"system"}""");
            using var r = new RoutingSettings(path);
            Assert.Empty(r.Rules); // an explicit "Rules": [] is a stored choice — the key-absent seed does not touch it
            Assert.Null(r.Default);

            Assert.Null(r.MergeRules([], setDefault: false, defaultRaw: null)); // a later save keeps it explicit…
            Assert.Contains("\"Rules\":[]", File.ReadAllText(path));            // …and a reload stays empty
            using var reloaded = new RoutingSettings(path);
            Assert.Empty(reloaded.Rules);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ip_Match_Is_Canonicalized_Enabled_True_Is_Omitted_And_A_Missing_Id_Is_Minted()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules([new RR("", "ip", " 10.0.0.5/8 ", "local", null, true)], setDefault: false, defaultRaw: null));
            var row = Assert.Single(r.Rules);
            Assert.NotEqual("", row.Id); // minted
            Assert.Equal("10.0.0.0/8", row.Match);
            Assert.True(row.IsEnabled);

            var raw = File.ReadAllText(path);
            Assert.Contains("\"Match\":\"10.0.0.0/8\"", raw); // host bits are dropped once, at the store
            Assert.DoesNotContain("\"Enabled\"", raw);        // only a disabled row writes the key

            Assert.Null(r.MergeRules([row with { Enabled = false }], setDefault: false, defaultRaw: null));
            Assert.False(Assert.Single(new RoutingSettings(path).Rules).IsEnabled);
            Assert.Contains("\"Enabled\":false", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    // ---- save-time validation — every rejection leaves the file byte-identical --------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("x", "y", "1.2.3.0/24", null, "kind must be app, domain or ip")] // unknown kind
    [InlineData("ip", "wash", "1.2.3.0/24", null, "action must be gateway, local or block")] // unknown action
    [InlineData("domain", "gateway", "^a\\.", null, "must name a node id")] // gateway without a node
    [InlineData("domain", "gateway", "^a\\.", "local", "is this device, not a node")] // …and never the 'local' SENTINEL — that shape is a local row
    [InlineData("app", "gateway", "firefox", "Local", "is this device, not a node")] // case-insensitive: the sentinel is a word, not an id that happens to read as one
    [InlineData("ip", "local", "1.2.3.0/24", "gw-1", "only a gateway row carries a node id")] // local carrying a node
    [InlineData("ip", "block", "1.2.3.0/24", "gw-1", "only a gateway row carries a node id")] // block carrying a node
    [InlineData("domain", "block", "", null, "the match must not be empty")] // empty match
    [InlineData("domain", "block", "(", null, "bad regex")] // uncompilable pattern
    [InlineData("ip", "local", "10.0.0.0/33", null, "not a valid IPv4 CIDR")] // uncompilable CIDR
    [InlineData("ip", "local", "not-a-cidr", null, "not a valid IPv4 CIDR")] // …or not even shaped like one
    [InlineData("ip", "local", "10/8", null, "not a valid IPv4 CIDR")]        // #428: the inet_aton short form — rejected, not retargeted to 0.0.0.10/8
    public void MergeRules_Rejects_The_Matrix_The_Row_Named_And_The_File_Untouched(string kind, string action, string match, string? node, string fragment)
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules([Row("seed", "ip", "192.168.1.0/24", "local")], setDefault: false, defaultRaw: null));
            var before = File.ReadAllBytes(path);

            var err = r.MergeRules([Row("seed", "ip", "192.168.1.0/24", "local"), Row("x1", kind, match, action, node)], setDefault: false, defaultRaw: null);
            Assert.NotNull(err);
            Assert.Contains(fragment, err);
            Assert.Contains("rule #2", err); // the row the caller sent is named by index
            Assert.Equal(before, File.ReadAllBytes(path)); // a rejected write changes nothing on disk…
            Assert.Single(r.Rules); // …or in memory
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MergeRules_Accepts_An_Ip_Row_Naming_A_Node()
    {
        // issue #622: ip → gateway is a legal row shape now — stored, compiled into the shared policy, and
        // it survives a reload from disk (the lenient loader keeps the shape too)
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules([Row("seed", "ip", "192.168.1.0/24", "local"), Row("x1", "ip", "203.0.113.5/24", "gateway", "gw-1")], setDefault: false, defaultRaw: null));
            var row = r.Rules.Single(x => x.Id == "x1");
            Assert.Equal("gateway", row.Action);
            Assert.Equal("gw-1", row.NodeId);
            Assert.Equal("203.0.113.0/24", row.Match); // canonicalized once, at the store

            var d = r.Policy.Effective(RouteQuery.ForKernel(IPAddress.Parse("203.0.113.99"), null));
            Assert.Equal(RouteActionKind.Gateway, d.Kind);
            Assert.Equal("gw-1", d.NodeId);

            using var reloaded = new RoutingSettings(path);
            var back = reloaded.Rules.Single(x => x.Id == "x1");
            Assert.Equal("gateway", back.Action);
            Assert.Equal("gw-1", back.NodeId);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Ip_Gateway_Row_Is_A_Flow_Row_For_The_Order_Law()
    {
        // issue #622: ip→gateway is a flow row — a "local" row behind it still 400s (the order law is unchanged)
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            var err = r.MergeRules(
            [
                Row("i1", "ip", "203.0.113.0/24", "gateway", "gw-1"),
                Row("l1", "ip", "192.168.1.0/24", "local"),
            ], false, null);
            Assert.NotNull(err);
            Assert.Contains("rule #2", err);
            Assert.Contains("must come before every flow row", err);
            Assert.Contains("first flow row is #1", err); // the ip→gateway row at #1 is the first flow row
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MergeRules_Rejects_Duplicate_Ids_And_Two_Rows_For_One_App()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            var dupId = r.MergeRules([Row("a", "app", "one", "block"), Row("a", "domain", "^b\\.", "block")], false, null);
            Assert.NotNull(dupId);
            Assert.Contains("unique", dupId);
            var dupApp = r.MergeRules([Row("a", "app", "one", "block"), Row("b", "app", "one", "gateway", "gw-1")], false, null);
            Assert.NotNull(dupApp);
            Assert.Contains("already assigned", dupApp);
            var seed = Assert.Single(r.Rules); // both rejections changed nothing — the seed row stands in memory, the file was never written
            Assert.Equal("local", seed.Action);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Local_Row_After_A_Flow_Row_Is_Rejected_Naming_Both_Indexes()
    {
        // "Off the tunnel" is applied by the OS BEFORE any of this runs — a local row behind a flow row is a lie the
        // kernel cannot keep, so the save says so and names the offender (plan one-routing-table #283, ordering law).
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            var err = r.MergeRules(
            [
                Row("d1", "domain", "^mail\\.", "gateway", "gw-1"),
                Row("l1", "ip", "10.0.0.0/8", "local"),
                Row("b1", "app", "one", "block"),
            ], false, null);
            Assert.NotNull(err);
            Assert.Contains("rule #2", err);
            Assert.Contains("must come before every flow row", err);
            Assert.Contains("first flow row is #1", err);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Block_Row_Under_A_Local_Default_Is_Rejected_The_Refusal_Rides_The_Tunnel()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            var err = r.MergeRules([Row("b1", "app", "one", "block")], setDefault: true, defaultRaw: "local");
            Assert.NotNull(err);
            Assert.Contains("needs the tunnel as default", err);
            Assert.Null(r.MergeRules([Row("b1", "app", "one", "block")], setDefault: true, defaultRaw: "auto")); // auto default: the tunnel base — fine
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Gateway_Words_And_Hex_Node_Ids_Are_Stored_In_Canonical_Case()
    {
        // #317: the policy and the router compare "local"/"block" ordinally and the peer directory looks node ids up as
        // lowercase hex — a web/hand-typed "Local" or an uppercase id used to be stored verbatim and never match.
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules(null, setDefault: true, defaultRaw: " Local "));
            Assert.Equal("local", r.Default);
            Assert.Null(r.MergeRules(null, setDefault: true, defaultRaw: "BLOCK"));
            Assert.Equal("block", r.Default);
            Assert.Null(r.MergeRules(null, setDefault: true, defaultRaw: "AUTO"));
            Assert.Null(r.Default);
            Assert.DoesNotContain("\"Default\"", File.ReadAllText(path)); // auto writes no key
            Assert.Null(r.MergeRules([Row("g1", "domain", "^mail\\.", "gateway", "0123456789ABCDEF0123456789ABCDEF")],
                setDefault: true, defaultRaw: "ABCDEF0123456789ABCDEF0123456789"));
            Assert.Equal("abcdef0123456789abcdef0123456789", r.Default);
            Assert.Equal("0123456789abcdef0123456789abcdef", Assert.Single(r.Rules).NodeId);
            Assert.Equal("0123456789abcdef0123456789abcdef", r.Policy.Effective(new RouteQuery { Domains = ["mail.example.com"] }).NodeId);
            Assert.Null(r.MergeRules(null, setDefault: true, defaultRaw: "gw-Named")); // not all-hex: a node name stays as typed
            Assert.Equal("gw-Named", r.Default);

            // The block-needs-the-tunnel rule sees the canonical word: "LOCAL" is refused exactly like "local".
            var lower = r.MergeRules([Row("b1", "app", "one", "block")], setDefault: true, defaultRaw: "local");
            Assert.Equal(RoutingSettings.BlockNeedsTunnel, lower);
            Assert.Equal(lower, r.MergeRules([Row("b1", "app", "one", "block")], setDefault: true, defaultRaw: "LOCAL"));
            Assert.Equal("gw-Named", r.Default); // the refused write changed nothing
        }
        finally { File.Delete(path); }
    }

    // ---- lenient LOAD of hand edits -------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Hand_Edited_Table_Loads_Leniently_Bad_Rows_Drop_With_A_Warning()
    {
        var path = TempPath();
        var tag = Guid.NewGuid().ToString("N"); // unique row ids — the AppLog ring is global (500 lines) and a full parallel run flushes it, so match this test's warnings by GUID marker, not by ring position (the AppLogFileLoggingTests pattern)
        try
        {
            // A bad row cannot brick the store: unknown kind, empty match, a gateway without a node, an uncompilable
            // CIDR, an inet_aton CIDR (#428 — it drops instead of loading as the retargeted range) and a duplicate id
            // all drop — the FIRST occurrence of the id stands — each with one warning naming it.
            File.WriteAllText(path, $$"""
                {"Rules":[
                 {"Id":"ok1-{{tag}}","Kind":"domain","Match":"^mail\\.","Action":"gateway","NodeId":"gw-1"},
                 {"Id":"k0-{{tag}}","Kind":"protocol","Match":"x-{{tag}}","Action":"block"},
                 {"Id":"m0-{{tag}}","Kind":"ip","Match":"","Action":"local"},
                 {"Id":"g0-{{tag}}","Kind":"domain","Match":"^n\\.","Action":"gateway"},
                 {"Id":"c0-{{tag}}","Kind":"ip","Match":"10.0.0.0/33","Action":"local"},
                 {"Id":"lz-{{tag}}","Kind":"ip","Match":"192.168.050.0/24","Action":"local"},
                 {"Id":"ok1-{{tag}}","Kind":"app","Match":"dup","Action":"block"}]}
                """);
            using var r = new RoutingSettings(path);
            var row = Assert.Single(r.Rules);
            Assert.Equal($"ok1-{tag}", row.Id);
            Assert.Equal("gw-1", row.NodeId);
            Assert.DoesNotContain(r.Rules, x => x.Match == "192.168.40.0/24"); // #428: the octal row never loads as the retargeted range
            Assert.Equal(6, IdNet.Client.AppLog.Entries().Count(e => e.Message.Contains("routing.json:") && e.Message.Contains("dropped") && e.Message.Contains(tag)));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Loaded_Misordered_Table_Keeps_Every_Row_But_Only_The_Leading_Local_Runs_Kernel_Prefix()
    {
        // The lenient load does NOT silently reorder reality: matches answer the rows as stored, while the kernel
        // prefix — what actually leaves the tunnel — shrinks to the LEADING run of local rows (decision 15).
        var path = TempPath();
        var tag = Guid.NewGuid().ToString("N"); // unique row ids — the ring flushes in a full parallel run; match by GUID marker, not ring position (see above)
        try
        {
            File.WriteAllText(path, $$"""
                {"Rules":[
                 {"Id":"l1-{{tag}}","Kind":"ip","Match":"10.0.0.0/8","Action":"local"},
                 {"Id":"d1-{{tag}}","Kind":"domain","Match":"^mail\\.","Action":"gateway","NodeId":"gw-1"},
                 {"Id":"l2-{{tag}}","Kind":"ip","Match":"172.16.0.0/12","Action":"local"}]}
                """);
            using var r = new RoutingSettings(path);
            Assert.Equal(3, r.Rules.Count);
            Assert.Equal(["10.0.0.0/8"], r.Policy.Plan().DirectCidrs); // l2 sits behind a flow row — the kernel never carves it
            Assert.Contains(IdNet.Client.AppLog.Entries(), e => e.Message.Contains($"l2-{tag}") && e.Message.Contains("leading"));

            // …while the flow answer still includes it: the policy matches the rows as stored.
            var d = r.Policy.Effective(new RouteQuery { Destination = IPAddress.Parse("172.16.0.9") });
            Assert.Equal(RouteActionKind.Local, d.Kind);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Hand_Edited_Default_And_Node_Id_Load_In_Canonical_Case()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"Rules":[{"Id":"g1","Kind":"domain","Match":"^mail\\.","Action":"gateway","NodeId":"ABCDEF0123456789ABCDEF0123456789"}],"Default":"Local"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal("local", r.Default);
            Assert.Equal("local", r.Policy.Default); // the compiled policy carries the word the router compares against
            Assert.Equal("abcdef0123456789abcdef0123456789", Assert.Single(r.Rules).NodeId);
        }
        finally { File.Delete(path); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Loaded_Block_Row_Under_A_Local_Default_Loads_Unchanged_With_One_Warning()
    {
        // Save refuses this combination; a hand edit can still produce it. The load stays lenient (like the local-after-flow
        // warning) but says out loud that the block row is inert — with the tunnel gone nothing could refuse the traffic.
        // The ring is global and timestamped to the ms: each phase's row id carries a GUID tag, and the warning names the
        // inert rows, so a count attributes lines to exactly this load (not to a parallel test or the previous phase).
        const string inert = "routing.json: a “block” row is not applied while the default is “local” — the refusal rides the tunnel; move the default off “local” or the block row out";
        var on = $"b-{Guid.NewGuid():N}";
        var off = $"b-{Guid.NewGuid():N}";
        bool Names(IdNet.Core.Logging.LogEntry e, string id) => e.Level == IdNet.Core.Logging.LogLevel.Warn
            && e.Message.StartsWith(inert, StringComparison.Ordinal) && e.Message.Contains($"“{id}”", StringComparison.Ordinal);
        var path = TempPath();
        try
        {
            File.WriteAllText(path, $$"""{"Rules":[{"Id":"{{on}}","Kind":"domain","Match":"^bad\\.","Action":"block"}],"Default":"local"}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal("local", r.Default);
                Assert.Equal(on, Assert.Single(r.Rules).Id); // loads unchanged — nothing dropped, nothing rewritten
            }

            Assert.Equal(1, IdNet.Client.AppLog.Entries().Count(e => Names(e, on)));

            // A disabled block row is no refusal at all — nothing to warn about.
            File.WriteAllText(path, $$"""{"Rules":[{"Id":"{{off}}","Kind":"domain","Match":"^bad\\.","Action":"block","Enabled":false}],"Default":"local"}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.False(Assert.Single(r.Rules).IsEnabled);
            }

            Assert.DoesNotContain(IdNet.Client.AppLog.Entries(), e => Names(e, off));
        }
        finally { File.Delete(path); }
    }

    // ---- retired keys: silent on load, gone on the next save -----------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Retired_Keys_Seed_The_Table_And_The_Next_Save_Drops_Them_Silently()
    {
        var path = TempPath();
        var logMark = IdNet.Client.AppLog.Entries().Count; // the ring is global — count only what this test logs
        try
        {
            // The whole old shape: ExitNodes block (default, rules, group, off-lists, switches, apps), the internet
            // filter block and the top-level LocalSubnets — every one of them an unknown key now (#5, silent).
            File.WriteAllText(path, """
                {"LocalSubnets":["10.9.8.0/24"],"FullTunnel":true,"ExitRulesEnabled":false,
                 "ExitNodes":{"Default":"gw-1","Rules":[{"Id":"r1","Pattern":"old\\.example$","Gateway":"gw-2"}],
                   "Apps":[{"Name":"Apps","Gateway":"","Apps":["firefox"]}],"DomainOff":["gw-2"],"AppOff":["gw-1"]},
                 "InternetFilter":{"Mode":"blacklist","Domains":["^blocked\\."],"Cidrs":["9.9.9.9/32"]}}
                """);
            using var r = new RoutingSettings(path);
            var row = Assert.Single(r.Rules); // #345: no Rules key → the pre-#283 file seeds again (the #307 revert)
            Assert.Equal("ip", row.Kind);
            Assert.Equal(RoutingSettings.DefaultLan, row.Match);
            Assert.Equal("local", row.Action);
            Assert.Null(r.Default);
            Assert.DoesNotContain(IdNet.Client.AppLog.Entries().Skip(logMark).Select(e => e.Message), m => m.Contains("routing.json:")); // silence, not migration

            Assert.Contains("ExitNodes", File.ReadAllText(path)); // a load never rewrites
            Assert.Null(r.MergeRules(null, setDefault: false, defaultRaw: null)); // the next save rewrites the store's shape…
            var saved = File.ReadAllText(path);
            foreach (var gone in new[] { "ExitNodes", "InternetFilter", "LocalSubnets", "ExitRulesEnabled", "FullTunnel" })
            {
                Assert.DoesNotContain(gone, saved);               // …and every retired key vanishes for good
            }

            Assert.Contains("\"Rules\":[{", saved); // …while the seed row is persisted like any other row (#345)
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DesktopApp_Starts_On_Old_Format_Profiles_And_Routing_Files_With_Defaults_For_The_Retired_Keys()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        var stats = TempPath("stats");
        try
        {
            // Retired profiles.json keys: the file-level Mode plus per-profile Stealth, LocalSubnets and DnsMode/DohProvider.
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","Host":"192.0.2.7","Stealth":true,"LocalSubnets":["10.20.30.0/24"],"DnsMode":"gateway","DohProvider":"google"}],"Active":"p1","Mode":"extended"}""");
            // Retired routing.json keys (all of them, plan one-routing-table #283): no Rules key → the app seeds the
            // LAN row again (#345, the #307 revert) and reads an auto default.
            File.WriteAllText(routing, """{"LocalSubnets":["10.9.8.0/24"],"FullTunnel":true,"AllowedApps":["com.a"],"ExitRulesEnabled":false,"RouteMode":"apps","ExitNodes":{"Default":"gw-1","Rules":[{"Id":"r1","Pattern":"old\\.example$","Gateway":"gw-2"}]},"InternetFilter":{"Mode":"blacklist","Domains":[],"Cidrs":[]}}""");

            var app = TestClientApp.Create(profilesPath: profiles, statsPath: stats, routingPath: routing, updateSettingsPath: TempPath("updates"));
            try
            {
                var p = Assert.IsType<Profile>(app.ActiveProfile); // the profile itself loads…
                Assert.Equal(("p1", "192.0.2.7"), (p.Id, p.Host));
                var row = Assert.Single(app.Routing.Rules);        // …the pre-#283 routing file seeds the LAN row (#345),
                Assert.Equal(RoutingSettings.DefaultLan, row.Match);
                Assert.Null(app.Routing.Default);                  // the retired default is gone — auto.
            }
            finally { app.Dispose(); }
        }
        finally
        {
            foreach (var f in new[] { profiles, routing, stats })
            {
                if (File.Exists(f))
                {
                    File.Delete(f);
                }
            }
        }
    }

    // ---- hot reload of the shared policy --------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task External_File_Edit_Hot_Reloads_The_Shared_Policy()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules(null, setDefault: true, defaultRaw: "gw-1"));

            var changed = 0;
            r.Policy.Changed += () => Interlocked.Increment(ref changed);

            // An external writer (the CLI, a hand edit) rewrites the file — atomic tmp+move like any editor.
            File.WriteAllText(path + ".tmp", """{"Rules":[{"Id":"r1","Kind":"domain","Match":"example\\.ru$","Action":"gateway","NodeId":"gw-3"}],"Default":"gw-2"}""");
            File.Move(path + ".tmp", path, overwrite: true);

            await Wait.UntilAsync(() => r.Default == "gw-2", TimingBudget.Beat(250)); // the watcher debounce is 150 ms — the old 5 s deadline as a ratio of the sampling beat, allow slow CI filesystems

            Assert.Equal("gw-2", r.Default); // the live store picked up the external edit…
            Assert.Equal(1, r.Policy.RuleCount); // …without a reconnect or re-read by anyone else…
            Assert.Equal("gw-3", r.Policy.Effective(new RouteQuery { Domains = ["example.ru"] }).NodeId); // …and the row is live in the shared policy:
            Assert.True(changed >= 1, "the shared policy must fire Changed on an external edit");

            // A corrupt rewrite keeps the last good state (a partial write in flight).
            File.WriteAllText(path, "{ not json at all");
            await Task.Delay(700);  // a documented margin beat
            Assert.Equal("gw-2", r.Default);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- observation (#353 retired the flag — the domain rows carry the wish) ------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Legacy_ObserveDns_Key_Is_Ignored_On_Load_And_Dropped_On_Save()
    {
        var path = TempPath();
        try
        {
            // #353: the observe flag left the persisted shape — a file still carrying it loads as if it were not there…
            File.WriteAllText(path, """{"Rules":[],"ObserveDns":true}""");
            using var r = new RoutingSettings(path);
            Assert.Empty(r.Rules);
            Assert.False(r.Policy.ObservesDns); // …the stored key never surfaces — observation follows domain-row presence only

            // …and the next save drops it from the file (the one-shot shape self-heal, the #352 pattern).
            Assert.Null(r.MergeRules(null, setDefault: false, defaultRaw: null));
            Assert.DoesNotContain("ObserveDns", File.ReadAllText(path));

            using var reloaded = new RoutingSettings(path); // the dropped key stays dropped — an unrelated save never brings it back
            Assert.False(reloaded.Policy.ObservesDns);
            Assert.Null(reloaded.MergeRules(null, setDefault: false, defaultRaw: null));
            Assert.DoesNotContain("ObserveDns", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Domain_Row_Presence_Alone_Wants_Observation_A_Disabled_One_Does_Not()
    {
        // Decision 11 as #353 left it: observation runs when ANY enabled domain row exists; ip/app rows never ask for
        // DNS. (The explicit capture flag that used to OR in is retired — a row IS the wish.)
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeRules([Row("d1", "domain", "^mail\\.", "gateway", "gw-1")], setDefault: false, defaultRaw: null));
            Assert.True(r.Policy.ObservesDns); // a domain row steers via DNS → observation

            Assert.Null(r.MergeRules([Row("d1", "domain", "^mail\\.", "gateway", "gw-1", enabled: false)], setDefault: false, defaultRaw: null));
            Assert.False(r.Policy.ObservesDns); // disabled rows answer nothing — not even the wish

            Assert.Null(r.MergeRules([Row("i1", "ip", "10.0.0.0/8", "local"), Row("a1", "app", "one", "block")], setDefault: false, defaultRaw: null));
            Assert.False(r.Policy.ObservesDns); // ip/app rows never need DNS…

            Assert.Null(r.MergeRules([Row("d1", "domain", "^mail\\.", "gateway", "gw-1")], setDefault: false, defaultRaw: null));
            Assert.True(r.Policy.ObservesDns); // …and re-adding the domain row re-arms it — the wish rides the table alone
        }
        finally { File.Delete(path); }
    }

    // ---- DNS egress — fixed since #352 (the keys left the persisted shape) ------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dns_Keys_Are_Ignored_On_Load_And_Never_Written_Again()
    {
        var path = TempPath();
        try
        {
            // #352: DNS egress is FIXED — a file still carrying the retired keys loads as if they were not there…
            File.WriteAllText(path, """{"DnsMode":"system","DnsProviders":["cloudflare","ftp://nope/"]}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode); // …the fixed projection answers…
            Assert.Equal(["system"], r.DnsProviders); // …the fixed chain — the stored mode and chain never surface.
            // The self-heal logs what it drops (the spec #352's mitigation). The ring is global and 500 lines deep, so the
            // phrase is matched over the WHOLE ring — an index mark would go stale (or empty) under parallel test load.
            Assert.Contains(IdNet.Client.AppLog.Entries(),
                e => e.Level == IdNet.Core.Logging.LogLevel.Warn && e.Message.Contains("retired DNS egress keys"));

            // …and the next save drops them from the file (the one-shot shape self-heal).
            Assert.Null(r.MergeRules(null, setDefault: false, defaultRaw: null));
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("DnsMode", raw);
            Assert.DoesNotContain("DnsProviders", raw);

            using var reloaded = new RoutingSettings(path); // the dropped keys stay dropped — and an unrelated save never brings them back
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, reloaded.DnsMode);
            Assert.Equal(["system"], reloaded.DnsProviders);
            Assert.Null(r.MergeRules(null, setDefault: false, defaultRaw: null));
            Assert.DoesNotContain("DnsMode", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- transport (plan tcp-data-transport) ---------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Transport_Defaults_To_Udp_And_Persists_Only_An_Explicit_Tcp()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Equal(DataTransport.Udp, r.Transport); // a fresh machine (no key yet) reads as udp

            Assert.Null(r.SetTransport("tcp"));           // the user picks TCP…
            Assert.Equal(DataTransport.Tcp, r.Transport);  // …memory flips at once…
            Assert.Contains("\"Transport\":\"tcp\"", File.ReadAllText(path)); // …and the file carries it

            using (var reloaded = new RoutingSettings(path)) // round-trip: a fresh process reads tcp back
            {
                Assert.Equal(DataTransport.Tcp, reloaded.Transport);
            }

            Assert.Null(r.SetTransport(" UDP "));          // tolerant input; back to udp removes the key entirely…
            Assert.Equal(DataTransport.Udp, r.Transport);
            Assert.DoesNotContain("Transport", File.ReadAllText(path)); // …so a machine that never switches keeps the old file shape
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Transport_Rejects_Unknown_Values_And_Keeps_The_Stored_Choice()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            var bad = r.SetTransport("carrier-pigeon"); // the CLI's and the API's wording, from one place
            Assert.NotNull(bad);
            Assert.Contains("use udp or tcp", bad);
            Assert.Equal(DataTransport.Udp, r.Transport);
            Assert.Null(r.SetTransport("tcp"));
            var bad2 = r.SetTransport("quic");
            Assert.NotNull(bad2);
            Assert.Contains("use udp or tcp", bad2);
            Assert.Equal(DataTransport.Tcp, r.Transport); // a rejected set changes nothing — the stored choice stands
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Invalid_Transport_On_Disk_Reads_As_Udp_And_Keeps_The_Rest()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"Rules":[{"Id":"l1","Kind":"ip","Match":"10.9.8.0/24","Action":"local"}],"RouteMode":"mesh","Transport":"carrier-pigeon"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(DataTransport.Udp, r.Transport); // garbage never reaches connect…
            Assert.Single(r.Rules);                       // …and the rest of the file still loads, the retired RouteMode key ignored
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Hand_Edited_Transport_Hot_Reloads_Memory()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            File.WriteAllText(path + ".tmp", """{"Rules":[],"Transport":"tcp"}""");
            File.Move(path + ".tmp", path, overwrite: true);

            await Wait.UntilAsync(() => r.Transport == DataTransport.Tcp, TimingBudget.Beat(250)); // the watcher debounce is 150 ms — the old 5 s deadline as a ratio of the sampling beat, allow slow CI filesystems

            Assert.Equal(DataTransport.Tcp, r.Transport);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Stale_FullTunnel_Key_Is_Ignored_And_Dropped_On_Save()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"Rules":[],"FullTunnel":true,"RouteMode":"apps"}""");
            using var r = new RoutingSettings(path); // unknown keys: read straight through
            Assert.Empty(r.Rules);
            Assert.Equal(DataTransport.Udp, r.Transport);
            Assert.Null(r.MergeRules(null, setDefault: false, defaultRaw: null)); // the next save rewrites the store's own shape…
            var saved = File.ReadAllText(path);
            Assert.DoesNotContain("FullTunnel", saved); // …and both dead keys are gone
            Assert.DoesNotContain("RouteMode", saved);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- leak guard (issue #490) -------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LeakGuard_Defaults_Off_And_Persists_Only_An_Explicit_True()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.False(r.LeakGuard); // a fresh machine (no key) reads as off

            Assert.Null(r.SetLeakGuard(true));        // the user opts in…
            Assert.True(r.LeakGuard);                 // …memory flips at once…
            Assert.Contains("\"LeakGuard\":true", File.ReadAllText(path)); // …and only the explicit true lands in the file

            using (var reloaded = new RoutingSettings(path)) // round-trip: a fresh process reads true back
            {
                Assert.True(reloaded.LeakGuard);
            }

            Assert.Null(r.SetLeakGuard(false));       // back to off removes the key entirely…
            Assert.False(r.LeakGuard);
            Assert.DoesNotContain("LeakGuard", File.ReadAllText(path)); // …so a machine that never enables it keeps the old file shape
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LeakGuard_Absent_Key_Reads_Off_And_Garbage_Does_Not_Enable()
    {
        var path = TempPath();
        try
        {
            // A pre-feature file (no LeakGuard key) is off — the absent key IS the migration for every existing install.
            File.WriteAllText(path, """{"Rules":[],"Transport":"tcp"}""");
            using var r = new RoutingSettings(path);
            Assert.False(r.LeakGuard); // absent = off
            Assert.Equal(DataTransport.Tcp, r.Transport); // …and the rest of the file still loads

            // A hand-edited true survives; garbage reads as off, never a crash.
            File.WriteAllText(path, """{"Rules":[],"LeakGuard":true}""");
            using (var on = new RoutingSettings(path))
            {
                Assert.True(on.LeakGuard);
            }

            File.WriteAllText(path, """{"Rules":[{"Id":"l1","Kind":"ip","Match":"10.9.8.0/24","Action":"local"}],"LeakGuard":"yes"}""");
            using (var garbage = new RoutingSettings(path))
            {
                Assert.False(garbage.LeakGuard);       // a hand-edited non-boolean reads as off — never a crash, never a reseed
                Assert.Equal("10.9.8.0/24", Assert.Single(garbage.Rules).Match); // …and the rules table survives (the malformed key must not throw the whole deserialize)
            }
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- the Changed event (plan leak-guard-yields-this-device #172) ---------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Changed_Fires_On_The_Save_Thread_With_The_Applied_State()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            string? seenDuringEvent = "unset";
            var threadId = -1;
            var saveThreadId = -1;
            r.Changed += () =>
            {
                seenDuringEvent = r.Default; // the gate is held — the just-applied state is visible
                threadId = Environment.CurrentManagedThreadId;
            };
            saveThreadId = Environment.CurrentManagedThreadId;

            Assert.Null(r.MergeRules(null, setDefault: true, defaultRaw: "gw-1"));
            Assert.Equal("gw-1", seenDuringEvent); // fired synchronously, with the new default readable
            Assert.Equal(saveThreadId, threadId);  // …on the caller's thread
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Changed_Fires_On_External_Reload_But_Not_At_Construction()
    {
        var path = TempPath();
        try
        {
            // Construction never fires; a settled reload fires once; a corrupt rewrite that keeps the last good state fires nothing.
            File.WriteAllText(path, """{"Rules":[],"Default":"gw-1"}""");
            var fired = 0;
            using var r = new RoutingSettings(path);
            Assert.Equal(0, fired); // the constructor's initial load is not a "change"

            r.Changed += () => Interlocked.Increment(ref fired);
            await HandEditAsync(path, """{"Rules":[],"Default":"gw-9"}""", () => r.Default == "gw-9");
            await Task.Delay(300); // margin beat — let any stray second event land before counting
            Assert.Equal(1, fired);

            await HandEditAsync(path, "{ corrupt", () => r.Default == "gw-9"); // no change of state — the last-good reload never fires
            await Task.Delay(500);  // a documented margin beat
            Assert.Equal(1, fired);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- a failed disk write (#317): memory stays authoritative ---------------------------------------------------------

    /// <summary>A store whose every save fails: a DIRECTORY squats on the target itself, so the secret writer's rename
    /// over it fails on every OS (#442: the temp is now randomly suffixed, so only the target can block a save).
    /// File.Exists is false for a directory, so the store loads defaults. The unique folder name doubles as the AppLog
    /// marker (the exception names the path).</summary>
    private static (string Dir, string Path) UnwritableStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-test-unwritable-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "routing.json");
        Directory.CreateDirectory(path);
        return (dir, path);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Save_Keeps_The_Merged_Table_Live_Fires_Changed_And_Warns_Once()
    {
        var (dir, path) = UnwritableStore();
        try
        {
            using var r = new RoutingSettings(path);
            var changed = 0;
            r.Changed += () => changed++;

            Assert.Null(r.MergeRules([Row("b1", "ip", "10.0.0.0/8", "block")], setDefault: false, defaultRaw: null)); // no error for a change that IS live

            Assert.Equal("b1", Assert.Single(r.Rules).Id);
            Assert.Equal(RouteActionKind.Block, r.Policy.Effective(new RouteQuery { Destination = IPAddress.Parse("10.1.2.3") }).Kind); // the packet path enforces it
            Assert.Equal(1, changed);
            Assert.False(File.Exists(path));
            Assert.Equal(1, IdNet.Client.AppLog.Entries().Count(e => e.Level == IdNet.Core.Logging.LogLevel.Warn
                && e.Message.StartsWith("routing.json: could not save", StringComparison.Ordinal) && e.Message.Contains(Path.GetFileName(dir))));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Save_Still_Applies_Every_Setter()
    {
        var (dir, path) = UnwritableStore();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetDirect("off"));
            Assert.False(r.Direct);
            Assert.Null(r.SetTransport("tcp"));
            Assert.Equal(DataTransport.Tcp, r.Transport);
            Assert.Null(r.MergeRules([Row("d1", "domain", "^mail\\.", "block")], setDefault: false, defaultRaw: null));
            Assert.True(r.Policy.ObservesDns); // the policy re-apply ran after the failed write — a live session installs its DNS plumbing
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static async Task HandEditAsync(string path, string json, Func<bool> reloaded)
    {
        File.WriteAllText(path + ".tmp", json);
        File.Move(path + ".tmp", path, overwrite: true);
        await Wait.UntilAsync(reloaded, TimingBudget.Beat(250)); // the watcher debounce is 150 ms — the old 5 s deadline as a ratio of the sampling beat, allow slow CI filesystems

        Assert.True(reloaded(), "the watcher did not reload the hand edit in time");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Saved_Routing_File_Is_Born_0600()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // mode bits are a Unix concept
        }

        const UnixFileMode secret = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var path = TempPath();
        new RoutingSettings(path).MergeRules(null, setDefault: false, defaultRaw: null); // any save will do — the file is born here
        Assert.Equal(secret, File.GetUnixFileMode(path)); // #211: born 0600, not published at umask mode and chmod'd after
    }
}
