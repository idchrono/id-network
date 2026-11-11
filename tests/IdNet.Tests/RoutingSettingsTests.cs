using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Core.Mesh;
using Xunit;
using AppGroup = IdNet.Client.Tunnel.AppGroup;

namespace IdNet.Tests;

/// <summary>The machine-local routing settings store (<c>~/.config/idnet/routing.json</c>): the LAN-bypass subnets,
/// moved out of profiles because they have no server-side meaning. Covers defaults and roundtrip; a pre-move profiles.json's
/// per-profile LocalSubnets is not read (old-format keys just fall back to the defaults).</summary>
public class RoutingSettingsTests
{
    private static string TempPath(string tag = "routing") => Path.Combine(Path.GetTempPath(), $"idnet-test-{tag}-{Guid.NewGuid():N}.json");

    [Fact]
    public void Missing_File_Yields_Default_Lan()
    {
        var r = new RoutingSettings(TempPath());
        Assert.Equal(new[] { "192.168.1.0/24" }, r.LocalSubnets);
    }

    [Fact]
    public void Corrupt_File_Reseed_To_Default_Lan()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json at all");
            Assert.Equal(new[] { "192.168.1.0/24" }, new RoutingSettings(path).LocalSubnets);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SetLocalSubnets_Trims_Drops_Empties_And_Roundtrips()
    {
        var path = TempPath();
        try
        {
            new RoutingSettings(path).SetLocalSubnets([" 10.0.0.0/8 ", "192.168.5.0/24", "", "   "]);

            Assert.Equal(new[] { "10.0.0.0/8", "192.168.5.0/24" }, new RoutingSettings(path).LocalSubnets);
            var raw = File.ReadAllText(path); // the store's own shape (PascalCase, like profiles.json)
            Assert.Contains("\"LocalSubnets\":[\"10.0.0.0/8\",\"192.168.5.0/24\"]", raw);

            new RoutingSettings(path).SetLocalSubnets([]); // an explicit empty list is allowed — the user cleared it
            Assert.Empty(new RoutingSettings(path).LocalSubnets);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DesktopApp_Ignores_An_Old_Per_Profile_LocalSubnets_On_First_Start()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","LocalSubnets":["10.20.30.0/24"]}],"Active":"p1"}""");

            var app = new DesktopApp(profilesPath: profiles, statsPath: TempPath("stats"),
                accessRulesPath: TempPath("access"), routingPath: routing, updateSettingsPath: TempPath("updates"));
            try
            {
                Assert.Equal(new[] { RoutingSettings.DefaultLan }, app.Routing.LocalSubnets); // the old per-profile key is not read: the default LAN
                Assert.False(File.Exists(routing));                                                // …and nothing seeds routing.json
            }
            finally { app.Dispose(); }
        }
        finally
        {
            File.Delete(profiles); if (File.Exists(routing))
            {
                File.Delete(routing);
            }
        }
    }

    [Fact]
    public void DesktopApp_Starts_On_Old_Format_Profiles_And_Routing_Files_With_Defaults_For_The_Retired_Keys()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        var stats = TempPath("stats");
        var access = TempPath("access");
        try
        {
            // Retired profiles.json keys: the file-level Mode plus per-profile Stealth, LocalSubnets and DnsMode/DohProvider.
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","Host":"192.0.2.7","Stealth":true,"LocalSubnets":["10.20.30.0/24"],"DnsMode":"gateway","DohProvider":"google"}],"Active":"p1","Mode":"extended"}""");
            // Retired routing.json keys: FullTunnel, the top-level AllowedApps list, ExitRulesEnabled, the removed "apps" route mode
            // and a rule that applies by its gateway.
            File.WriteAllText(routing, """{"LocalSubnets":["10.9.8.0/24"],"FullTunnel":true,"AllowedApps":["com.a"],"ExitRulesEnabled":false,"RouteMode":"apps","ExitNodes":{"Default":"gw-1","Rules":[{"Id":"r1","Pattern":"old\\.example$","Gateway":"gw-2"}]}}""");

            var app = new DesktopApp(profilesPath: profiles, statsPath: stats, accessRulesPath: access, routingPath: routing, updateSettingsPath: TempPath("updates"));
            try
            {
                var p = Assert.IsType<Profile>(app.ActiveProfile);           // the profile itself loads…
                Assert.Equal(("p1", "192.0.2.7"), (p.Id, p.Host));
                Assert.Equal(new[] { "10.9.8.0/24" }, app.Routing.LocalSubnets); // …and so do the current routing keys,
                Assert.Equal(RouteMode.Mesh, app.Routing.RouteMode);            // while an unknown mode takes the generic fallback,
                Assert.Empty(app.Routing.AppGroups);                            // the top-level app list is not read,
                Assert.Empty(app.Routing.TunnelApps);
                Assert.Equal(["old\\.example$"], app.Routing.ExitRules.Select(r => r.Pattern)); // the rule names its gateway — that IS the current shape, it loads,
                Assert.True(app.Routing.DomainRulesEnabled);                    // ExitRulesEnabled switches nothing off
                Assert.Equal("gw-1", app.Routing.DefaultExitNodeId);
            }
            finally { app.Dispose(); }
        }
        finally
        {
            foreach (var f in new[] { profiles, routing, stats, access })
            {
                if (File.Exists(f))
                {
                    File.Delete(f);
                }
            }
        }
    }

    // ---- exit-node routing block (plan exit-node-domain-rules) ---------------------------------

    [Fact]
    public void ExitNodes_Roundtrip_Preserves_Default_And_Rule_Order()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.DefaultExitNodeId); // a fresh file has no opinion yet
            Assert.Equal(0, r.Policy.RuleCount);

            var err = r.SetExitNodes("gw-aaaa", [new IdNet.Client.Tunnel.ExitNodeRule("", "example\\.ru$", "gw-bbbb"), new IdNet.Client.Tunnel.ExitNodeRule("", "mail\\.", "gw-cccc")]);
            Assert.Null(err);
            Assert.Equal("gw-aaaa", r.DefaultExitNodeId);

            using var reloaded = new RoutingSettings(path); // a fresh process sees the same policy, in order
            Assert.Equal("gw-aaaa", reloaded.DefaultExitNodeId);
            Assert.Equal(2, reloaded.Policy.RuleCount);
            Assert.Equal(new[] { "example\\.ru$", "mail\\." }, reloaded.ExitRules.Select(x => x.Pattern));
            Assert.Equal(new[] { "gw-bbbb", "gw-cccc" }, reloaded.ExitRules.Select(x => x.Gateway)); // each rule names its gateway — the static section it belongs to
            Assert.All(reloaded.ExitRules, x => Assert.False(string.IsNullOrEmpty(x.Id))); // ids were minted for the id-less rows

            var raw = File.ReadAllText(path);
            Assert.Contains("\"LocalSubnets\":[\"192.168.1.0/24\"]", raw); // subnets survive a policy save (read-modify-write)
            Assert.Contains("\"ExitNodes\"", raw);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_File_Without_An_ExitBlock_Stays_In_Its_Minimal_Shape()
    {
        var path = TempPath();
        try
        {
            // A pre-feature file: only the subnets key. Loading it must not invent a policy...
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"]}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(new[] { "10.9.8.0/24" }, r.LocalSubnets);
                Assert.Null(r.DefaultExitNodeId);
                Assert.Empty(r.ExitRules);
                Assert.Empty(r.Policy.Candidates(["example.ru"])); // no opinion at all — the selection pick path decides
            }

            // ...and a subnets-only save must not start writing an empty ExitNodes block (upgrade keeps the old shape).
            new RoutingSettings(path).SetLocalSubnets(["10.9.8.0/24", "172.16.0.0/12"]);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("ExitNodes", raw);

            // Clearing an empty policy is likewise a no-op on the file shape (the UI's first save of nothing).
            new RoutingSettings(path).SetExitNodes(null, []);
            Assert.DoesNotContain("ExitNodes", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void SetExitNodes_Rejects_Bad_Regex_Empty_Gateway_And_Oversized_Patterns()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetDefaultExitNode("gw-1")); // a valid default persists first

            var badRegex = r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "(unclosed", "gw-bbbb")]);
            Assert.Contains("bad regex", badRegex);

            var emptyGateway = r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "example\\.ru$", "  ")]);
            Assert.Contains("gateway must be a non-empty node id", emptyGateway);

            var tooLong = r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", new string('a', RoutingSettings.MaxPatternLength + 1), "gw-bbbb")]);
            Assert.Contains($"longer than {RoutingSettings.MaxPatternLength}", tooLong);

            var badDefault = r.SetExitNodes("   ", []);
            Assert.NotNull(badDefault); // a whitespace default is not an id

            // Rejections never touch disk or the live policy:
            Assert.Equal("gw-1", r.DefaultExitNodeId);
            Assert.Equal(0, r.Policy.RuleCount);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void AddRemove_ExitRules_Manage_Order_And_Minted_Ids()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.AddExitRule("gw-1", "one\\."));
            Assert.Null(r.AddExitRule("gw-2", "two\\.")); // each add names the gateway — the static section the rule joins

            // Insert before the first rule — order is priority (first matching rule wins).
            Assert.Null(r.AddExitRule("gw-0", "zero\\.", beforeId: r.ExitRules[0].Id));
            Assert.Equal(new[] { "zero\\.", "one\\.", "two\\." }, r.ExitRules.Select(x => x.Pattern));

            var ids = r.ExitRules.Select(x => x.Id).ToList();
            Assert.Equal(3, ids.Distinct().Count()); // minted uniquely per rule

            Assert.True(r.RemoveExitRule(ids[1])); // by id — drops exactly "one\\."
            Assert.Equal(new[] { "zero\\.", "two\\." }, r.ExitRules.Select(x => x.Pattern));

            Assert.False(r.RemoveExitRule("no-such-id"));
            Assert.True(r.RemoveExitRule("two\\.")); // or every rule with that exact pattern
            Assert.Single(r.ExitRules);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void SetDefaultExitNode_Sets_Clears_And_Validates()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetDefaultExitNode("gw-1"));
            Assert.Equal("gw-1", r.DefaultExitNodeId);

            Assert.NotNull(r.SetDefaultExitNode("   ")); // whitespace is not an id
            Assert.Equal("gw-1", r.DefaultExitNodeId); // unchanged by the rejected write

            Assert.Null(r.SetDefaultExitNode(null));
            Assert.Null(r.DefaultExitNodeId);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task External_File_Edit_Hot_Reloads_The_Shared_Policy()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes("gw-1", []));

            var changed = 0;
            r.Policy.Changed += () => Interlocked.Increment(ref changed);

            // An external writer (the CLI, a hand edit) rewrites the file — atomic tmp+move like any editor. A legacy Groups key + rule Group ref on disk are unknown keys: every rule reaches the live policy by its gateway.
            File.WriteAllText(path + ".tmp", """{"LocalSubnets":["192.168.1.0/24"],"ExitNodes":{"Default":"gw-2","Groups":[{"Name":"Work","Gateway":"gw-3"}],"Rules":[{"Id":"r1","Pattern":"example\\.ru$","Gateway":"gw-3","Group":"work"}]}}""");
            File.Move(path + ".tmp", path, overwrite: true);

            var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is 150 ms — allow slow CI filesystems
            while (r.DefaultExitNodeId != "gw-2" && r.Policy.RuleCount == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.Equal("gw-2", r.DefaultExitNodeId); // the live store picked up the external edit...
            Assert.Single(r.ExitRules);                 // ...without a reconnect or re-read by anyone else
            Assert.Equal(1, r.Policy.RuleCount);        // ...and its rule is applied in the shared policy hot:
            Assert.Contains("gw-3", r.Policy.Candidates(["example.ru"]));
            Assert.True(changed >= 1, "the shared policy must fire Changed on an external edit");

            // A corrupt rewrite keeps the last good state (a partial write in flight).
            File.WriteAllText(path, "{ not json at all");
            await Task.Delay(700);
            Assert.Equal("gw-2", r.DefaultExitNodeId);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- observe-only capture flag + bulk add-from-capture (plan exit-node-domain-capture) -------------------

    [Fact]
    public void ObserveDns_Flag_Roundtrips_And_Files_Without_The_Key_Read_As_Off()
    {
        var path = TempPath();
        try
        {
            // A file with no ObserveDns key at all — it must read as OFF (observation follows rule presence)…
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"]}""");
            using (var plain = new RoutingSettings(path))
            {
                Assert.False(plain.ObserveDns);
                Assert.False(plain.Policy.WantsObservation); // zero rules + flag off: no observation
            }

            // …and a subnets-only save must not start writing an ObserveDns key (the file stays minimal).
            new RoutingSettings(path).SetLocalSubnets(["10.9.8.0/24"]);
            Assert.DoesNotContain("ObserveDns", File.ReadAllText(path));

            // Setting it ON persists and survives a restart; setting OFF again removes the key (WhenWritingNull keeps the file minimal).
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetObserveDns(true));
            Assert.True(r.ObserveDns);
            Assert.Contains("\"ObserveDns\":true", File.ReadAllText(path));

            using (var reloaded = new RoutingSettings(path)) { Assert.True(reloaded.ObserveDns); } // a fresh process sees the flag…
            Assert.Null(r.SetObserveDns(false));
            Assert.False(new RoutingSettings(path).ObserveDns);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Observe_Flag_Alone_Turns_On_Observation_With_Zero_Rules_And_Fires_Changed()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path); // zero rules, flag off — the fresh-machine state this feature solves for
            Assert.False(r.Policy.WantsObservation);

            var changed = 0;
            r.Policy.Changed += () => Interlocked.Increment(ref changed);

            Assert.Null(r.SetObserveDns(true)); // flipping ONLY the flag…
            Assert.True(r.Policy.WantsObservation);   // …wishes observation with zero rules (the engine installs its plumbing)…
            Assert.Empty(r.Policy.Candidates(["example.ru"])); // …while expressing NO routing opinion at all — the pick path is untouched
            Assert.Equal(1, changed);                    // …and fires Changed so a live session re-applies without reconnect

            r.SetObserveDns(true);                      // an equivalent re-set (same content) must stay silent…
            Assert.Equal(1, changed);                   // hot reloads never churn plumbing over an unchanged file
            Assert.Null(r.SetObserveDns(false));        // …and off again fires for the teardown direction too
            Assert.False(r.Policy.WantsObservation);
            Assert.Equal(2, changed);

            using var reloaded = new RoutingSettings(path); // and a fresh process sees the same state: flag off, zero rules — no observation (the pre-feature default)
            Assert.False(reloaded.ObserveDns);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void AddExitRules_Bulk_Validates_Skips_Already_Covered_And_Is_Idempotent()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.AddExitRule("gw-0", "existing\\.example")); // one pre-existing rule

            var res = r.AddExitRules("gw-1", ["a.example", "b.example", "c.example"]); // the positional gateway IS the static section every added rule joins
            Assert.Null(res.Error);
            Assert.Equal(3, res.Added);
            Assert.Equal(4, r.ExitRules.Count);                       // all three appended…
            Assert.All(r.ExitRules.Skip(1), x => Assert.Equal("gw-1", x.Gateway)); // …all for the one gateway given
            Assert.All(r.ExitRules, x => Assert.False(string.IsNullOrEmpty(x.Id))); // ids minted like every other add

            var again = r.AddExitRules("gw-1", ["a.example", "b.example"]); // idempotent re-run: nothing new…
            Assert.Null(again.Error);
            Assert.Equal(0, again.Added);
            Assert.Equal(2, again.Skipped);                            // …the already-covered patterns are skipped by exact pattern match
            Assert.Equal(4, r.ExitRules.Count);                        // …and the list is untouched

            var bad = r.AddExitRules("gw-1", ["ok.example", "(unclosed"]); // validate ALL first: one bad regex…
            Assert.Contains("bad regex", bad.Error);                   // …rejects the whole batch — nothing half-persisted
            Assert.Equal(4, r.ExitRules.Count);

            var empty = r.AddExitRules("gw-1", []);                    // an empty capture list is a reported no-op, not a silent success
            Assert.NotNull(empty.Error);

            var emptyGateway = r.AddExitRules("  ", ["d.example"]);    // a batch naming no gateway…
            Assert.Contains("gateway must be a non-empty node id", emptyGateway.Error); // …errors before anything is persisted:
            Assert.Equal(4, r.ExitRules.Count);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- static per-exit-node sections: rules name their gateway, per-gateway off switches (plan static-exit-node-groups) -------------

    [Fact]
    public void Retired_Group_And_AppGroups_Keys_Are_Ignored_On_Load_And_Never_Written_Back() // the no-migration contract (issue #119)
    {
        var path = TempPath();
        try
        {
            // A pre-plan file: the retired Groups key, a rule carrying a Group ref (and one without any), retired AppGroups with per-group flags.
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Default":"gw-1","Groups":[{"Name":"Work","Gateway":"gw-w"}],"Rules":[{"Id":"r1","Pattern":"old\\.example$","Gateway":"gw-2"},{"Id":"r2","Pattern":"work\\.example$","Gateway":"gw-w","Group":"Work"}],"AppGroups":[{"Name":"Browsers","Gateway":"gw-2","Apps":["firefox"],"Enabled":false}]}}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(new[] { "r1", "r2" }, r.ExitRules.Select(x => x.Id)); // every rule is read now — a legacy Group ref is an unknown key, and the row the old loader dropped applies like any other:
                Assert.Equal(2, r.Policy.RuleCount);
                Assert.Contains("gw-2", r.Policy.Candidates(["old.example"]));
                Assert.Contains("gw-w", r.Policy.Candidates(["work.example"]));
                Assert.Empty(r.AppGroups);    // the retired AppGroups key is unknown too — app assignments start empty, nothing is migrated
                Assert.Empty(r.AppGroupsOff); // ...and so do the off switches
                Assert.Empty(r.DomainGroupsOff);
                Assert.Null(r.SetDefaultExitNode("gw-3")); // any save rewrites the file in the current shape
            }

            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("Groups", raw);    // no legacy key survives a save —
            Assert.DoesNotContain("\"AppGroups\"", raw); // ...no migration path exists
            using var reloaded = new RoutingSettings(path);
            Assert.Equal(new[] { "r1", "r2" }, reloaded.ExitRules.Select(x => x.Id)); // and the read rules survive it unchanged
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Old_Format_File_With_ExitRulesEnabled_Loads_And_The_Key_Is_Gone_After_Save()
    {
        var path = TempPath();
        try
        {
            // An old-format file: the retired ExitRulesEnabled switch plus two plain rules — every row is read, no membership needed (plan static-exit-node-groups).
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"ExitRulesEnabled":false,"ExitNodes":{"Default":"gw-1","Rules":[{"Id":"r1","Pattern":"old\\.example$","Gateway":"gw-2"},{"Id":"r2","Pattern":"work\\.example$","Gateway":"gw-w"}]}}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(new[] { "10.9.8.0/24" }, r.LocalSubnets); // the file loads fine…
                Assert.True(r.DomainRulesEnabled);                  // …the retired key switches nothing off…
                Assert.Equal(new[] { "r1", "r2" }, r.ExitRules.Select(x => x.Id)); // …and both rules are read:
                Assert.Equal(2, r.Policy.RuleCount);
                Assert.Contains("gw-w", r.Policy.Candidates(["work.example"]));
                Assert.Contains("gw-2", r.Policy.Candidates(["old.example"]));

                Assert.Null(r.SetDefaultExitNode("gw-3")); // any save rewrites the file in the current shape
            }

            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("ExitRulesEnabled", raw);
            Assert.Contains("\"r2\"", raw);
            using var reloaded = new RoutingSettings(path);
            Assert.Equal("gw-3", reloaded.DefaultExitNodeId);
            Assert.Equal(new[] { "r1", "r2" }, reloaded.ExitRules.Select(x => x.Id));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Off_Lists_Roundtrip_Replace_Wholesale_And_Keep_Stored_When_Absent()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, [" gw-2 ", "local", "", "gw-2"])); // trimmed, deduped ordinally; "" (follow-the-target) is a legitimate member
            Assert.Equal(new[] { "gw-2", "local", "" }, r.DomainGroupsOff);
            Assert.Null(r.MergeExitBlock(false, null, null, null, null, ["", "gw-2"]));
            Assert.Equal(new[] { "", "gw-2" }, r.AppGroupsOff);
            Assert.Contains("\"DomainGroupsOff\":[\"gw-2\",\"local\",\"\"]", File.ReadAllText(path)); // PascalCase like every other key, "" serializes like any id

            using (var reloaded = new RoutingSettings(path)) // a fresh process sees both lists, order kept
            {
                Assert.Equal(new[] { "gw-2", "local", "" }, reloaded.DomainGroupsOff);
                Assert.Equal(new[] { "", "gw-2" }, reloaded.AppGroupsOff);
            }

            Assert.Null(r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-1")])); // an absent off key keeps both lists (tri-state: absent = no change)…
            Assert.Equal(new[] { "gw-2", "local", "" }, r.DomainGroupsOff);
            Assert.Equal(new[] { "", "gw-2" }, r.AppGroupsOff);

            Assert.Null(r.MergeExitBlock(false, null, null, [], null, [])); // …an explicit empty list clears both, and empty lists write no keys
            Assert.DoesNotContain("Off", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_Switched_Off_Domain_Section_Hides_Its_Rules_But_Keeps_Them()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes("gw-def", [
                new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-1"),
                new IdNet.Client.Tunnel.ExitNodeRule("", "b\\.", "gw-2"),
                new IdNet.Client.Tunnel.ExitNodeRule("", "c\\.", "local"),
            ]));
            Assert.Equal(3, r.Policy.RuleCount);

            Assert.Null(r.MergeExitBlock(false, null, null, ["gw-2"])); // only gw-2's static section goes off…
            Assert.Equal(2, r.Policy.RuleCount);                        // …its rule leaves the compiled policy…
            Assert.Contains("gw-1", r.Policy.Candidates(["a.example"]));
            Assert.DoesNotContain("gw-2", r.Policy.Candidates(["b.example"])); // …the domain falls through…
            Assert.Null(r.Policy.FirstRuleMatch(["b.example"]));              // …and no rule claims it anymore
            Assert.Equal(3, r.ExitRules.Count);                               // …while every rule stays stored,
            Assert.Contains("gw-2", r.ExitRules.Select(x => x.Gateway));      // …intact, for the UI to switch back on

            Assert.Null(r.MergeExitBlock(false, null, null, ["local"])); // the local section switches off the same way
            Assert.DoesNotContain("local", r.Policy.Candidates(["c.example"]));
            using var reloaded = new RoutingSettings(path); // a fresh process re-applies the same off state
            Assert.Equal(2, reloaded.Policy.RuleCount);
            Assert.Equal(new[] { "local" }, reloaded.DomainGroupsOff);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_Switched_Off_App_Section_Hides_Its_Assignments_But_Keeps_Them()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, null, [
                new AppGroup("ignored", "gw-1", ["firefox"]),
                new AppGroup("ignored", "local", ["org.telegram.desktop"]),
                new AppGroup("ignored", "gw-1", ["thunderbird"]), // a second entry for the same gateway merges into its static section
            ]));
            // Name is the gateway — what the caller sends is ignored, the section is static (plan static-exit-node-groups):
            Assert.Equal(new[] { "gw-1", "local" }, r.AppGroups.Select(g => g.Name));
            Assert.Equal(new[] { "firefox", "thunderbird" }, r.AppGroups.First(g => g.Gateway == "gw-1").Apps);
            Assert.All(r.AppGroups, g => Assert.Null(g.Enabled)); // the stored view carries no flag — the switch lives in the off-list

            Assert.Null(r.MergeExitBlock(false, null, null, null, null, ["gw-1"])); // gw-1's app section goes off…
            Assert.Equal(2, r.AppGroups.Count);                                   // …the stored view keeps both sections,
            Assert.False(r.AppGroups.First(g => g.Gateway == "gw-1").IsEnabled);   // …with the flag synthesized for the UI (dimmed),
            Assert.Equal(new[] { "firefox", "thunderbird" }, r.AppGroups.First(g => g.Gateway == "gw-1").Apps); // …assignments intact
            Assert.DoesNotContain("firefox", r.ActiveAppGroups.SelectMany(g => g.Apps)); // …while the engine view drops them —
            Assert.Contains("org.telegram.desktop", r.ActiveAppGroups.SelectMany(g => g.Apps)); // …the on-section stays

            Assert.Null(r.MergeExitBlock(false, null, null, null, null, ["gw-1", "local"])); // every section off = nothing app-routed…
            Assert.Empty(r.ActiveAppGroups.SelectMany(g => g.Apps));
            Assert.Equal(2, r.AppGroups.Count); // …but both sections survive to come back

            using var reloaded = new RoutingSettings(path); // a fresh process sees the same: stored intact, both off
            Assert.Equal(new[] { "gw-1", "local" }, reloaded.AppGroupsOff);
            Assert.Equal(new[] { "firefox", "thunderbird" }, reloaded.AppGroups.First(g => g.Gateway == "gw-1").Apps);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void First_Match_Wins_In_File_Order()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path); // overlapping patterns — file order decides the winner, as always;
            Assert.Null(r.SetExitNodes(null, [
                new IdNet.Client.Tunnel.ExitNodeRule("", "b\\.", "gw-2"),
                new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.|b\\.", "gw-1"),
            ]));

            Assert.Equal("gw-2", r.Policy.FirstRuleMatch(["b.example"])); // the FIRST rule in file order wins, whatever gateway it names
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Merge_Absent_Slots_Keep_Stored_And_Validate_The_Merged_Result()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes("gw-def", [new IdNet.Client.Tunnel.ExitNodeRule("", "mail\\.", "gw-x")]));
            Assert.Null(r.MergeExitBlock(false, null, null, ["gw-x"], null, ["gw-x"])); // off-lists to keep an eye on below

            // a rules-only merge keeps the stored default AND both off-lists — a present set replaces, an absent key keeps
            Assert.Null(r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "x\\.", "gw-x")]));
            Assert.Equal("gw-def", r.DefaultExitNodeId); // the absent default key did not clear the pick…
            Assert.Equal(new[] { "gw-x" }, r.DomainGroupsOff); // …nor either off-list

            // an incoming rule without a gateway is rejected on the MERGED result — nothing half-saved…
            var err = r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "y\\.", "  ")]);
            Assert.Contains("gateway must be a non-empty node id", err);
            using (var reloaded = new RoutingSettings(path)) // the failed merge left disk exactly as it was
            {
                Assert.Equal(new[] { "x\\." }, reloaded.ExitRules.Select(g => g.Pattern));
            }

            // clearing the rules keeps everything else — a rules=[] save with absent sibling keys (what the UI does)
            Assert.Null(r.MergeExitBlock(false, null, []));
            Assert.Equal("gw-def", r.DefaultExitNodeId); // still kept…
            Assert.Empty(r.ExitRules);                  // …while the explicit empty list cleared rules
            Assert.Equal(new[] { "gw-x" }, r.DomainGroupsOff); // …and both off-lists survived
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- the save-time gate (shared by every write path) -------------------------------------------------------

    [Fact]
    public void Validate_Checks_The_Default_Patterns_And_Gateways_Alonе() // plan static-exit-node-groups: no group entity to resolve anymore
    {
        // A whitespace default is not an id…
        Assert.Contains("the default exit-node must be a non-empty node id", RoutingSettings.Validate("   ", []));
        // …a bad pattern or an empty gateway names its row…
        Assert.Contains("rule #1: bad regex", RoutingSettings.Validate(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "(unclosed", "gw-x")]));
        Assert.Contains("rule #2: the gateway must be a non-empty node id",
            RoutingSettings.Validate(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "ok\\.", "gw-1"), new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "")]));
        // …and a clean set passes untouched.
        Assert.Null(RoutingSettings.Validate("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x")]));
    }

    // ---- advertised LAN subnets (plan exit-node-lan-access) ---------------------------------------------------

    [Fact]
    public void SetAdvertisedSubnets_Normalizes_Dedupes_And_Roundtrips()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Empty(r.AdvertisedSubnets); // a fresh store advertises nothing

            Assert.Null(r.SetAdvertisedSubnets([" 192.168.50.7/24 ", "192.168.50.0/24", "", "   ", "10.10.0.0/16"])); // host bits + a duplicate of the same subnet
            Assert.Equal(new[] { "192.168.50.0/24", "10.10.0.0/16" }, r.AdvertisedSubnets);

            var raw = File.ReadAllText(path); // canonical form on disk, and the key IS present while non-empty
            Assert.Contains("\"AdvertisedSubnets\":[\"192.168.50.0/24\",\"10.10.0.0/16\"]", raw);

            using (var reloaded = new RoutingSettings(path)) // a fresh process reads the same list back
            {
                Assert.Equal(new[] { "192.168.50.0/24", "10.10.0.0/16" }, reloaded.AdvertisedSubnets);
            }

            Assert.Null(r.SetAdvertisedSubnets([])); // an explicit empty list clears it…
            Assert.Empty(new RoutingSettings(path).AdvertisedSubnets);
            Assert.DoesNotContain("AdvertisedSubnets", File.ReadAllText(path)); // …and the key disappears again — pre-feature file shape for non-exit machines
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData(null, "192.168.50")]          // bare IP — no explicit prefix
    [InlineData("not-a-cidr", null)]          // garbage
    [InlineData("300.1.1.1/24", null)]        // octet out of range
    [InlineData(null, "0.0.0.0/7")]           // too broad — the policy floor
    [InlineData(null, "100.64.0.0/12")]       // claims mesh overlay space
    public void SetAdvertisedSubnets_Rejects_Unacceptable_Entries(string? bad, string? alsoBad)
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetAdvertisedSubnets(["192.168.50.0/24"])); // a good baseline first…

            var entries = new List<string>();
            if (bad is not null)
            {
                entries.Add(bad);
            }

            if (alsoBad is not null)
            {
                entries.Add(alsoBad);
            }

            var err = r.SetAdvertisedSubnets(entries);
            Assert.NotNull(err); // the bad value is refused with its reason…
            using (var reloaded = new RoutingSettings(path))           // …and nothing was written — a 400 must never leave a partial save
            {
                Assert.Equal(new[] { "192.168.50.0/24" }, reloaded.AdvertisedSubnets);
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

    // ---- machine-wide DNS egress (plan client-dns-modes, moved out of profiles 2026-10-08) -------------

    [Fact]
    public void Dns_Keys_Read_As_Defaults_Until_Set_And_Roundtrip()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode); // a pre-move file has no DNS keys — the defaults apply…
            Assert.Equal(["cloudflare", "google", "adguard"], r.DnsProviders); // …the never-set chain (plan dns-doh-failover-cache)
            r.SetLocalSubnets(["10.9.8.0/24"]); // …and an unrelated save must not start writing them (old shape kept)
            var shape = File.ReadAllText(path);
            Assert.DoesNotContain("DnsMode", shape);
            Assert.DoesNotContain("DnsProviders", shape);

            Assert.Null(r.SetDns("dns-forwarding", ["google", "https://dns.example/dns-query"])); // an ORDERED list of presets and URLs
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode);
            Assert.Equal(["google", "https://dns.example/dns-query"], r.DnsProviders);
            var raw = File.ReadAllText(path); // once set, the keys land in the store's PascalCase shape…
            Assert.Contains("\"DnsMode\":\"dns-forwarding\"", raw);
            Assert.Contains("\"DnsProviders\":[\"google\",\"https://dns.example/dns-query\"]", raw);
            Assert.Contains("\"LocalSubnets\":[\"10.9.8.0/24\"]", raw); // …without disturbing the other slots

            using var reloaded = new RoutingSettings(path); // a fresh process reads the same choice back — order kept
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, reloaded.DnsMode);
            Assert.Equal(["google", "https://dns.example/dns-query"], reloaded.DnsProviders);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void SetDns_System_Mode_Roundtrips_And_Keeps_The_Stored_Provider() // plan client-dns-system-mode
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetDns("dns-forwarding", ["google"]));
            Assert.Null(r.SetDns("system", null)); // no providers required — whatever is stored is kept
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
            Assert.Equal(["google"], r.DnsProviders);
            var raw = File.ReadAllText(path);
            Assert.Contains("\"DnsMode\":\"system\"", raw);
            Assert.Contains("\"DnsProviders\":[\"google\"]", raw);

            Assert.Null(r.SetDns(" SYSTEM ", null)); // tolerant input lands canonical
            Assert.Contains("\"DnsMode\":\"system\"", File.ReadAllText(path));

            using var reloaded = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, reloaded.DnsMode);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void SetDns_Validates_Before_Writing_And_Merges_Per_Slot()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetDns("system", null)); // a configured baseline

            Assert.Contains("unknown DNS mode 'split' — use dns-forwarding or system", r.SetDns("split", null)); // strict mode parse…
            Assert.Contains("use dns-forwarding or system", r.SetDns("tunnel-doh", null));  // …removed names are refused with the same hint (plan dns-two-mode-unification)…
            Assert.Contains("use dns-forwarding or system", r.SetDns("gateway", null));     // …both of them
            Assert.Contains("unknown DNS forwarder 'ftp://nope/' — use cloudflare, google, adguard, an https URL or an IPv4 address (optionally with :port)", r.SetDns(null, ["google", "ftp://nope/"])); // the FIRST bad entry names itself, shared #135 wording…
            Assert.Contains("unknown DNS forwarder '' — use", r.SetDns(null, [" "]));    // …and a blank entry is a bad entry (no silent default reset any more)
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);  // …a rejection changes nothing on disk or in memory…
            Assert.Equal(["cloudflare", "google", "adguard"], r.DnsProviders);  // …the never-set chain stays

            Assert.Null(r.SetDns(" DNS-Forwarding ", [" https://dns.example/dns-query ", "google"])); // entries trim, order lands…
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode);
            Assert.Equal(["https://dns.example/dns-query", "google"], r.DnsProviders);
            Assert.Contains("\"DnsMode\":\"dns-forwarding\"", File.ReadAllText(path));

            Assert.Null(r.SetDns(null, [])); // an EMPTY list is legal — configured "no providers"…
            Assert.Empty(r.DnsProviders);
            Assert.Contains("\"DnsProviders\":[]", File.ReadAllText(path)); // …and round-trips as empty, not as the defaults
            Assert.Null(r.SetDns(null, null));  // …an all-absent write is a persisted no-op that keeps both slots
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode);
            Assert.Empty(r.DnsProviders);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Stored_Empty_Dns_Providers_Read_Back_Empty_Across_Reloads() // #138: an explicitly saved empty chain is a configured choice…
    {
        // …and BOTH fresh-load paths — the plain load and the retired-key migration — must keep it empty instead of
        // letting it collapse into the never-set default chain (the engine degrades on it; see ClientDnsModesTests).
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"DnsMode":"dns-forwarding","DnsProviders":[]}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode);
                Assert.Empty(r.DnsProviders); // a fresh process reads the configured zero back as zero…
            }

            File.WriteAllText(path, """{"DnsMode":"direct-doh","DohProviders":[]}"""); // the retired shape: the migration clones it verbatim…
            using var legacy = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, legacy.DnsMode); // …the alias maps the mode…
            Assert.Empty(legacy.DnsProviders);                                              // …and the empty list stays empty
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Hand_Edited_Garbage_Dns_Values_Read_As_Defaults()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"DnsMode":"nonsense","DnsProviders":["ftp://x/"," google "],"DohProvider":"google"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode); // unknown → the default, never a crash
            Assert.Equal(["google"], r.DnsProviders);                            // per entry: garbage drops out, whitespace trims; the retired scalar key is ignored (#5)

            File.WriteAllText(path, """{"DohProvider":"google"}""");            // a pre-#131 file: its scalar key reads as NOTHING…
            using var legacy = new RoutingSettings(path);
            Assert.Equal(["cloudflare", "google", "adguard"], legacy.DnsProviders); // …so the default chain applies (no migration)
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData("tunnel-doh")]
    [InlineData("gateway")]
    public void Stored_Removed_Dns_Names_Read_As_System_And_A_Save_Rewrites_Them(string removed) // plan dns-two-mode-unification
    {
        var path = TempPath();
        try
        {
            // An old routing.json still carrying a removed mode name: it is not parseable, so the stored key reads as
            // "never set" — the system default applies. The retired scalar provider key reads as nothing (#5, no
            // migration): the default chain stands…
            File.WriteAllText(path, $$"""{"LocalSubnets":["10.9.8.0/24"],"DnsMode":"{{removed}}","DohProvider":"google"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
            Assert.Equal(["cloudflare", "google", "adguard"], r.DnsProviders);

            // …and the next save rewrites the file: the unparseable key is dropped entirely (the store's normalized shape),
            // the scalar provider key is gone for good.
            r.SetLocalSubnets(["10.9.8.0/24"]);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("DnsMode", raw);
            Assert.DoesNotContain("DohProvider", raw);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Dns_List_Takes_Mixed_Entries_Plain_Presets_And_Urls() // plan dns-forwarding #135
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetDns("dns-forwarding", ["192.168.1.1", "192.168.1.1:5300", "cloudflare"])); // the plain form rides beside presets…
            Assert.Equal(["192.168.1.1", "192.168.1.1:5300", "cloudflare"], r.DnsProviders);
            Assert.Contains("\"192.168.1.1:5300\"", File.ReadAllText(path)); // …and round-trips verbatim, order kept

            Assert.Contains("unknown DNS forwarder 'dns.example.com' — use cloudflare, google, adguard, an https URL or an IPv4 address (optionally with :port)", r.SetDns(null, ["dns.example.com"])); // a hostname is refused…
            Assert.Contains("unknown DNS forwarder '127.0.0.1'", r.SetDns(null, ["127.0.0.1"]));                    // …loopback is…
            Assert.Contains("unknown DNS forwarder '::1'", r.SetDns(null, ["::1"]));                                // …IPv6 is…
            Assert.Contains("unknown DNS forwarder '1.2.3.4:99999'", r.SetDns(null, ["1.2.3.4:99999"]));            // …an out-of-range port is…
            Assert.Contains("unknown DNS forwarder '0.0.0.0'", r.SetDns(null, ["0.0.0.0"]));                        // …and the unspecified address is
            Assert.Equal(["192.168.1.1", "192.168.1.1:5300", "cloudflare"], r.DnsProviders); // a rejection changed nothing

            File.WriteAllText(path, """{"DnsMode":"dns-forwarding","DnsProviders":["192.168.1.1","dns.example.com","cloudflare"]}"""); // a hand edit: the entry filter keeps the good ones…
            using var reloaded = new RoutingSettings(path);
            Assert.Equal(["192.168.1.1", "cloudflare"], reloaded.DnsProviders); // …a plain entry SURVIVES, the hostname drops out (plan dns-forwarding #135)
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- the one-time dns-forwarding migration (plan dns-forwarding #135; #134 deletes it with the alias) -----

    [Fact]
    public void Legacy_Direct_Doh_File_Migrates_On_First_Load_And_Is_Rewritten_Once()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"DnsMode":"direct-doh","DohProviders":["cloudflare","google"],"LocalSubnets":["10.9.8.0/24"]}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode); // the retired name reads through the migration alias…
            Assert.Equal(["cloudflare", "google"], r.DnsProviders);                   // …and the retired list key rides over verbatim
            Assert.Equal(["10.9.8.0/24"], r.LocalSubnets);                            // …the other slots survive the rewrite untouched

            var raw = File.ReadAllText(path); // the file is rewritten once, under the new names
            Assert.Contains("\"DnsMode\":\"dns-forwarding\"", raw);
            Assert.Contains("\"DnsProviders\":[\"cloudflare\",\"google\"]", raw);
            Assert.DoesNotContain("direct-doh", raw);
            Assert.DoesNotContain("\"DohProviders\"", raw);

            using var reloaded = new RoutingSettings(path); // a second load sees only the new shapes — and cannot rewrite again
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, reloaded.DnsMode);
            Assert.Equal(["cloudflare", "google"], reloaded.DnsProviders);
            Assert.Equal(raw, File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Migration_Carries_A_Plain_Entry_From_The_Legacy_List_Verbatim() // the spec's AC 1 exact case, with the #135 grammar in place
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"DnsMode":"direct-doh","DohProviders":["cloudflare","192.168.1.1"]}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode);
            Assert.Equal(["cloudflare", "192.168.1.1"], r.DnsProviders); // the plain entry survives migration AND the load filter
            var raw = File.ReadAllText(path);
            Assert.Contains("\"DnsProviders\":[\"cloudflare\",\"192.168.1.1\"]", raw); // rewritten once, new key, entry kept
            Assert.DoesNotContain("direct-doh", raw);
            Assert.DoesNotContain("\"DohProviders\"", raw);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Migration_Covers_Mode_Without_List_And_Skips_Files_Without_Old_Names()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"DnsMode":"direct-doh"}"""); // the retired mode alone migrates; the list stays never-set (= defaults)
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DnsForwarding, r.DnsMode);
            Assert.Equal(["cloudflare", "google", "adguard"], r.DnsProviders);
            Assert.DoesNotContain("direct-doh", File.ReadAllText(path));

            File.WriteAllText(path, """{"DnsMode":"dns-forwarding","DnsProviders":["google"]}"""); // a current file: bytes stay byte-identical — no rewrite
            var before = File.ReadAllText(path);
            using var fresh = new RoutingSettings(path);
            Assert.Equal(["google"], fresh.DnsProviders);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- full-tunnel / mesh-only connect mode (plan mesh-only-mode) ------------------------------------------

    // ---- app groups (plan traffic-rules-app-groups) -----------------------------------------------------------

    private static string AppGroupsText(RoutingSettings r) => string.Join(" | ", r.AppGroups.Select(g => $"{g.Name}@{g.Gateway}:{string.Join(",", g.Apps)}"));

    [Fact]
    public void App_Assignments_Roundtrip_Through_The_File()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Empty(r.AppGroups);
            Assert.Null(r.MergeExitBlock(false, null, null, null,
            [
                new AppGroup(" ignored ", " node-a ", [" firefox ", "firefox", "", "org.telegram.desktop"]),
                new AppGroup("ignored", "local", ["steam"]),
                new AppGroup("ignored", "", ["chromium"]),
                new AppGroup("ignored", "node-b", []), // an empty section stores nothing — there is no assignment to keep
            ]));

            // Stored per gateway (Name := the gateway, the caller's name ignored), ids trimmed, empties and repeats dropped.
            Assert.Equal("node-a@node-a:firefox,org.telegram.desktop | local@local:steam | @:chromium", AppGroupsText(r));
            // Tunnel apps = members of node and follow-target sections, in gateway order; "this device" members apart.
            Assert.Equal(["firefox", "org.telegram.desktop", "chromium"], r.TunnelApps);
            Assert.Equal(["steam"], r.LocalApps);

            var raw = File.ReadAllText(path);
            Assert.Contains("""Apps":[{"App":"firefox","Gateway":"node-a"},{"App":"org.telegram.desktop","Gateway":"node-a"},{"App":"steam","Gateway":"local"},{"App":"chromium","Gateway":""}]""", raw);
            Assert.DoesNotContain("AllowedApps", raw); // ExitNodes.Apps is the only app key: no top-level app list is written

            using (var reloaded = new RoutingSettings(path)) // a fresh process collects the flat entries back per gateway — ExitNodes.Apps is the truth
            {
                Assert.Equal(AppGroupsText(r), AppGroupsText(reloaded));
                Assert.Equal(["steam"], reloaded.LocalApps);
            }

            Assert.Null(r.MergeExitBlock(false, null, null, null, [])); // [] clears every assignment — the block goes with them
            Assert.Empty(r.AppGroups);
            Assert.DoesNotContain("ExitNodes", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_Top_Level_App_List_Is_Not_Read_And_Is_Dropped_By_The_Next_Write()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"LocalSubnets":[],"AllowedApps":["com.a","com.b"],"ExitNodes":{"Default":"node-a","Rules":[]}}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Empty(r.AppGroups);   // an unknown key falls back to the default: no app assignment…
                Assert.Empty(r.TunnelApps);  // …so no app is selected
                r.SetLocalSubnets(["10.0.0.0/8"]);
            }

            Assert.Equal("""{"LocalSubnets":["10.0.0.0/8"],"ExitNodes":{"Default":"node-a","Rules":[]}}""", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData("""{"LocalSubnets":["10.9.8.0/24"]}""")]
    [InlineData("""{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Default":"node-a","Rules":[]}}""")]
    [InlineData("""{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Default":"local","Rules":[{"Id":"1","Pattern":"x","Gateway":"n1"}]}}""")]
    public void A_File_Without_App_Keys_Keeps_Its_Exact_Shape_On_Every_Rewrite(string json)
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, json);
            using var r = new RoutingSettings(path);
            Assert.Empty(r.AppGroups);

            r.SetLocalSubnets(["10.9.8.0/24"]); // a full rewrite with the same content…
            Assert.Equal(json, File.ReadAllText(path));
            Assert.Null(r.MergeExitBlock(false, null, null, null)); // …and an exit-block merge that keeps the (empty) app assignments
            Assert.Equal(json, File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Hand_Edited_App_Assignments_Load_Leniently_The_First_Gateway_Wins_With_A_Warning()
    {
        var path = TempPath();
        var app = $"org.dup.{Guid.NewGuid():N}";  // unique: no parallel test can log these lines
        try
        {
            File.WriteAllText(path, $$"""
                {"LocalSubnets":[],"ExitNodes":{"Apps":[
                  {"App":" {{app}} ","Gateway":" node-a "},
                  {"App":"","Gateway":"node-a"},{"App":null,"Gateway":"node-a"},
                  {"App":"com.x","Gateway":"node-a"},{"App":" com.x ","Gateway":"local"},
                  {"App":"com.z","Gateway":"node-b"},{"Gateway":"no-app-here"}],
                 "AppGroupsOff":["node-b"]},
                 "AllowedApps":["com.not-read"]}
                """);
            using var r = new RoutingSettings(path);

            // Trimmed, empty / null ids dropped, a repeat inside a gateway kept once; an entry without an app stores no section.
            Assert.Equal("node-a@node-a:" + app + ",com.x | node-b@node-b:com.z", AppGroupsText(r));
            // One warning per problem and load (≥: a late watcher event on the hand-written file may reload it once more).
            Assert.True(CountLog($"routing.json: app “com.x” is assigned to two gateways: “node-a” and “local” — keeping “node-a”") >= 1);
            Assert.Equal([app, "com.x", "com.z"], r.TunnelApps); // the raw view keeps every assignment (AllowedApps is never read)…
            Assert.Equal([app, "com.x"], r.ActiveTunnelApps);    // …while the engine view drops the off gateway's app
            Assert.Equal(["node-b"], r.AppGroupsOff);   // the off-list loads next to the assignments, kept even for a gateway holding one app
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_Hand_Edit_Over_The_Node_Limit_Loads_As_Is_And_Never_Blocks_A_Rules_Save()
    {
        var path = TempPath();
        try
        {
            var apps = string.Join(",", Enumerable.Range(1, 9).Select(i => $$"""{"App":"app.{{i}}","Gateway":"node-{{i}}"}"""));
            File.WriteAllText(path, """{"LocalSubnets":[],"ExitNodes":{"Rules":[],"Apps":[""" + apps + "]}}");
            using var r = new RoutingSettings(path);
            Assert.Equal(9, r.AppGroups.Count); // loads as is — only writes are validated

            // A save that does not carry app assignments keeps them unvalidated — over the limit, or on a host that needs a node.
            Assert.Null(r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "x\\.", "gw-w")], null, null, null, requireAppGateway: true));
            using (var reloaded = new RoutingSettings(path))
            {
                Assert.Equal(9, reloaded.AppGroups.Count);
                Assert.Single(reloaded.ExitRules);
            }

            // Sending them back is a write: rejected, nothing changes.
            Assert.Equal("app assignments can use at most 8 different exit nodes (found 9)", r.MergeExitBlock(false, null, null, null, [.. r.AppGroups]));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Merge_Rejects_Every_Invalid_App_Assignment_List_Before_Writing_Any_Slot()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("ignored", "local", ["com.kept"])]));
            var before = File.ReadAllText(path);

            void Rejected(string expected, List<AppGroup> groups, bool requireAppGateway = false)
            {
                // The same merge also replaces the default and rules — none of them may land either.
                Assert.Equal(expected, r.MergeExitBlock(true, "node-new", [], null, groups, null, requireAppGateway));
                Assert.Equal(before, File.ReadAllText(path));
                Assert.Equal("local@local:com.kept", AppGroupsText(r));
                Assert.Null(r.DefaultExitNodeId);
            }

            Rejected("app “firefox” is assigned to two gateways: “node-a” and “local”", [new("A", "node-a", ["firefox"]), new("B", "local", [" firefox "])]);
            Rejected("app “firefox” needs an exit node or this device — this host picks a node per app, so there is no follow-the-target section", [new("A", " ", ["firefox"])], requireAppGateway: true);
            Rejected("app assignments can use at most 8 different exit nodes (found 9)", [.. Enumerable.Range(1, 9).Select(i => new AppGroup($"G{i}", $"node-{i}", [$"app.{i}"]))]);

            // Not chosen is fine where the host cannot pick a node per app (no gateway required)…
            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("A", "", ["firefox"])]));
            Assert.Equal("@:firefox", AppGroupsText(r));

            // …and the limit counts distinct NODES: 8 nodes (one named twice — its entries merge into one section) plus "this device" and not chosen pass.
            List<AppGroup> eight = [.. Enumerable.Range(1, 8).Select(i => new AppGroup($"G{i}", $"node-{i}", [$"app.{i}"])),
                new("Again", "node-1", []), new("Here", "local", ["app.local"]), new("Later", "", ["app.later"])];
            Assert.Null(r.MergeExitBlock(false, null, null, null, eight));
            Assert.Equal(10, r.AppGroups.Count);
            Assert.Equal(10, new RoutingSettings(path).AppGroups.Count);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void File_Without_A_RouteMode_Key_Reads_As_Full_And_An_Unrelated_Save_Adds_No_Key()
    {
        var path = TempPath();
        try
        {
            // Only the subnets key — it must read as full tunnel…
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"]}""");
            using (var keyless = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Full, keyless.RouteMode);
                Assert.False(keyless.MeshOnly);
            }

            // …and an unrelated save must not start writing a RouteMode key (full is written as NO key).
            new RoutingSettings(path).SetLocalSubnets(["10.9.8.0/24"]);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("RouteMode", raw);
            Assert.Equal("""{"LocalSubnets":["10.9.8.0/24"]}""", raw);

            Assert.Equal(RouteMode.Full, new RoutingSettings(path).RouteMode); // a fresh process still reads full from the untouched file
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- data-plane transport (plan tcp-data-transport) -------------------------------------------------------

    [Fact]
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

    [Fact]
    public void Transport_Rejects_Unknown_Values_And_Keeps_The_Stored_Choice()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetTransport("tcp"));
            Assert.Contains("unknown transport", r.SetTransport("quic"));
            Assert.NotNull(r.SetTransport(null));
            Assert.Equal(DataTransport.Tcp, r.Transport); // the rejected writes changed nothing
            using var reloaded = new RoutingSettings(path);
            Assert.Equal(DataTransport.Tcp, reloaded.Transport);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Invalid_Transport_On_Disk_Reads_As_Udp_And_Keeps_The_Rest()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"RouteMode":"mesh","Transport":"carrier-pigeon"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(DataTransport.Udp, r.Transport);            // garbage never reaches connect…
            Assert.Equal(new[] { "10.9.8.0/24" }, r.LocalSubnets);    // …and the rest of the file still loads
            Assert.True(r.MeshOnly);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Hand_Edited_Transport_Hot_Reloads_Memory()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            r.SetLocalSubnets(["192.168.1.0/24"]);
            File.WriteAllText(path + ".tmp", """{"LocalSubnets":["192.168.1.0/24"],"Transport":"tcp"}""");
            File.Move(path + ".tmp", path, overwrite: true);

            var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is 150 ms — allow slow CI filesystems
            while (r.Transport != DataTransport.Tcp && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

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

    [Fact]
    public void Cli_Transport_Flag_Parses_Udp_Or_Tcp_And_Defaults_To_Null()
    {
        const string usage = "usage: idnet-client-test [OPTIONS]";
        Assert.Null(IdNet.Client.Cli.CliOptions.Parse([], usage).Options!.Transport); // not given → routing.json decides
        Assert.Equal(DataTransport.Tcp, IdNet.Client.Cli.CliOptions.Parse(["--transport", "tcp"], usage).Options!.Transport);
        Assert.Equal(DataTransport.Udp, IdNet.Client.Cli.CliOptions.Parse(["--transport", "UDP"], usage).Options!.Transport);

        var exit = IdNet.Client.Cli.CliOptions.Parse(["--exit-node", "--transport", "tcp", "node.json"], usage).Options!; // the exit-node role takes it too
        Assert.True(exit.ExitNode);
        Assert.Equal(DataTransport.Tcp, exit.Transport);
        Assert.Equal("node.json", exit.ConfigPath);

        Assert.Contains("--transport 'quic'", IdNet.Client.Cli.CliOptions.Parse(["--transport", "quic"], usage).Error); // a typo fails at start-up
        Assert.Contains("'udp' or 'tcp'", IdNet.Client.Cli.CliOptions.Parse(["--transport"], usage).Error);
    }

    [Fact]
    public void Session_Log_Transport_Token_Reports_The_Effective_Transport()
    {
        Assert.Equal("", IdNet.Client.Tunnel.Engine.TransportToken(DataTransport.Udp, DataTransport.Udp)); // plain udp: no token (old log shape)
        Assert.Equal(" · tcp", IdNet.Client.Tunnel.Engine.TransportToken(DataTransport.Tcp, DataTransport.Tcp));
        Assert.Equal(" · tcp→udp (server lacks data-link)", IdNet.Client.Tunnel.Engine.TransportToken(DataTransport.Tcp, DataTransport.Udp));
    }

    // ---- route mode (plan route-mode-selector; two modes since plan full-tunnel-app-domain-rules) ------------------------

    private const string UnsupportedModeLine = "routing.json: unknown route mode '{0}' — reading it as mesh only; pick Full tunnel to route internet traffic";

    private static int CountLog(string message) => IdNet.Client.AppLog.Entries().Count(e => e.Message == message);

    [Fact]
    public void RouteMode_Wire_Names_Roundtrip_Trimmed_Case_Insensitive_And_Reject_Unknowns()
    {
        foreach (var mode in new[] { RouteMode.Full, RouteMode.Mesh })
        {
            Assert.Equal(mode, RouteModes.Parse(mode.ToWire())); // every wire name parses back to its mode
        }

        Assert.Equal(["full", "mesh"], Enum.GetValues<RouteMode>().Select(m => m.ToWire()).ToArray()); // exactly two modes
        Assert.Equal("full or mesh", RouteModes.Names);
        Assert.Equal(RouteMode.Mesh, RouteModes.Parse(" Mesh "));   // trimmed + case-insensitive, like ParseTransport
        Assert.True(RouteModes.TryParse("\tFULL\n", out var parsed));
        Assert.Equal(RouteMode.Full, parsed);

        foreach (var bad in new[] { null, "", "  ", "apps", "domains", "split", "full-tunnel", "mesh-only", "app" })
        {
            Assert.Null(RouteModes.Parse(bad));               // unknown names are rejected…
            Assert.False(RouteModes.TryParse(bad, out _));   // …by both shapes of the helper
        }
    }

    [Theory]
    // Files without a RouteMode key read as full — whatever else they carry (the app list, rules and a LOCAL default all apply
    // inside full tunnel). An old FullTunnel key is not read at all: it is ignored like any unknown key.
    [InlineData("""{"LocalSubnets":["10.9.8.0/24"]}""", "full")]
    [InlineData("""{"LocalSubnets":[],"FullTunnel":false}""", "full")]
    [InlineData("""{"LocalSubnets":[],"ExitNodes":{"Rules":[],"Apps":[{"App":"com.a","Gateway":""}]}}""", "full")]
    [InlineData("""{"LocalSubnets":[],"ExitNodes":{"Default":"local","Rules":[{"Id":"1","Pattern":"x","Gateway":"n1"}]}}""", "full")]
    [InlineData("""{"LocalSubnets":[],"ObserveDns":true}""", "full")]
    public void RouteMode_Reads_As_Full_For_Keyless_Files_Without_Rewriting_Them(string json, string expected)
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, json);
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(expected, r.RouteMode.ToWire());
                Assert.Equal(expected == "mesh", r.MeshOnly); // MeshOnly is derived from the mode
            }

            Assert.Equal(json, File.ReadAllText(path)); // reading alone never rewrites the file
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData("apps")]
    [InlineData(" DOMAINS ")]
    [InlineData("warp")]
    public void Unknown_Stored_RouteMode_Reads_As_Mesh_With_A_Warning_And_Is_Rewritten_Canonically(string stored)
    {
        var path = TempPath();
        var line = string.Format(UnsupportedModeLine, stored.Trim());
        try
        {
            File.WriteAllText(path, $$"""{"LocalSubnets":[],"ExitNodes":{"Default":"local","Apps":[{"App":"com.a","Gateway":""}]},"RouteMode":"{{stored}}"}""");
            var before = CountLog(line);
            using var r = new RoutingSettings(path);
            Assert.Equal(RouteMode.Mesh, r.RouteMode); // the user re-picks Full tunnel — an unknown value never reads as full
            Assert.True(r.MeshOnly);
            Assert.True(CountLog(line) > before); // the warning names the value (≥: a parallel test may load the same name)

            r.SetLocalSubnets(["10.0.0.0/8"]); // the next save rewrites it canonically
            var raw = File.ReadAllText(path);
            Assert.Contains("\"RouteMode\":\"mesh\"", raw);
            Assert.Equal(["com.a"], r.TunnelApps.ToArray()); // nothing else is touched
            Assert.Equal("local", r.DefaultExitNodeId);
            Assert.Equal(RouteMode.Mesh, new RoutingSettings(path).RouteMode);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void An_Unknown_Stored_RouteMode_Warns_Exactly_Once_Per_Load_And_A_Non_String_Value_Is_A_Corrupt_File()
    {
        var path = TempPath();
        var garbage = $"warp-{Guid.NewGuid():N}"; // unique: no parallel test can log this line
        var line = string.Format(UnsupportedModeLine, garbage);
        try
        {
            File.WriteAllText(path, $$"""{"LocalSubnets":[],"RouteMode":"{{garbage}}"}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Mesh, r.RouteMode);
                _ = r.RouteMode; // reads never warn again
                Assert.Equal(1, CountLog(line));
            }

            File.WriteAllText(path, """{"LocalSubnets":[],"RouteMode":7}"""); // not a string: the whole load falls back to defaults
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Full, r.RouteMode);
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

    [Fact]
    public void Mesh_Writes_RouteMode_Full_Writes_No_Key()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Equal(RouteMode.Full, r.RouteMode); // a fresh machine is full tunnel
            // Everything full tunnel applies is stored — none of it may force an explicit "full" key any more.
            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("Apps", "", ["com.a"])]));
            Assert.Null(r.SetExitNodes("local", [new IdNet.Client.Tunnel.ExitNodeRule("", "youtube", "n1")]));

            Assert.Null(r.SetRouteMode(RouteMode.Mesh));
            var raw = File.ReadAllText(path);
            Assert.Contains("\"RouteMode\":\"mesh\"", raw);
            Assert.DoesNotContain("FullTunnel", raw); // the mode is the only key
            Assert.True(r.MeshOnly);
            Assert.Equal(RouteMode.Mesh, new RoutingSettings(path).RouteMode);

            Assert.Null(r.SetRouteMode(RouteMode.Full));
            raw = File.ReadAllText(path);
            Assert.DoesNotContain("RouteMode", raw); // full is written as NO key…
            Assert.False(r.MeshOnly);
            Assert.Equal(RouteMode.Full, new RoutingSettings(path).RouteMode); // …and reads back as full
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Switching_Modes_Never_Clears_Apps_Rules_Or_The_Default()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("Apps", "", ["com.a", "com.b"])]));
            Assert.Null(r.SetExitNodes("local", [new IdNet.Client.Tunnel.ExitNodeRule("", "youtube", "n1")]));

            foreach (var mode in new[] { RouteMode.Mesh, RouteMode.Full, RouteMode.Mesh, RouteMode.Full })
            {
                Assert.Null(r.SetRouteMode(mode));
                Assert.Equal(mode, r.RouteMode);
                using var reloaded = new RoutingSettings(path);
                Assert.Equal(mode, reloaded.RouteMode); // a fresh process reads the same mode
                foreach (var s in new[] { r, reloaded })
                {
                    Assert.Equal(["com.a", "com.b"], s.TunnelApps.ToArray()); // nothing full tunnel applies is cleared
                    Assert.Equal("youtube", Assert.Single(s.ExitRules).Pattern);
                    Assert.Equal("local", s.DefaultExitNodeId);
                }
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

    [Fact]
    public void SetRouteMode_By_Name_Accepts_Full_And_Mesh_And_Rejects_Unknown_Names_Without_Writing()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetRouteMode(" Mesh "));
            Assert.Equal(RouteMode.Mesh, r.RouteMode);
            var before = File.ReadAllText(path);

            Assert.Equal("unknown route mode 'apps' — use full or mesh", r.SetRouteMode("apps"));
            Assert.Equal("unknown route mode 'Domains' — use full or mesh", r.SetRouteMode(" Domains "));
            Assert.Equal("unknown route mode 'split' — use full or mesh", r.SetRouteMode("split"));
            Assert.NotNull(r.SetRouteMode((string?)null));
            Assert.NotNull(r.SetRouteMode((RouteMode)42)); // an undefined enum value is rejected too
            Assert.Equal(RouteMode.Mesh, r.RouteMode);     // nothing changed in memory…
            Assert.Equal(before, File.ReadAllText(path));  // …or on disk

            Assert.Null(r.SetRouteMode("FULL"));
            Assert.Equal(RouteMode.Full, r.RouteMode);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void A_Stale_FullTunnel_Key_Is_Ignored_And_Dropped_On_Save()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"LocalSubnets":[],"RouteMode":"full","FullTunnel":false}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Full, r.RouteMode); // the RouteMode key is the single source of truth…
                r.SetLocalSubnets(["10.0.0.0/8"]);        // …and the next save writes full canonically: no key at all
                var raw = File.ReadAllText(path);
                Assert.DoesNotContain("RouteMode", raw);
                Assert.DoesNotContain("FullTunnel", raw);
            }

            File.WriteAllText(path, """{"LocalSubnets":[],"RouteMode":"mesh","FullTunnel":true}""");
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Mesh, r.RouteMode);
                r.SetLocalSubnets(["10.0.0.0/8"]);
                var raw = File.ReadAllText(path);
                Assert.Contains("\"RouteMode\":\"mesh\"", raw);
                Assert.DoesNotContain("FullTunnel", raw);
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

    [Fact]
    public async Task Hand_Edited_RouteMode_Hot_Reloads_Memory_And_A_Garbled_Key_Reads_As_Mesh_With_One_Warning()
    {
        var path = TempPath();
        var garbage = $"domains-{Guid.NewGuid():N}"; // unique, so the warning count is exact
        var line = string.Format(UnsupportedModeLine, garbage);
        try
        {
            using var r = new RoutingSettings(path);
            r.SetLocalSubnets(["192.168.1.0/24"]); // create the file so there is something to hand-edit
            Assert.Equal(RouteMode.Full, r.RouteMode);

            await HandEditAsync(path, """{"LocalSubnets":["192.168.1.0/24"],"RouteMode":"mesh"}""", () => r.RouteMode == RouteMode.Mesh);
            Assert.True(r.MeshOnly);

            await HandEditAsync(path, """{"LocalSubnets":["192.168.1.0/24"]}""", () => r.RouteMode == RouteMode.Full); // key dropped → full
            Assert.False(r.MeshOnly);

            // A garbled key: mesh, warned once — even when the watcher fires again for the same value.
            await HandEditAsync(path, $$"""{"LocalSubnets":["192.168.1.0/24"],"RouteMode":"{{garbage}}"}""", () => r.RouteMode == RouteMode.Mesh);
            await HandEditAsync(path, $$"""{"LocalSubnets":["192.168.1.1/32"],"RouteMode":"{{garbage}}"}""", () => r.LocalSubnets.Contains("192.168.1.1/32"));
            Assert.Equal(RouteMode.Mesh, r.RouteMode);
            Assert.Equal(1, CountLog(line));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- section switches + per-gateway off lists (plan traffic-rules-switches + static-exit-node-groups) --------------------------------

    private static IdNet.Client.Tunnel.ExitNodeRule Rule(string pattern, string gateway) => new("", pattern, gateway);

    [Fact]
    public void Section_Flags_Default_On_Roundtrip_And_Are_Written_Only_When_Off()
    {
        var path = TempPath();
        try
        {
            const string json = """{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Default":"gw-1","Rules":[{"Id":"1","Pattern":"x","Gateway":"n1"}]}}""";
            File.WriteAllText(path, json);
            using var r = new RoutingSettings(path);
            Assert.True(r.AppRulesEnabled);    // absent keys read as on — every upgraded profile keeps applying
            Assert.True(r.DomainRulesEnabled);

            Assert.Null(r.SetAppRulesEnabled(true));    // on is written as NO key: the file shape is unchanged
            Assert.Null(r.SetDomainRulesEnabled(true));
            Assert.Equal(json, File.ReadAllText(path));

            Assert.Null(r.SetAppRulesEnabled(false));
            Assert.Null(r.SetDomainRulesEnabled(false));
            Assert.False(r.AppRulesEnabled);
            Assert.False(r.DomainRulesEnabled);
            var raw = File.ReadAllText(path);
            Assert.Contains("\"AppRulesEnabled\":false", raw);
            Assert.Contains("\"DomainRulesEnabled\":false", raw);
            Assert.Single(r.ExitRules); // off keeps every rule stored

            using (var reloaded = new RoutingSettings(path)) // a fresh process sees the off values
            {
                Assert.False(reloaded.AppRulesEnabled);
                Assert.False(reloaded.DomainRulesEnabled);
                Assert.Equal(0, reloaded.Policy.RuleCount);
            }

            Assert.Null(r.SetAppRulesEnabled(true));
            Assert.Null(r.SetDomainRulesEnabled(true));
            Assert.Equal(json, File.ReadAllText(path)); // back on: the keys are gone again
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Switched_Off_Sections_And_The_Domain_Section_Switch_Shape_The_Applied_Policy()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(true, "gw-default", [Rule("example\\.ru$", "n1"), Rule("example\\.", "n2")]));
            Assert.Equal(["n1", "n2", "gw-default"], r.Policy.Candidates(["example.ru"]));
            Assert.True(r.Policy.WantsObservation);

            var changed = 0;
            r.Policy.Changed += () => Interlocked.Increment(ref changed);

            // A switched-off gateway's rules never match: its domains fall to the next matching rule, then the unmatched target.
            Assert.Null(r.MergeExitBlock(false, null, null, ["n1"]));
            Assert.Equal(1, r.Policy.RuleCount);
            Assert.Equal(["n2", "gw-default"], r.Policy.Candidates(["example.ru"]));
            Assert.Equal("n2", r.Policy.FirstRuleMatch(["example.ru"]));
            Assert.Equal(1, changed); // applied live through Policy.Changed
            Assert.Equal(2, r.ExitRules.Count); // the rules stay stored

            // Every gateway off: no rule applies, and the rules no longer ask for observation.
            Assert.Null(r.MergeExitBlock(false, null, null, ["n1", "n2"]));
            Assert.Equal(0, r.Policy.RuleCount);
            Assert.False(r.Policy.WantsObservation);
            Assert.Equal("gw-default", r.Policy.Default);

            // Sections back on, the Domain rules section off: no rule at all, Default kept, observation only from ObserveDns.
            Assert.Null(r.MergeExitBlock(false, null, null, []));
            Assert.Equal(2, r.Policy.RuleCount);
            var before = changed;
            Assert.Null(r.SetDomainRulesEnabled(false));
            Assert.Equal(0, r.Policy.RuleCount);
            Assert.Equal("gw-default", r.Policy.Default);
            Assert.Equal(["gw-default"], r.Policy.Candidates(["example.ru"]));
            Assert.False(r.Policy.WantsObservation);
            Assert.True(changed > before, "the Domain rules switch must re-apply the shared policy live");
            Assert.Null(r.SetObserveDns(true));
            Assert.True(r.Policy.WantsObservation); // the observe flag still asks on its own
            Assert.Equal(0, r.Policy.RuleCount);

            // Adding a rule into a section while the whole Domain rules area is off keeps it out of the policy; switching on restores all live.
            Assert.Null(r.AddExitRule("n3", "other\\.net$"));
            Assert.Equal(0, r.Policy.RuleCount);
            Assert.Null(r.SetDomainRulesEnabled(true));
            Assert.Equal(3, r.Policy.RuleCount);
            Assert.Equal(["n1", "n2", "gw-default"], r.Policy.Candidates(["example.ru"]));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData(true, "", "n1,local", "org.video")]         // everything on: both gateways active (Name = the gateway)
    [InlineData(true, "n1", "local", "")]                   // the tunnel gateway off: only the "this device" section
    [InlineData(true, "local", "n1", "org.video")]          // the "this device" gateway off
    [InlineData(true, "n1,local", "", "")]                  // every gateway off
    [InlineData(false, "", "", "")]                         // the App rules section off: none, whatever the gateways
    [InlineData(false, "n1", "", "")]
    public void Active_App_Groups_Follow_The_Section_And_Off_Lists(bool section, string off, string activeNames, string activeTunnel)
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, null,
                [new AppGroup("ignored", "n1", ["org.video"]), new AppGroup("ignored", "local", ["org.maps"])],
                [.. off.Split(',', StringSplitOptions.RemoveEmptyEntries)])); // "" = nothing off
            Assert.Null(r.SetAppRulesEnabled(section));

            Assert.Equal(activeNames, string.Join(",", r.ActiveAppGroups.Select(g => g.Name)));
            Assert.Equal(activeTunnel, string.Join(",", r.ActiveTunnelApps));

            // The stored views stay whole (the API and the UI edit them) — off never drops an app.
            Assert.Equal(["n1", "local"], r.AppGroups.Select(g => g.Name));
            Assert.Equal(["org.video"], r.TunnelApps);
            Assert.Equal(["org.maps"], r.LocalApps);

            using var reloaded = new RoutingSettings(path); // a fresh process reads the same stored assignments and switches
            Assert.Equal(["n1", "local"], reloaded.AppGroups.Select(g => g.Name));
            Assert.Equal(activeNames, string.Join(",", reloaded.ActiveAppGroups.Select(g => g.Name)));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Merge_Writes_The_Section_Flags_In_The_Same_Validated_Write_And_Null_Keeps_Them()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, [Rule("a\\.", "n1")], appRulesEnabled: false, domainRulesEnabled: false));
            Assert.False(r.AppRulesEnabled);
            Assert.False(r.DomainRulesEnabled);
            Assert.Equal(0, r.Policy.RuleCount); // applied in the same write

            Assert.Null(r.MergeExitBlock(false, null, null, null)); // absent (null) keeps both
            Assert.False(r.AppRulesEnabled);
            Assert.False(r.DomainRulesEnabled);

            // A rejected write (bad pattern) changes nothing — not even the flags it carried.
            Assert.NotNull(r.MergeExitBlock(false, null, [Rule("(unclosed", "n1")], null, null, null, appRulesEnabled: true, domainRulesEnabled: true));
            Assert.False(r.AppRulesEnabled);
            Assert.False(r.DomainRulesEnabled);
            Assert.Contains("\"DomainRulesEnabled\":false", File.ReadAllText(path));

            Assert.Null(r.MergeExitBlock(false, null, null, null, appRulesEnabled: true, domainRulesEnabled: true));
            Assert.True(r.AppRulesEnabled);
            Assert.True(r.DomainRulesEnabled);
            Assert.Equal(1, r.Policy.RuleCount);
            Assert.DoesNotContain("RulesEnabled", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Hand_Edited_Switches_Hot_Reload_Memory_And_The_Policy()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, [Rule("a\\.", "n1")], null, [new AppGroup("ignored", "n1", ["com.a"])]));
            Assert.Equal(1, r.Policy.RuleCount);

            await HandEditAsync(path, """{"LocalSubnets":[],"ExitNodes":{"Rules":[{"Id":"1","Pattern":"a\\.","Gateway":"n1"}],"Apps":[{"App":"com.a","Gateway":"n1"}]},"AppRulesEnabled":false,"DomainRulesEnabled":false}""",
                () => !r.DomainRulesEnabled && !r.AppRulesEnabled);
            Assert.Equal(0, r.Policy.RuleCount);
            Assert.Empty(r.ActiveAppGroups);

            await HandEditAsync(path, """{"LocalSubnets":[],"ExitNodes":{"Rules":[{"Id":"1","Pattern":"a\\.","Gateway":"n1"}],"DomainGroupsOff":["n1"],"Apps":[{"App":"com.a","Gateway":"n1"}],"AppGroupsOff":["n1"]}}""",
                () => r.DomainRulesEnabled && r.AppRulesEnabled);
            Assert.Equal(["n1"], r.DomainGroupsOff);
            Assert.Equal(0, r.Policy.RuleCount); // the n1 section is off now
            Assert.Empty(r.ActiveAppGroups);
            Assert.Single(r.AppGroups); // the assignment is stored — the off-list only hides it

            await HandEditAsync(path, """{"LocalSubnets":[],"ExitNodes":{"Rules":[{"Id":"1","Pattern":"a\\.","Gateway":"n1"}],"Apps":[{"App":"com.a","Gateway":"n1"}]}}""",
                () => r.Policy.RuleCount == 1);
            Assert.Equal(["com.a"], r.ActiveTunnelApps);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static async Task HandEditAsync(string path, string json, Func<bool> reloaded)
    {
        File.WriteAllText(path + ".tmp", json);
        File.Move(path + ".tmp", path, overwrite: true);
        var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is 150 ms — allow slow CI filesystems
        while (!reloaded() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(reloaded(), "the watcher did not reload the hand edit in time");
    }
}
