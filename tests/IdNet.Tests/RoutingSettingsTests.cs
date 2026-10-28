using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Core.Mesh;
using Xunit;
using AppGroup = IdNet.Client.Tunnel.AppGroup;

namespace IdNet.Tests;

/// <summary>The machine-local routing settings store (<c>~/.config/idnet/routing.json</c>): the LAN-bypass subnets,
/// moved out of profiles because they have no server-side meaning. Covers defaults, roundtrip, and the one-time
/// legacy-profiles migration (a pre-move profiles.json must not lose its LocalSubnets on upgrade).</summary>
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
    public void SeedFromLegacyProfiles_Unionizes_All_Profiles_In_File_Order()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            // The store's own shape (PascalCase) with the pre-move per-profile field still present on two profiles.
            File.WriteAllText(profiles, """
            {"Profiles":[{"Id":"p1","Name":"a","LocalSubnets":["192.168.1.0/24"]},{"Id":"p2","Name":"b","LocalSubnets":["10.0.0.0/8","192.168.1.0/24"]}],"Active":"p2"}
            """);

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            Assert.Equal(new[] { "192.168.1.0/24", "10.0.0.0/8" }, new RoutingSettings(routing).LocalSubnets); // deduped union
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
    public void SeedFromLegacyProfiles_Never_Overwrites_An_Existing_Routing_File()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            new RoutingSettings(routing).SetLocalSubnets(["172.16.0.0/12"]); // the user already configured it on this version
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","LocalSubnets":["192.168.1.0/24"]}]}""");

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            Assert.Equal(new[] { "172.16.0.0/12" }, new RoutingSettings(routing).LocalSubnets);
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
    public void SeedFromLegacyProfiles_Is_A_NoOp_Without_Legacy_Data()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a"}],"Active":"p1"}""");

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing); // nothing to migrate -> no file created

            Assert.False(File.Exists(routing));
            Assert.Equal(new[] { "192.168.1.0/24" }, new RoutingSettings(TempPath()).LocalSubnets); // default still applies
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
    public void DesktopApp_Seeds_Routing_From_A_Legacy_Profiles_File_On_First_Start()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","LocalSubnets":["10.20.30.0/24"]}],"Active":"p1"}""");

            var app = new DesktopApp(profilesPath: profiles, statsPath: TempPath("stats"),
                accessRulesPath: TempPath("access"), routingPath: routing);
            try
            {
                Assert.Equal(new[] { "10.20.30.0/24" }, app.Routing.LocalSubnets); // the machine's LAN bypass survived the upgrade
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

            var err = r.SetExitNodes("gw-aaaa", [new IdNet.Client.Tunnel.ExitNodeRule("", "example\\.ru$", "gw-bbbb", "RU"), new IdNet.Client.Tunnel.ExitNodeRule("", "mail\\.", "gw-cccc", "Mail")], [new IdNet.Client.Tunnel.ExitNodeGroup("RU", "gw-bbbb"), new IdNet.Client.Tunnel.ExitNodeGroup("Mail", "gw-cccc")]);
            Assert.Null(err);
            Assert.Equal("gw-aaaa", r.DefaultExitNodeId);

            using var reloaded = new RoutingSettings(path); // a fresh process sees the same policy, in order
            Assert.Equal("gw-aaaa", reloaded.DefaultExitNodeId);
            Assert.Equal(2, reloaded.Policy.RuleCount);
            Assert.Equal(new[] { "example\\.ru$", "mail\\." }, reloaded.ExitRules.Select(x => x.Pattern));
            Assert.Equal(new[] { "gw-bbbb", "gw-cccc" }, reloaded.ExitRules.Select(x => x.Gateway));
            Assert.All(reloaded.ExitRules, x => Assert.False(string.IsNullOrEmpty(x.Id))); // ids were minted for the id-less rows
            Assert.Equal(new[] { "RU", "Mail" }, reloaded.ExitRules.Select(x => x.Group)); // membership refs round-trip in order too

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
    public void Legacy_File_Without_An_ExitBlock_Stays_In_Its_Old_Shape()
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
                Assert.Empty(r.Policy.Candidates(["example.ru"])); // no opinion at all — legacy pick path untouched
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
            Assert.Null(r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w")])); // a rule can only join an existing group…
            Assert.Null(r.AddExitRule("gw-1", "one\\.", "Work"));
            var secondErr = r.AddExitRule("gw-2", "two\\.", "work");   // the ref resolves case-insensitively, stored trimmed as given
            Assert.Null(secondErr);

            // Insert before the first rule — order is priority (first matching rule wins).
            Assert.Null(r.AddExitRule("gw-0", "zero\\.", "Work", beforeId: r.ExitRules[0].Id));
            Assert.Equal(new[] { "zero\\.", "one\\.", "two\\." }, r.ExitRules.Select(x => x.Pattern));

            var ids = r.ExitRules.Select(x => x.Id).ToList();
            Assert.Equal(3, ids.Distinct().Count()); // minted uniquely per rule
            Assert.All(r.ExitRules, x => Assert.False(string.IsNullOrWhiteSpace(x.Group))); // every row carries its membership ref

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

            // An external writer (the CLI, a hand edit) rewrites the file — atomic tmp+move like any editor. Grouped: only resolvable rows reach the live policy now.
            File.WriteAllText(path + ".tmp", """{"LocalSubnets":["192.168.1.0/24"],"ExitNodes":{"Default":"gw-2","Groups":[{"Name":"Work","Gateway":"gw-3"}],"Rules":[{"Id":"r1","Pattern":"example\\.ru$","Gateway":"gw-3","Group":"work"}]}}""");
            File.Move(path + ".tmp", path, overwrite: true);

            var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is 150 ms — allow slow CI filesystems
            while (r.DefaultExitNodeId != "gw-2" && r.Policy.RuleCount == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.Equal("gw-2", r.DefaultExitNodeId); // the live store picked up the external edit...
            Assert.Single(r.ExitRules);                 // ...without a reconnect or re-read by anyone else
            Assert.Equal(1, r.Policy.RuleCount);        // ...and its grouped rule is applied in the shared policy hot:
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

    [Fact]
    public void Static_Save_Preserves_An_Existing_ExitBlock()
    {
        var path = TempPath();
        try
        {
            using (var r = new RoutingSettings(path))
            {
                Assert.Null(r.SetExitNodes("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "x\\.", "gw-2", "Work")], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-2")]));
            }

            // The first-start migration's writer must not wipe a configured policy.
            RoutingSettings.Save(path, ["10.0.0.0/8"]);

            using var reloaded = new RoutingSettings(path);
            Assert.Equal(new[] { "10.0.0.0/8" }, reloaded.LocalSubnets);
            Assert.Equal("gw-1", reloaded.DefaultExitNodeId); // the policy survived a subnets-only static save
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
    public void Master_Switch_Is_Persisted_Verbatim_And_No_Longer_Empties_The_Policy()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.True(r.ExitRoutingEnabled); // a missing key reads as ON — pre-toggle files keep working

            Assert.Null(r.SetExitNodes("gw-1", [], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-2"), new IdNet.Client.Tunnel.ExitNodeGroup("Other", "gw-3")])); // groups for the rules below…
            Assert.Null(r.AddExitRule("gw-2", "example\\.ru$", "work"));   // …one rule in a group (the ref resolves case-insensitively)…
            Assert.Equal(1, r.Policy.RuleCount);                           // on: the policy is live...
            Assert.Contains("gw-2", r.Policy.Candidates(["example.ru"]));

            var changed = 0;
            r.Policy.Changed += () => Interlocked.Increment(ref changed);

            // Plan route-mode-selector: off is persisted verbatim (downgrade + mode inference) but the policy stays BUILT — the
            // Engine applies it only in a domain-routing session, so the switch no longer changes the shared policy at all.
            Assert.Null(r.SetExitRoutingEnabled(false));
            Assert.Equal(1, r.Policy.RuleCount);
            Assert.Contains("gw-2", r.Policy.Candidates(["example.ru"]));
            Assert.Equal(0, changed);                    // a fingerprint no-op: nothing for a live session to react to
            Assert.Single(r.ExitRules);
            Assert.Equal("gw-1", r.DefaultExitNodeId);   // a fresh process sees the same off value — and the same built policy:
            using (var reloaded = new RoutingSettings(path)) { Assert.False(reloaded.ExitRoutingEnabled); Assert.Contains("gw-2", reloaded.Policy.Candidates(["example.ru"])); }
            Assert.Contains("\"ExitRulesEnabled\":false", File.ReadAllText(path));

            // Editing rules while the legacy switch is off compiles them straight into the policy...
            Assert.Null(r.AddExitRule("gw-3", "other\\.", "Other"));
            Assert.Equal(2, r.Policy.RuleCount);
            Assert.True(changed >= 1, "a rule edit must fire Changed so a domain-routing session re-applies");

            // ...and re-enabling only persists the value — the policy is unchanged, so nothing fires.
            var before = changed;
            Assert.Null(r.SetExitRoutingEnabled(true));
            Assert.Equal(2, r.ExitRules.Count);
            Assert.Contains("gw-3", r.Policy.Candidates(["other.net"]));
            Assert.Equal(before, changed);

            using var final = new RoutingSettings(path); // and it survives a restart in the on state
            Assert.True(final.ExitRoutingEnabled);
            Assert.Equal(2, final.Policy.RuleCount);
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
    public void ObserveDns_Flag_Roundtrips_And_Legacy_Files_Read_As_Off()
    {
        var path = TempPath();
        try
        {
            // A pre-feature file: no ObserveDns key at all — it must read as OFF (observation follows rule presence)…
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"]}""");
            using (var legacy = new RoutingSettings(path))
            {
                Assert.False(legacy.ObserveDns);
                Assert.False(legacy.Policy.WantsObservation); // zero rules + flag off: no observation, exactly as before the feature
            }

            // …and a subnets-only save must not start writing an ObserveDns key (upgrade keeps the old shape).
            new RoutingSettings(path).SetLocalSubnets(["10.9.8.0/24"]);
            Assert.DoesNotContain("ObserveDns", File.ReadAllText(path));

            // Setting it ON persists and survives a restart; setting OFF again removes the key (WhenWritingNull keeps legacy shape).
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
    public void Master_Switch_No_Longer_Suppresses_Observe_Or_Rules()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "example\\.ru$", "gw-1", "Work")], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-1")])); // a rule…
            Assert.Null(r.SetObserveDns(true)); // …and the flag: observation is on either way

            // Plan route-mode-selector: the legacy switch is persisted but no longer empties the policy — the Engine decides per
            // session (only full tunnel applies rules + observation; RouteModeEngineTests covers that side).
            Assert.Null(r.SetExitRoutingEnabled(false));
            Assert.False(r.ExitRoutingEnabled);
            Assert.True(r.Policy.WantsObservation);
            Assert.Contains("gw-1", r.Policy.Candidates(["example.ru"]));

            Assert.Null(r.SetExitRoutingEnabled(true));
            Assert.True(r.Policy.WantsObservation);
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
            Assert.Null(r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("Existing", "gw-0"), new IdNet.Client.Tunnel.ExitNodeGroup("Batch", "gw-1")])); // the groups every add below joins…
            Assert.Null(r.AddExitRule("gw-0", "existing\\.example", "Existing")); // one pre-existing rule

            var res = r.AddExitRules("gw-1", ["a.example", "b.example", "c.example"], "Batch");
            Assert.Null(res.Error);
            Assert.Equal(3, res.Added);
            Assert.Equal(4, r.ExitRules.Count);                       // all three appended…
            Assert.All(r.ExitRules.Skip(1), x => Assert.Equal("gw-1", x.Gateway)); // …all for the one gateway given
            Assert.All(r.ExitRules, x => Assert.False(string.IsNullOrEmpty(x.Id))); // ids minted like every other add

            var again = r.AddExitRules("gw-1", ["a.example", "b.example"], "Batch"); // idempotent re-run: nothing new…
            Assert.Null(again.Error);
            Assert.Equal(0, again.Added);
            Assert.Equal(2, again.Skipped);                            // …the already-covered patterns are skipped by exact pattern match
            Assert.Equal(4, r.ExitRules.Count);                        // …and the list is untouched

            var bad = r.AddExitRules("gw-1", ["ok.example", "(unclosed"], "Batch"); // validate ALL first: one bad regex…
            Assert.Contains("bad regex", bad.Error);                   // …rejects the whole batch — nothing half-persisted
            Assert.Equal(4, r.ExitRules.Count);

            var empty = r.AddExitRules("gw-1", [], "Batch");           // an empty capture list is a reported no-op, not a silent success
            Assert.NotNull(empty.Error);

            var unknownGroup = r.AddExitRules("gw-1", ["d.example"], "Nope"); // a ref that names no stored group…
            Assert.Contains("unknown group 'Nope'", unknownGroup.Error);      // …errors before anything is persisted:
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

    // ---- rule groups: one label + ONE gateway per named set of patterns (plan exit-node-rule-groups) -------------

    [Fact]
    public void Groups_Roundtrip_Preserves_Names_Gateways_And_Membership()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Empty(r.ExitGroups); // a fresh file has no groups

            var err = r.SetExitNodes("gw-def", [
                new IdNet.Client.Tunnel.ExitNodeRule("", "youtube\\.com|youtu\\.be$", "gw-ru", "Youtube Video"),
                new IdNet.Client.Tunnel.ExitNodeRule("", "mail\\.", "gw-eu", "Mail"), // every rule carries a membership ref now — ungrouped is no longer writable through the store
            ], [new IdNet.Client.Tunnel.ExitNodeGroup("Youtube Video", "gw-ru"), new IdNet.Client.Tunnel.ExitNodeGroup("Mail", "gw-eu")]);
            Assert.Null(err);

            using var reloaded = new RoutingSettings(path); // a fresh process sees groups + refs, in order
            Assert.Equal(new[] { ("Youtube Video", "gw-ru"), ("Mail", "gw-eu") }, reloaded.ExitGroups.Select(g => (g.Name, g.Gateway)));
            Assert.Equal(2, reloaded.Policy.RuleCount);     // both grouped rules compile into the policy…
            Assert.Contains("gw-ru", reloaded.Policy.Candidates(["youtube.com"]));
            Assert.Contains("gw-eu", reloaded.Policy.Candidates(["mail.example"]));  // …matching still walks the flat file-order list:

            var raw = File.ReadAllText(path);
            Assert.Contains("\"Groups\":[{\"Name\":\"Youtube Video\",\"Gateway\":\"gw-ru\"},{\"Name\":\"Mail\",\"Gateway\":\"gw-eu\"}]", raw); // PascalCase like every other key, in file order…
            Assert.Contains("\"Group\":\"Youtube Video\"", raw);                                    // …and the ref rides on the rule itself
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
    public void Legacy_File_Without_Groups_Reads_Inert_And_Saves_Dont_Write_A_Groups_Key()
    {
        var path = TempPath();
        try
        {
            // A pre-mandatory-group file: rules without any Group key — loads fine, groups read as empty…
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Default":"gw-1","Rules":[{"Id":"r1","Pattern":"example\\\\.ru$","Gateway":"gw-2"}]}}""");
            using (var legacy = new RoutingSettings(path))
            {
                Assert.Empty(legacy.ExitGroups);
                Assert.Single(legacy.ExitRules);
                Assert.Null(legacy.ExitRules[0].Group); // absent key = ungrouped, like an absent file key

                // …and the row is INERT in the live policy (variant c): stored and listed, never applied — no opinion from it…
                Assert.Equal(0, legacy.Policy.RuleCount);
                Assert.Null(legacy.Policy.FirstRuleMatch(["example.ru"]));       // …the default still covers its domain as a fallback:
                Assert.Equal(new[] { "gw-1" }, legacy.Policy.Candidates(["example.ru"]));
            }

            // An unrelated exit-block write (the default pick) must not invent a "Groups" key or touch the legacy row…
            using var afterSave = new RoutingSettings(path);
            Assert.Null(afterSave.SetDefaultExitNode("gw-3"));
            Assert.DoesNotContain("\"Groups\"", File.ReadAllText(path));

            // …and the ungrouped rule survives untouched, still inert:
            using (var reloaded = new RoutingSettings(path))
            {
                Assert.Equal("gw-3", reloaded.DefaultExitNodeId);
                Assert.Single(reloaded.ExitRules);
                Assert.Null(reloaded.ExitRules[0].Group);
                Assert.Equal(0, reloaded.Policy.RuleCount);
            }

            // An empty group list is written as NO key too — clearing groups restores the pre-groups shape.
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
    public void SetExitNodes_Absent_Groups_Key_Keeps_Stored_Groups()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path); // a client that predates rule-groups sends rules without any groups key…
            Assert.Null(r.SetExitNodes("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-a", "Work")], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w")]));

            // …so a plain rules save must not wipe the stored groups (tri-state: absent = no change, present-even-empty = replace) — its ref resolves against them case-insensitively.
            Assert.Null(r.SetExitNodes("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "b\\.", "gw-b", "work")]));
            Assert.Equal(new[] { ("Work", "gw-w") }, r.ExitGroups.Select(g => (g.Name, g.Gateway)));

            // Clearing the groups while a stored rule still references one is rejected — members must go with them…
            var err = r.SetExitNodes("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "b\\.", "gw-b", "work")], []);
            Assert.Contains("unknown group 'work'", err);

            // …and dropping the member alongside clears both in one write — with it, the key leaves the file.
            Assert.Null(r.SetExitNodes("gw-1", [], []));
            Assert.Empty(r.ExitGroups);
            Assert.DoesNotContain("\"Groups\"", File.ReadAllText(path));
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
    public void SetExitNodes_Rejects_Bad_Group_Names_And_Gateways()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w")])); // a valid group persists first

            var dup = r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("work", "gw-x"), new IdNet.Client.Tunnel.ExitNodeGroup("WORK", "gw-y")]);
            Assert.Contains("already used as a group name", dup); // names are unique case-insensitively

            var emptyName = r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("   ", "gw-x")]);
            Assert.Contains("name must not be empty", emptyName);

            var longName = r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup(new string('g', RoutingSettings.MaxGroupNameLength + 1), "gw-x")]);
            Assert.Contains($"longer than {RoutingSettings.MaxGroupNameLength}", longName);

            var emptyGw = r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "  ")]);
            Assert.Contains("gateway must be a non-empty node id", emptyGw);

            // Rejections never touch disk or memory: the original group is intact.
            Assert.Equal(new[] { ("Work", "gw-w") }, r.ExitGroups.Select(g => (g.Name, g.Gateway)));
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
    public void Rule_Membership_Ref_Must_Resolve_To_A_Group_Case_Insensitively()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("Youtube Video", "gw-ru")]));

            // A dangling ref is rejected whether the group list rides along…
            var dangling = r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x", "Nope")], []);
            Assert.Contains("unknown group 'Nope'", dangling);

            // …or arrives without one (validated against what stays on disk)…
            var danglingStored = r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x", "Nope")]);
            Assert.Contains("unknown group 'Nope'", danglingStored);

            // …while a case-insensitive match resolves fine and is stored trimmed (groups key absent = keep the stored list).
            var ok = r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-ru", "  YOUTUBE VIDEO ")]);
            Assert.Null(ok);
            Assert.Equal("YOUTUBE VIDEO", r.ExitRules[0].Group); // the ref is kept as given (trimmed) — matching stays case-insensitive

            // A blank ref is rejected like a missing one — ungrouped rows are no longer writable through the store (legacy ones still load).
            var blank = r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-ru", "   ")]);
            Assert.Contains("the group is required", blank);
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
    public void Group_Membership_Does_Not_Change_First_Match_Wins_Order()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path); // two groups, overlapping patterns — file order (not group identity) decides the winner…
            Assert.Null(r.SetExitNodes(null, [
                new IdNet.Client.Tunnel.ExitNodeRule("", "b\\.", "gw-2", "Second"),
                new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.|b\\.", "gw-1", "First"),
            ], [new IdNet.Client.Tunnel.ExitNodeGroup("First", "gw-1"), new IdNet.Client.Tunnel.ExitNodeGroup("Second", "gw-2")]));

            Assert.Equal("gw-2", r.Policy.FirstRuleMatch(["b.example"])); // the FIRST rule in file order wins, even though its group is listed second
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
    public void Cli_Add_Lands_In_Its_Named_Group_And_Others_Survive()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path); // the CLI add joins a named group — it must exist first…
            Assert.Null(r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-a", "Work")], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w"), new IdNet.Client.Tunnel.ExitNodeGroup("Home", "gw-b")]));

            // …an add lands in its group at the end (case-insensitive ref, stored trimmed as given) and keeps every other Group on disk…
            Assert.Null(r.AddExitRule("gw-b", "b\\.", "home"));
            Assert.Equal(2, r.ExitRules.Count);
            Assert.Equal("home", r.ExitRules[1].Group);           // …and the new row is live in the policy:
            Assert.Contains("gw-b", r.Policy.Candidates(["b.example"]));
            Assert.Contains("\"Groups\"", File.ReadAllText(path));

            // A remove-by-pattern reaches grouped members too; the (now empty) group entries survive for the UI to delete.
            Assert.True(r.RemoveExitRule("a\\."));
            Assert.Single(r.ExitRules);
            using var reloaded = new RoutingSettings(path);
            Assert.Equal(new[] { ("Work", "gw-w"), ("Home", "gw-b") }, reloaded.ExitGroups.Select(g => (g.Name, g.Gateway)));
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
            Assert.Null(r.SetExitNodes("gw-def", [new IdNet.Client.Tunnel.ExitNodeRule("", "mail\\.", "gw-x", "YT")], [new IdNet.Client.Tunnel.ExitNodeGroup("YT", "gw-yt")]));

            // a rules-only merge keeps the stored default and groups — and a ref to a KEPT group still resolves, case-insensitively
            Assert.Null(r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "x\\.", "gw-x", "yt")], null));
            Assert.Equal("gw-def", r.DefaultExitNodeId); // the absent default key did not clear the pick…
            Assert.Single(r.ExitGroups);                 // …nor wipe the groups

            // clearing the groups while a stored rule still references one is rejected — and nothing is written (callers must demote first)
            var err = r.MergeExitBlock(false, null, null, []);
            Assert.Equal("rule #1: unknown group 'yt'", err);
            using (var reloaded = new RoutingSettings(path)) // the failed merge left disk exactly as it was
            {
                Assert.Equal(new[] { ("YT", "gw-yt") }, reloaded.ExitGroups.Select(g => (g.Name, g.Gateway)));
            }

            // dropping the member alongside clears both in one merged write (what the UI's group delete does now): no rules + empty groups — ungrouped rows are not a valid destination state anymore
            Assert.Null(r.MergeExitBlock(false, null, [], []));
            Assert.Equal("gw-def", r.DefaultExitNodeId); // still kept…
            Assert.Empty(r.ExitGroups);                  // …while the explicit empty list cleared groups
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- mandatory group membership (plan exit-rules-mandatory-groups-collapse) ------------------------------

    [Fact]
    public void Validate_Rejects_Rules_Without_A_Group_And_Accepts_Valid_Ones()
    {
        var groups = new[] { new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w") };

        // The one gate every write path runs through: a missing/blank ref fails even without group info (the CLI paths)…
        Assert.Contains("rule #1: the group is required", RoutingSettings.Validate(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x")]));
        // …and with it; so does a dangling one…
        Assert.Equal("rule #2: the group is required (rules without a group are not applied)",
            RoutingSettings.Validate(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "ok\\.", "gw-1", "Work"), new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x")], groups));
        Assert.Contains("unknown group 'Nope'", RoutingSettings.Validate(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x", "Nope")], groups));

        // …while a valid one passes — trimmed and case-insensitive against the stored names.
        Assert.Null(RoutingSettings.Validate("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x", "  WORK ")], groups));
    }

    [Fact]
    public void Merge_Rejects_Ungrouped_Incoming_Rules_But_Accepts_Grouped_Ones() // the web PUT's path
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w")]));

            // An incoming rule without a group is rejected on the MERGED result — nothing half-saved…
            var err = r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x")], null);
            Assert.Equal("rule #1: the group is required (rules without a group are not applied)", err);

            // …while one whose ref resolves to a KEPT group lands.
            Assert.Null(r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "a\\.", "gw-x", "work")], null));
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
    public void Legacy_Ungrouped_Only_File_Loads_Lists_But_Starts_No_Policy_And_No_Observation() // variant c
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Rules":[{"Id":"r1","Pattern":"legacy\\\\.example$","Gateway":"gw-legacy"}]}}""");
            using var r = new RoutingSettings(path);

            Assert.Single(r.ExitRules);                            // the row loads and stays listed…
            Assert.Null(r.ExitRules[0].Group);                     // …ungrouped as stored, untouched by the upgrade.
            Assert.Equal(0, r.Policy.RuleCount);                   // but it is inert in the live policy — no opinion at all:
            Assert.Empty(r.Policy.Candidates(["legacy.example"]));
            Assert.False(r.Policy.WantsObservation);               // …and a file holding ONLY legacy rows must not start DNS observation.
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
    public void Cli_Add_Paths_Reject_A_Missing_Or_Unknown_Group_Before_Persisting() // the CLI's write paths
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);

            Assert.Contains("the group is required", r.AddExitRule("gw-1", "a\\.", ""));   // an empty ref…
            Assert.Empty(r.ExitRules);                                                     // …persists nothing.
            var unknownNoGroups = r.AddExitRule("gw-1", "b\\.", "Nope");                   // a dangling one (no groups stored at all)…
            Assert.Contains("unknown group 'Nope'", unknownNoGroups);                       // …errors before persisting too:
            Assert.Empty(r.ExitRules);

            var badBulk = r.AddExitRules("gw-1", ["a.example"], "   ");                    // the bulk add runs the same gate…
            Assert.Contains("the group is required", badBulk.Error);                        // …and so does a blank ref there:
            Assert.Empty(r.ExitRules);

            Assert.Null(r.SetExitNodes(null, [], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w")]));
            var ok = r.AddExitRule("gw-1", "a\\.", "work");                                 // while a case-insensitive ref to an existing group lands…
            Assert.Null(ok);                                                                // …live in the policy:
            Assert.Contains("gw-1", r.Policy.Candidates(["a.example"]));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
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

    [Fact]
    public void The_Static_Save_Preserves_A_Stored_Advertised_List()
    {
        // Save() is the first-start migration path — a read-modify-write that must never wipe an existing policy.
        var path = TempPath();
        try
        {
            using (var r = new RoutingSettings(path))
            {
                Assert.Null(r.SetAdvertisedSubnets(["192.168.50.0/24"]));
            }

            RoutingSettings.Save(path, ["172.16.0.0/12"]); // the migration writes subnets only…
            using (var reloaded = new RoutingSettings(path))
            {
                Assert.Equal(new[] { "172.16.0.0/12" }, reloaded.LocalSubnets);   // …what it was told to write…
                Assert.Equal(new[] { "192.168.50.0/24" }, reloaded.AdvertisedSubnets); // …without touching the advertised list on disk
            }

            var bare = TempPath(); // a file that never had an advertised list keeps its exact pre-feature shape after a migration save too
            try { RoutingSettings.Save(bare, ["172.16.0.0/12"]); Assert.DoesNotContain("AdvertisedSubnets", File.ReadAllText(bare)); }
            finally
            {
                if (File.Exists(bare))
                {
                    File.Delete(bare);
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

    // ---- machine-wide DNS egress (plan client-dns-modes, moved out of profiles 2026-10-08) -------------

    [Fact]
    public void Dns_Keys_Read_As_Defaults_Until_Set_And_Roundtrip()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode); // a pre-move file has no DNS keys — the defaults apply…
            Assert.Equal("cloudflare", r.DohProvider);
            r.SetLocalSubnets(["10.9.8.0/24"]); // …and an unrelated save must not start writing them (old shape kept)
            var shape = File.ReadAllText(path);
            Assert.DoesNotContain("DnsMode", shape);
            Assert.DoesNotContain("DohProvider", shape);

            Assert.Null(r.SetDns("direct-doh", "google"));
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DirectDoh, r.DnsMode);
            Assert.Equal("google", r.DohProvider);
            var raw = File.ReadAllText(path); // once set, the keys land in the store's PascalCase shape…
            Assert.Contains("\"DnsMode\":\"direct-doh\"", raw);
            Assert.Contains("\"DohProvider\":\"google\"", raw);
            Assert.Contains("\"LocalSubnets\":[\"10.9.8.0/24\"]", raw); // …without disturbing the other slots

            using var reloaded = new RoutingSettings(path); // a fresh process reads the same choice back
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DirectDoh, reloaded.DnsMode);
            Assert.Equal("google", reloaded.DohProvider);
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
            Assert.Null(r.SetDns("direct-doh", "google"));
            Assert.Null(r.SetDns("system", null)); // no provider required — whatever is stored is kept
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
            Assert.Equal("google", r.DohProvider);
            var raw = File.ReadAllText(path);
            Assert.Contains("\"DnsMode\":\"system\"", raw);
            Assert.Contains("\"DohProvider\":\"google\"", raw);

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

            Assert.Contains("unknown DNS mode 'split' — use direct-doh or system", r.SetDns("split", null)); // strict mode parse…
            Assert.Contains("use direct-doh or system", r.SetDns("tunnel-doh", null));  // …removed names are refused with the same hint (plan dns-two-mode-unification)…
            Assert.Contains("use direct-doh or system", r.SetDns("gateway", null));     // …both of them
            Assert.Contains("unknown DoH provider", r.SetDns(null, "ftp://nope/")); // …and the shared provider table both reject…
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);  // …and a rejection changes nothing on disk or in memory
            Assert.Equal("cloudflare", r.DohProvider);

            Assert.Null(r.SetDns(" DIRECT-DOH ", "https://dns.example/dns-query")); // a tolerant input lands canonical…
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DirectDoh, r.DnsMode);
            Assert.Equal("https://dns.example/dns-query", r.DohProvider);
            Assert.Contains("\"DnsMode\":\"direct-doh\"", File.ReadAllText(path));

            Assert.Null(r.SetDns(null, "   ")); // an explicit blank provider resets to the default…
            Assert.Equal("cloudflare", r.DohProvider);
            Assert.Null(r.SetDns(null, null));  // …and an all-absent write is a persisted no-op that keeps both slots
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DirectDoh, r.DnsMode);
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
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"DnsMode":"nonsense","DohProvider":"ftp://x/"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode); // unknown → the default, never a crash
            Assert.Equal("cloudflare", r.DohProvider);                          // unresolvable → the default preset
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
            // "never set" — the system default applies (with the provider slot untouched)…
            File.WriteAllText(path, $$"""{"LocalSubnets":["10.9.8.0/24"],"DnsMode":"{{removed}}","DohProvider":"google"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
            Assert.Equal("google", r.DohProvider);

            // …and the next save rewrites the file: the unparseable key is dropped entirely (the store's normalized shape).
            r.SetLocalSubnets(["10.9.8.0/24"]);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("DnsMode", raw);
            Assert.Contains("\"DohProvider\":\"google\"", raw);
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
    public void SeedFromLegacyProfiles_Migrates_The_Active_Profiles_Dns_Choice()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            // A 24f9267-era profiles.json: two profiles disagree — the ACTIVE one's choice is what the next connect
            // would have used, so it wins over file order.
            File.WriteAllText(profiles, """
            {"Profiles":[{"Id":"p1","Name":"a","DnsMode":"gateway","DohProvider":"google"},{"Id":"p2","Name":"b","DnsMode":"tunnel-doh","DohProvider":"adguard"}],"Active":"p2"}
            """);

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            using var r = new RoutingSettings(routing);
            // The ACTIVE profile's provider survives, but "tunnel-doh" is a removed name (plan dns-two-mode-unification) —
            // it migrates as "not set", so the machine lands on the system default with the stored preset kept.
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
            Assert.Equal("adguard", r.DohProvider);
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
    public void SeedFromLegacyProfiles_Falls_Back_To_The_First_Profile_Carrying_Dns_Keys()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            // The active profile has no DNS keys (a pre-move profile) — the first one carrying them is migrated instead.
            File.WriteAllText(profiles, """
            {"Profiles":[{"Id":"p1","Name":"a","DnsMode":"gateway","DohProvider":"google"},{"Id":"p2","Name":"b"}],"Active":"p2"}
            """);

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            using var r = new RoutingSettings(routing);
            // The provider survives; the removed "gateway" name migrates as "not set" — the system default applies.
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
            Assert.Equal("google", r.DohProvider);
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
    public void SeedFromLegacyProfiles_Merges_Dns_Into_An_Existing_Routing_File_Without_Overwriting()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            new RoutingSettings(routing).SetLocalSubnets(["172.16.0.0/12"]); // the machine already has a routing file, but no DNS keys…
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DnsMode":"gateway","DohProvider":"google"}],"Active":"p1"}""");

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            using (var r = new RoutingSettings(routing))
            {
                Assert.Equal(new[] { "172.16.0.0/12" }, r.LocalSubnets); // …so the subnets stay exactly as configured…
                // …and only the missing DNS keys are merged in — the removed "gateway" name carries no mode, so the
                // system default applies with the legacy provider preset on top.
                Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
                Assert.Equal("google", r.DohProvider);
            }

            // A machine that HAS a DNS choice is never overwritten by the migration — even with legacy keys still around.
            using (var r = new RoutingSettings(routing))
            {
                Assert.Null(r.SetDns("direct-doh", null));
            }

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DirectDoh, new RoutingSettings(routing).DnsMode);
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
    public void SeedFromLegacyProfiles_Ignores_Garbage_Legacy_Dns_Values()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            // Unparseable values migrate as "not set" — with nothing else to seed, no routing file is created at all.
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DnsMode":"split","DohProvider":"ftp://x/"}],"Active":"p1"}""");

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);

            Assert.False(File.Exists(routing));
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
    public void DesktopApp_Seeds_Dns_From_A_Legacy_Profiles_File_On_First_Start()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DnsMode":"gateway","DohProvider":"google"}],"Active":"p1"}""");

            var app = new DesktopApp(profilesPath: profiles, statsPath: TempPath("stats"),
                accessRulesPath: TempPath("access"), routingPath: routing);
            try
            {
                // The provider preset survived the upgrade; the removed "gateway" name migrates as "not set", so the
                // system default applies (plan dns-two-mode-unification).
                Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, app.Routing.DnsMode);
                Assert.Equal("google", app.Routing.DohProvider);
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

    // ---- full-tunnel / mesh-only connect mode (plan mesh-only-mode) ------------------------------------------

    [Fact]
    public void AllowedApps_Slot_Persists_Only_A_NonEmpty_List_And_Keeps_Old_File_Shapes()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Empty(r.AllowedApps); // no key yet = unrestricted (every app routed)…
            Assert.False(File.Exists(path)); // …and reading defaults must not even mint the file, let alone the key

            Assert.Null(r.SetAllowedApps([" com.android.chrome ", "com.android.chrome", "", "com.foo"])); // trims, drops empties, dedupes, keeps order
            Assert.Equal(["com.android.chrome", "com.foo"], r.AllowedApps.ToArray());
            Assert.Contains("\"AllowedApps\":[\"com.android.chrome\",\"com.foo\"]", File.ReadAllText(path)); // plan traffic-rules-app-groups: the tunnel-app mirror…
            Assert.Contains("""AppGroups":[{"Name":"Apps","Gateway":"","Apps":["com.android.chrome","com.foo"]}]""", File.ReadAllText(path)); // …of the one migrated group

            using (var reloaded = new RoutingSettings(path))   // a fresh process reads the list back — selection survives restarts
            {
                Assert.Equal(["com.android.chrome", "com.foo"], reloaded.AllowedApps.ToArray());
            }

            Assert.Null(r.SetAllowedApps([]));                 // clearing removes the KEY entirely (= all apps again)…
            Assert.Empty(r.AllowedApps);
            Assert.DoesNotContain("AllowedApps", File.ReadAllText(path));

            // A pre-slot file with other keys configured gains NO AllowedApps key from an unrelated save.
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"]}""");
            new RoutingSettings(path).SetLocalSubnets(["10.9.8.0/24"]);
            Assert.Equal("""{"LocalSubnets":["10.9.8.0/24"]}""", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    // ---- app groups (plan traffic-rules-app-groups) -----------------------------------------------------------

    private static string AppGroupsText(RoutingSettings r) => string.Join(" | ", r.AppGroups.Select(g => $"{g.Name}@{g.Gateway}:{string.Join(",", g.Apps)}"));

    [Fact]
    public void App_Groups_Roundtrip_Through_The_File_With_The_Tunnel_App_Mirror()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Empty(r.AppGroups);
            Assert.Null(r.MergeExitBlock(false, null, null, null,
            [
                new AppGroup(" Work ", " node-a ", [" firefox ", "firefox", "", "org.telegram.desktop"]),
                new AppGroup("Direct", "local", ["steam"]),
                new AppGroup("Later", "", ["chromium"]),
                new AppGroup("Empty", "node-b", []), // an empty group is fine, like an empty domain group
            ]));

            // Stored trimmed, empty ids dropped, a repeat inside one group kept once.
            Assert.Equal("Work@node-a:firefox,org.telegram.desktop | Direct@local:steam | Later@:chromium | Empty@node-b:", AppGroupsText(r));
            // Tunnel apps = members of node and not-chosen groups, in group order; "this device" members apart.
            Assert.Equal(["firefox", "org.telegram.desktop", "chromium"], r.TunnelApps);
            Assert.Equal(r.TunnelApps, r.AllowedApps); // AllowedApps keeps its meaning: the apps that use the tunnel
            Assert.Equal(["steam"], r.LocalApps);

            var raw = File.ReadAllText(path);
            Assert.Contains("""AppGroups":[{"Name":"Work","Gateway":"node-a","Apps":["firefox","org.telegram.desktop"]},{"Name":"Direct","Gateway":"local","Apps":["steam"]},{"Name":"Later","Gateway":"","Apps":["chromium"]},{"Name":"Empty","Gateway":"node-b","Apps":[]}]""", raw);
            Assert.Contains("\"AllowedApps\":[\"firefox\",\"org.telegram.desktop\",\"chromium\"]", raw); // the top-level mirror: tunnel apps only

            using (var reloaded = new RoutingSettings(path)) // a fresh process reads the groups back — ExitNodes.AppGroups is the truth
            {
                Assert.Equal(AppGroupsText(r), AppGroupsText(reloaded));
                Assert.Equal(["steam"], reloaded.LocalApps);
            }

            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("Direct", "local", ["steam"])])); // only "this device" apps left…
            raw = File.ReadAllText(path);
            Assert.Contains("AppGroups", raw);
            Assert.DoesNotContain("AllowedApps", raw); // …so the mirror has nothing to carry: no key
            Assert.Empty(r.AllowedApps);

            Assert.Null(r.MergeExitBlock(false, null, null, null, [])); // [] clears every group — the block and the mirror go with them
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

    [Theory]
    [InlineData("""{"LocalSubnets":[],"AllowedApps":[" com.a ","com.b","com.a",""],"ExitNodes":{"Default":"node-a","Rules":[]}}""", "node-a")] // the default is a node: the apps followed it
    [InlineData("""{"LocalSubnets":[],"AllowedApps":["com.a","com.b"],"ExitNodes":{"Default":"local","Rules":[]}}""", "")] // "this device" is no node: not chosen
    [InlineData("""{"LocalSubnets":[],"AllowedApps":["com.a","com.b"]}""", "")] // no default (auto): not chosen
    public void A_PreFeature_App_List_Migrates_Into_One_Apps_Group_Persisted_By_The_Next_Write(string json, string gateway)
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, json);
            using (var r = new RoutingSettings(path))
            {
                var group = Assert.Single(r.AppGroups);
                Assert.Equal(("Apps", gateway), (group.Name, group.Gateway));
                Assert.Equal(["com.a", "com.b"], group.Apps);
                Assert.Equal(["com.a", "com.b"], r.AllowedApps); // the same apps keep using the tunnel
                Assert.Equal(json, File.ReadAllText(path));      // reading alone never rewrites the file…

                r.SetLocalSubnets(["10.0.0.0/8"]);               // …the next write persists the migrated group
            }

            var raw = File.ReadAllText(path);
            Assert.Contains($$"""AppGroups":[{"Name":"Apps","Gateway":"{{gateway}}","Apps":["com.a","com.b"]}]""", raw);
            Assert.Contains("\"AllowedApps\":[\"com.a\",\"com.b\"]", raw); // the mirror keeps an older build routing them
            using var reloaded = new RoutingSettings(path);
            Assert.Equal($"Apps@{gateway}:com.a,com.b", AppGroupsText(reloaded));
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
    [InlineData("""{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Default":"local","Groups":[{"Name":"G","Gateway":"n1"}],"Rules":[{"Id":"1","Pattern":"x","Gateway":"n1","Group":"G"}]}}""")]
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
            Assert.Null(r.MergeExitBlock(false, null, null, null)); // …and an exit-block merge that keeps the (empty) app groups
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
    public void Hand_Edited_App_Groups_Load_Leniently_The_First_Group_Wins_With_A_Warning()
    {
        var path = TempPath();
        var app = $"org.dup.{Guid.NewGuid():N}";  // unique: no parallel test can log these lines
        var name = $"team-{Guid.NewGuid():N}";
        var twin = name.ToUpperInvariant();       // the same name, case-insensitively
        try
        {
            File.WriteAllText(path, $$"""
                {"LocalSubnets":[],"ExitNodes":{"AppGroups":[
                  {"Name":" {{name}} ","Gateway":" node-a ","Apps":[" {{app}} ","",null,"com.x","com.x"]},
                  {"Name":"Other","Gateway":"local","Apps":["{{app}}","com.y"]},
                  {"Name":"{{twin}}","Gateway":"node-b","Apps":["com.z"]},
                  {"Name":"Bare"}]},
                 "AllowedApps":["com.not-read"]}
                """);
            using var r = new RoutingSettings(path);

            // Trimmed, empty / null ids dropped, a repeat inside a group kept once; a group without Apps loads empty.
            Assert.Equal($"{name}@node-a:{app},com.x | Other@local:com.y | Bare@:", AppGroupsText(r));
            // One warning per problem and load (≥: a late watcher event on the hand-written file may reload it once more).
            Assert.True(CountLog($"routing.json: app “{app}” is in two groups: “{name}” and “Other” — keeping it in “{name}”") >= 1);
            Assert.True(CountLog($"routing.json: a second app group named “{twin}” — keeping the first, dropping this one") >= 1);
            Assert.Equal([app, "com.x"], r.AllowedApps); // ExitNodes.AppGroups present: the top-level AllowedApps is a mirror, never read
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
            var groups = string.Join(",", Enumerable.Range(1, 9).Select(i => $$"""{"Name":"G{{i}}","Gateway":"node-{{i}}","Apps":["app.{{i}}"]}"""));
            File.WriteAllText(path, """{"LocalSubnets":[],"ExitNodes":{"Rules":[],"AppGroups":[""" + groups + "]}}");
            using var r = new RoutingSettings(path);
            Assert.Equal(9, r.AppGroups.Count); // loads as is — only writes are validated

            // A save that does not carry app groups keeps them unvalidated — over the limit, or not chosen on a host that needs a node.
            Assert.Null(r.MergeExitBlock(false, null, [new IdNet.Client.Tunnel.ExitNodeRule("", "x\\.", "gw-w", "Work")], [new IdNet.Client.Tunnel.ExitNodeGroup("Work", "gw-w")], null, requireAppGateway: true));
            using (var reloaded = new RoutingSettings(path))
            {
                Assert.Equal(9, reloaded.AppGroups.Count);
                Assert.Single(reloaded.ExitRules);
            }

            // Sending them back is a write: rejected, nothing changes.
            Assert.Equal("app groups can use at most 8 different exit nodes (found 9)", r.MergeExitBlock(false, null, null, null, [.. r.AppGroups]));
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
    public void Merge_Rejects_Every_Invalid_App_Group_List_Before_Writing_Any_Slot()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("Kept", "local", ["com.kept"])]));
            var before = File.ReadAllText(path);

            void Rejected(string expected, List<AppGroup> groups, bool requireAppGateway = false)
            {
                // The same merge also replaces the default, rules and groups — none of them may land either.
                Assert.Equal(expected, r.MergeExitBlock(true, "node-new", [], [new IdNet.Client.Tunnel.ExitNodeGroup("G", "gw-g")], groups, requireAppGateway));
                Assert.Equal(before, File.ReadAllText(path));
                Assert.Equal("Kept@local:com.kept", AppGroupsText(r));
                Assert.Null(r.DefaultExitNodeId);
                Assert.Empty(r.ExitGroups);
            }

            Rejected("app group #2: the name must not be empty", [new("A", "local", []), new("  ", "local", [])]);
            Rejected("an app group named “work” already exists", [new("Work", "node-a", []), new(" work ", "local", [])]); // case-insensitive
            Rejected("app “firefox” is in two groups: “A” and “B”", [new("A", "node-a", ["firefox"]), new("B", "local", [" firefox "])]);
            Rejected("app group “A” needs an exit node or this device", [new("A", " ", ["firefox"])], requireAppGateway: true);
            Rejected("app groups can use at most 8 different exit nodes (found 9)", [.. Enumerable.Range(1, 9).Select(i => new AppGroup($"G{i}", $"node-{i}", []))]);

            // Not chosen is fine where the host cannot pick a node per app (no gateway required)…
            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("A", "", ["firefox"])]));
            Assert.Equal("A@:firefox", AppGroupsText(r));

            // …and the limit counts distinct NODES: 8 nodes (one named twice) plus "this device" and not chosen pass.
            List<AppGroup> eight = [.. Enumerable.Range(1, 8).Select(i => new AppGroup($"G{i}", $"node-{i}", [$"app.{i}"])),
                new("Again", "node-1", []), new("Here", "local", ["app.local"]), new("Later", "", ["app.later"])];
            Assert.Null(r.MergeExitBlock(false, null, null, null, eight));
            Assert.Equal(11, r.AppGroups.Count);
            Assert.Equal(11, new RoutingSettings(path).AppGroups.Count);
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
    public void SetAllowedApps_Replaces_The_App_Groups_With_The_Migrated_Group()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, null, [new AppGroup("Work", "node-a", ["com.w"]), new AppGroup("Direct", "local", ["com.d"])]));

            Assert.Null(r.SetAllowedApps([" com.a ", "com.a", "", "com.b"])); // no default (auto) → not chosen
            Assert.Equal("Apps@:com.a,com.b", AppGroupsText(r));
            Assert.Empty(r.LocalApps); // the whole list is replaced

            Assert.Null(r.SetExitNodes("node-x", []));  // a node default…
            Assert.Null(r.SetAllowedApps(["com.c"]));
            Assert.Equal("Apps@node-x:com.c", AppGroupsText(r)); // …becomes the group's gateway
            Assert.Null(r.SetExitNodes("local", []));   // "this device" is no node
            Assert.Null(r.SetAllowedApps(["com.c"]));
            Assert.Equal("Apps@:com.c", AppGroupsText(r));
            Assert.Equal("Apps@:com.c", AppGroupsText(new RoutingSettings(path)));

            Assert.Null(r.SetAllowedApps([])); // an empty list clears every group
            Assert.Empty(r.AppGroups);
            Assert.DoesNotContain("AppGroups", File.ReadAllText(path));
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
    public void The_Static_Rewrite_Paths_Keep_The_App_Groups()
    {
        var routing = TempPath();
        var profiles = TempPath("profiles");
        try
        {
            const string groups = """{"Name":"Work","Gateway":"node-a","Apps":["com.w"]},{"Name":"Direct","Gateway":"local","Apps":["com.d"]}""";
            File.WriteAllText(routing, $$"""{"LocalSubnets":["10.1.0.0/16"],"ExitNodes":{"Rules":[],"AppGroups":[{{groups}}]},"AllowedApps":["com.w"]}""");

            RoutingSettings.Save(routing, ["10.2.0.0/16"]); // the first-start seed path rewrites the whole file…
            var raw = File.ReadAllText(routing);
            Assert.Contains("10.2.0.0/16", raw);
            Assert.Contains(groups, raw);                        // …keeping the app groups…
            Assert.Contains("\"AllowedApps\":[\"com.w\"]", raw); // …and their mirror

            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DohProvider":"google"}],"Active":"p1"}""");
            RoutingSettings.SeedFromLegacyProfiles(profiles, routing); // an existing file without DNS keys gains them…
            raw = File.ReadAllText(routing);
            Assert.Contains("\"DohProvider\":\"google\"", raw);
            Assert.Contains(groups, raw); // …and keeps the app groups too
        }
        finally
        {
            foreach (var f in new[] { routing, profiles })
            {
                if (File.Exists(f))
                {
                    File.Delete(f);
                }
            }
        }
    }

    [Fact]
    public void FullTunnel_Defaults_To_On_And_Persists_Only_An_Explicit_Off()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.True(r.FullTunnel);  // a fresh machine (no key yet) reads as full tunnel ON — pre-feature files keep working…
            Assert.False(r.MeshOnly);   // …and the consumer-facing name is its negation

            Assert.Null(r.SetFullTunnel(false)); // the user unticks the box…
            Assert.False(r.FullTunnel);          // …memory flips at once (no reconnect needed to observe it)…
            Assert.True(r.MeshOnly);
            Assert.Contains("\"FullTunnel\":false", File.ReadAllText(path)); // …and the file carries the explicit false…

            using (var reloaded = new RoutingSettings(path)) // …which a fresh process reads back as mesh-only
            {
                Assert.False(reloaded.FullTunnel);
                Assert.True(reloaded.MeshOnly);
            }

            Assert.Null(r.SetFullTunnel(true)); // ticking it back on writes NOTHING — the key leaves the file entirely…
            Assert.True(r.FullTunnel);
            Assert.False(r.MeshOnly);
            Assert.DoesNotContain("FullTunnel", File.ReadAllText(path)); // …so a machine that never unticks keeps the exact old shape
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
    public void Legacy_File_Without_The_FullTunnel_Key_Reads_As_On_And_Keeps_Its_Old_Shape()
    {
        var path = TempPath();
        try
        {
            // A pre-feature file: only the subnets key — it must read as full tunnel ON…
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"]}""");
            using (var legacy = new RoutingSettings(path))
            {
                Assert.True(legacy.FullTunnel);
                Assert.False(legacy.MeshOnly);
            }

            // …and an unrelated save must not start writing a FullTunnel key (the upgrade keeps the file byte-identical).
            new RoutingSettings(path).SetLocalSubnets(["10.9.8.0/24"]);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("FullTunnel", raw);
            Assert.Equal("""{"LocalSubnets":["10.9.8.0/24"]}""", raw);

            Assert.True(new RoutingSettings(path).FullTunnel); // a fresh process still reads ON from the untouched file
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
    public async Task Hand_Edited_FullTunnel_Hot_Reloads_Memory()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            r.SetLocalSubnets(["192.168.1.0/24"]); // create the file so there is something to hand-edit
            Assert.True(r.FullTunnel);

            // An external writer (the CLI, a hand edit) flips the switch — atomic tmp+move like any editor.
            File.WriteAllText(path + ".tmp", """{"LocalSubnets":["192.168.1.0/24"],"FullTunnel":false}""");
            File.Move(path + ".tmp", path, overwrite: true);

            var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is 150 ms — allow slow CI filesystems
            while (!r.MeshOnly && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.True(r.MeshOnly);    // the live store picked up the external edit…
            Assert.False(r.FullTunnel); // …hot: no reconnect, no re-read by anyone else

            // Dropping the key again resets memory to full tunnel ON (the last-good-state rule, applied at the next connect).
            File.WriteAllText(path + ".tmp", """{"LocalSubnets":["192.168.1.0/24"]}""");
            File.Move(path + ".tmp", path, overwrite: true);
            var back = DateTime.UtcNow.AddSeconds(5);
            while (r.MeshOnly && DateTime.UtcNow < back)
            {
                await Task.Delay(50);
            }

            Assert.True(r.FullTunnel);
            Assert.False(r.MeshOnly);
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
    public void Static_Save_Preserves_A_Stored_FullTunnel_Off()
    {
        var path = TempPath();
        try
        {
            using (var r = new RoutingSettings(path))
            {
                Assert.Null(r.SetFullTunnel(false));
            }

            // The first-start migration's writer must not flip a stored mesh-only choice back to full tunnel.
            RoutingSettings.Save(path, ["10.0.0.0/8"]);

            using var reloaded = new RoutingSettings(path);
            Assert.Equal(new[] { "10.0.0.0/8" }, reloaded.LocalSubnets); // …what it was told to write…
            Assert.False(reloaded.FullTunnel);                          // …without touching the mesh-only choice on disk
            Assert.True(reloaded.MeshOnly);
            Assert.Contains("\"FullTunnel\":false", File.ReadAllText(path));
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
    public void SeedFromLegacyProfiles_Preserves_A_Stored_FullTunnel_Off()
    {
        var profiles = TempPath("profiles");
        var routing = TempPath();
        try
        {
            new RoutingSettings(routing).SetFullTunnel(false); // the machine already runs mesh-only…
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DnsMode":"gateway","DohProvider":"google"}],"Active":"p1"}""");

            RoutingSettings.SeedFromLegacyProfiles(profiles, routing); // …and a legacy upgrade must not flip it back

            using var r = new RoutingSettings(routing);
            Assert.False(r.FullTunnel); // the mesh-only choice survived the migration…
            Assert.True(r.MeshOnly);
            // …while the DNS choice was merged in — the removed "gateway" name carries no mode, so the system
            // default applies with the legacy provider preset on top (plan dns-two-mode-unification).
            Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.System, r.DnsMode);
            Assert.Equal("google", r.DohProvider);
        }
        finally
        {
            File.Delete(profiles); if (File.Exists(routing))
            {
                File.Delete(routing);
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
            File.WriteAllText(path, """{"LocalSubnets":["10.9.8.0/24"],"FullTunnel":false,"Transport":"carrier-pigeon"}""");
            using var r = new RoutingSettings(path);
            Assert.Equal(DataTransport.Udp, r.Transport);            // garbage never reaches connect…
            Assert.Equal(new[] { "10.9.8.0/24" }, r.LocalSubnets);    // …and the rest of the file still loads
            Assert.False(r.FullTunnel);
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
    public void Static_Save_And_Legacy_Seed_Preserve_A_Stored_Tcp_Transport()
    {
        var profiles = TempPath("profiles");
        var path = TempPath();
        try
        {
            new RoutingSettings(path).SetTransport("tcp");
            RoutingSettings.Save(path, ["10.0.0.0/8"]); // the first-start migration's writer…
            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DnsMode":"gateway","DohProvider":"google"}],"Active":"p1"}""");
            RoutingSettings.SeedFromLegacyProfiles(profiles, path); // …and the legacy DNS seed must not flip tcp back to udp

            using var r = new RoutingSettings(path);
            Assert.Equal(DataTransport.Tcp, r.Transport);
            Assert.Equal(new[] { "10.0.0.0/8" }, r.LocalSubnets);
        }
        finally
        {
            File.Delete(profiles);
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

    private const string UnsupportedModeLine = "routing.json: route mode '{0}' is no longer supported — reading it as mesh only; pick Full tunnel to route internet traffic";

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
            Assert.Null(RouteModes.Parse(bad));               // unknown names — the removed ones included — are rejected…
            Assert.False(RouteModes.TryParse(bad, out _));   // …by both shapes of the helper
        }

        // The removed names are recognized only for the "was removed" error text.
        Assert.True(RouteModes.IsRemoved("apps"));
        Assert.True(RouteModes.IsRemoved(" Domains "));
        foreach (var other in new[] { null, "", "full", "mesh", "split", "app" })
        {
            Assert.False(RouteModes.IsRemoved(other));
        }
    }

    [Theory]
    // Files without a RouteMode key infer from FullTunnel alone: false → mesh, true/absent → full. The app list, rules and a
    // LOCAL default are no inference inputs any more (plan full-tunnel-app-domain-rules) — full tunnel applies them all.
    [InlineData("""{"LocalSubnets":["10.9.8.0/24"]}""", "full")]
    [InlineData("""{"LocalSubnets":[],"FullTunnel":true}""", "full")]
    [InlineData("""{"LocalSubnets":[],"FullTunnel":false}""", "mesh")]
    [InlineData("""{"LocalSubnets":[],"FullTunnel":false,"AllowedApps":["com.a"],"ExitNodes":{"Default":"local"}}""", "mesh")]
    [InlineData("""{"LocalSubnets":[],"AllowedApps":["com.a"]}""", "full")] // a non-empty list no longer turns app split on
    [InlineData("""{"LocalSubnets":[],"ExitNodes":{"Default":"local","Groups":[{"Name":"G","Gateway":"n1"}],"Rules":[{"Id":"1","Pattern":"x","Gateway":"n1","Group":"G"}]}}""", "full")]
    [InlineData("""{"LocalSubnets":[],"ObserveDns":true}""", "full")]
    public void RouteMode_Is_Inferred_From_FullTunnel_For_Keyless_Files_Without_Rewriting_Them(string json, string expected)
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, json);
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(expected, r.RouteMode.ToWire());
                Assert.Equal(expected != "mesh", r.FullTunnel); // FullTunnel/MeshOnly are derived from the mode
                Assert.Equal(expected == "mesh", r.MeshOnly);
                Assert.Equal(expected == "full", r.RouteModeStored); // full IS stored as no key; a keyless mesh is inference until the next save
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
    [InlineData("apps")]     // the removed App split…
    [InlineData("domains")]  // …and Domain routing
    [InlineData(" DOMAINS ")]
    [InlineData("warp")]     // garbage
    public void Unknown_Stored_RouteMode_Reads_As_Mesh_With_A_Warning_And_Is_Rewritten_Canonically(string stored)
    {
        var path = TempPath();
        var line = string.Format(UnsupportedModeLine, stored.Trim());
        try
        {
            // ExitRulesEnabled rides along: round-tripped verbatim, read by nothing.
            File.WriteAllText(path, $$"""{"LocalSubnets":[],"AllowedApps":["com.a"],"ExitRulesEnabled":false,"ExitNodes":{"Default":"local"},"RouteMode":"{{stored}}"}""");
            var before = CountLog(line);
            using var r = new RoutingSettings(path);
            Assert.Equal(RouteMode.Mesh, r.RouteMode); // the user re-picks Full tunnel — no silent migration into full
            Assert.True(r.MeshOnly);
            Assert.True(r.RouteModeStored);
            Assert.True(CountLog(line) > before); // the warning names the value (≥: a parallel test may load the same removed name)

            r.SetLocalSubnets(["10.0.0.0/8"]); // the next save rewrites it canonically
            var raw = File.ReadAllText(path);
            Assert.Contains("\"RouteMode\":\"mesh\"", raw);
            Assert.Contains("\"FullTunnel\":false", raw);
            Assert.Contains("\"ExitRulesEnabled\":false", raw);
            Assert.Equal(["com.a"], r.AllowedApps.ToArray()); // nothing else is touched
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
    public void Mesh_Writes_RouteMode_And_The_FullTunnel_Mirror_Full_Writes_No_Key()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Equal(RouteMode.Full, r.RouteMode); // a fresh machine is full tunnel
            // Everything full tunnel applies is stored — none of it may force an explicit "full" key any more.
            Assert.Null(r.SetAllowedApps(["com.a"]));
            Assert.Null(r.SetExitNodes("local", [new IdNet.Client.Tunnel.ExitNodeRule("", "youtube", "n1", "Video")], [new IdNet.Client.Tunnel.ExitNodeGroup("Video", "n1")]));

            Assert.Null(r.SetRouteMode(RouteMode.Mesh));
            var raw = File.ReadAllText(path);
            Assert.Contains("\"RouteMode\":\"mesh\"", raw);
            Assert.Contains("\"FullTunnel\":false", raw); // the downgrade mirror: an older build reads this file as mesh-only
            Assert.True(r.MeshOnly);
            Assert.Equal(RouteMode.Mesh, new RoutingSettings(path).RouteMode);

            Assert.Null(r.SetRouteMode(RouteMode.Full));
            raw = File.ReadAllText(path);
            Assert.DoesNotContain("RouteMode", raw); // full is the shape a pre-feature file already has: NO key…
            Assert.DoesNotContain("FullTunnel", raw); // …and the mirror is gone
            Assert.True(r.FullTunnel);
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
    public void Switching_Modes_Never_Clears_Apps_Rules_Groups_Or_The_Default()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetAllowedApps(["com.a", "com.b"]));
            Assert.Null(r.SetExitNodes("local", [new IdNet.Client.Tunnel.ExitNodeRule("", "youtube", "n1", "Video")], [new IdNet.Client.Tunnel.ExitNodeGroup("Video", "n1")]));

            foreach (var mode in new[] { RouteMode.Mesh, RouteMode.Full, RouteMode.Mesh, RouteMode.Full })
            {
                Assert.Null(r.SetRouteMode(mode));
                Assert.Equal(mode, r.RouteMode);
                using var reloaded = new RoutingSettings(path);
                Assert.Equal(mode, reloaded.RouteMode); // a fresh process reads the same mode
                foreach (var s in new[] { r, reloaded })
                {
                    Assert.Equal(["com.a", "com.b"], s.AllowedApps.ToArray()); // nothing full tunnel applies is cleared
                    Assert.Equal("youtube", Assert.Single(s.ExitRules).Pattern);
                    Assert.Equal("Video", Assert.Single(s.ExitGroups).Name);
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
    public void SetFullTunnel_Is_A_Shim_Over_The_Route_Mode()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetFullTunnel(false));            // false → mesh…
            Assert.Equal(RouteMode.Mesh, r.RouteMode);
            Assert.Contains("\"FullTunnel\":false", File.ReadAllText(path));
            Assert.Null(r.SetFullTunnel(true));             // …true from mesh → full…
            Assert.Equal(RouteMode.Full, r.RouteMode);
            var before = File.ReadAllText(path);
            Assert.Null(r.SetFullTunnel(true));             // …true from full stays full and writes nothing
            Assert.Equal(RouteMode.Full, r.RouteMode);
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Null(r.SetFullTunnel(false));            // false from full → mesh again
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
    public void SetRouteMode_By_Name_Accepts_Full_And_Mesh_And_Rejects_Removed_And_Unknown_Names_Without_Writing()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetRouteMode(" Mesh "));
            Assert.Equal(RouteMode.Mesh, r.RouteMode);
            var before = File.ReadAllText(path);

            Assert.Equal("route mode 'apps' was removed — use full or mesh", r.SetRouteMode("apps"));
            Assert.Equal("route mode 'Domains' was removed — use full or mesh", r.SetRouteMode(" Domains "));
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
    public void A_Stored_RouteMode_Wins_Over_Inference_And_Normalizes_The_Mirror_On_Save()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"LocalSubnets":[],"RouteMode":"full","FullTunnel":false}"""); // a contradictory hand edit
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Full, r.RouteMode); // the key is the single source of truth…
                r.SetLocalSubnets(["10.0.0.0/8"]);        // …and the next save writes full canonically: no key, no mirror
                var raw = File.ReadAllText(path);
                Assert.DoesNotContain("RouteMode", raw);
                Assert.DoesNotContain("FullTunnel", raw);
            }

            File.WriteAllText(path, """{"LocalSubnets":[],"RouteMode":"mesh"}"""); // mesh without its mirror
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Mesh, r.RouteMode);
                r.SetLocalSubnets(["10.0.0.0/8"]);
                Assert.Contains("\"FullTunnel\":false", File.ReadAllText(path)); // the mirror is added on save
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
    public void Static_Save_And_Legacy_Seed_Preserve_A_Stored_Mesh_And_Canonicalize_An_Unknown_One()
    {
        var profiles = TempPath("profiles");
        var path = TempPath();
        try
        {
            new RoutingSettings(path).SetRouteMode(RouteMode.Mesh);
            RoutingSettings.Save(path, ["10.0.0.0/8"]);                // the first-start migration's writer…
            Assert.Equal(RouteMode.Mesh, new RoutingSettings(path).RouteMode);

            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DnsMode":"direct-doh","DohProvider":"google"}],"Active":"p1"}""");
            RoutingSettings.SeedFromLegacyProfiles(profiles, path);    // …and the legacy DNS seed must never drop a stored mode
            using (var r = new RoutingSettings(path))
            {
                Assert.Equal(RouteMode.Mesh, r.RouteMode);
                Assert.Equal(IdNet.Client.Tunnel.ClientDnsMode.DirectDoh, r.DnsMode); // the seed did run
                Assert.Equal(new[] { "10.0.0.0/8" }, r.LocalSubnets);
            }

            File.WriteAllText(path, """{"LocalSubnets":[],"RouteMode":"domains"}""");
            RoutingSettings.Save(path, ["10.0.0.0/8"]); // a removed name is read as mesh and written back canonically, mirror included
            var raw = File.ReadAllText(path);
            Assert.Contains("\"RouteMode\":\"mesh\"", raw);
            Assert.Contains("\"FullTunnel\":false", raw);
        }
        finally
        {
            File.Delete(profiles);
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

            await HandEditAsync(path, """{"LocalSubnets":["192.168.1.0/24"],"RouteMode":"mesh","FullTunnel":false}""", () => r.RouteMode == RouteMode.Mesh);
            Assert.True(r.MeshOnly);

            await HandEditAsync(path, """{"LocalSubnets":["192.168.1.0/24"]}""", () => r.RouteMode == RouteMode.Full); // key dropped → inference → full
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

    // ---- section + group on/off switches (plan traffic-rules-switches) ----------------------------------------------------

    private static IdNet.Client.Tunnel.ExitNodeGroup Group(string name, string gateway, bool? enabled = null) => new(name, gateway, enabled);

    private static IdNet.Client.Tunnel.ExitNodeRule Rule(string pattern, string gateway, string group) => new("", pattern, gateway, group);

    [Fact]
    public void Section_Flags_Default_On_Roundtrip_And_Are_Written_Only_When_Off()
    {
        var path = TempPath();
        try
        {
            const string json = """{"LocalSubnets":["10.9.8.0/24"],"ExitNodes":{"Default":"gw-1","Groups":[{"Name":"G","Gateway":"n1"}],"Rules":[{"Id":"1","Pattern":"x","Gateway":"n1","Group":"G"}]}}""";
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
            Assert.Single(r.ExitRules); // off keeps every rule and group stored
            Assert.Single(r.ExitGroups);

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
    public void A_Stale_Legacy_ExitRulesEnabled_False_Does_Not_Turn_Domain_Rules_Off()
    {
        var path = TempPath();
        try
        {
            const string json = """{"LocalSubnets":[],"ExitRulesEnabled":false,"ExitNodes":{"Groups":[{"Name":"G","Gateway":"n1"}],"Rules":[{"Id":"1","Pattern":"example\\.ru$","Gateway":"n1","Group":"G"}]}}""";
            File.WriteAllText(path, json);
            using var r = new RoutingSettings(path);
            Assert.False(r.ExitRoutingEnabled);  // the retired key is still read verbatim…
            Assert.True(r.DomainRulesEnabled);   // …but it is NOT the new switch
            Assert.Equal(1, r.Policy.RuleCount); // the rule applies
            Assert.Contains("n1", r.Policy.Candidates(["example.ru"]));

            r.SetLocalSubnets([]); // a rewrite keeps the retired key verbatim and adds no new one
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
    public void Group_Enabled_Roundtrips_And_Only_A_Disabled_Group_Carries_The_Field()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, [Rule("a\\.", "n1", "Work"), Rule("b\\.", "n2", "Other")], [Group(" Work ", " n1 ", false), Group("Other", "n2", true)],
                [new AppGroup("Video", "n3", ["org.video"], false), new AppGroup("Chat", "", ["org.chat"], true)]));

            // Stored normalised: off stays false, on (true) becomes null — so an all-enabled profile's file shape is unchanged.
            Assert.Equal([Group("Work", "n1", false), Group("Other", "n2")], r.ExitGroups);
            Assert.False(r.ExitGroups[0].IsEnabled);
            Assert.True(r.ExitGroups[1].IsEnabled);
            Assert.Equal([false, null], r.AppGroups.Select(g => g.Enabled));
            Assert.Equal([false, true], r.AppGroups.Select(g => g.IsEnabled));

            var raw = File.ReadAllText(path);
            Assert.Contains("""Groups":[{"Name":"Work","Gateway":"n1","Enabled":false},{"Name":"Other","Gateway":"n2"}]""", raw);
            Assert.Contains("""AppGroups":[{"Name":"Video","Gateway":"n3","Apps":["org.video"],"Enabled":false},{"Name":"Chat","Gateway":"","Apps":["org.chat"]}]""", raw);
            Assert.DoesNotContain("IsEnabled", raw);

            using var reloaded = new RoutingSettings(path); // a fresh process reads the flags back
            Assert.Equal(r.ExitGroups, reloaded.ExitGroups);
            Assert.Equal([false, null], reloaded.AppGroups.Select(g => g.Enabled));

            // A hand edit spelling "Enabled":true loads as on and is rewritten without the field.
            File.WriteAllText(path, """{"LocalSubnets":[],"ExitNodes":{"Groups":[{"Name":"G","Gateway":"n1","Enabled":true}],"Rules":[],"AppGroups":[{"Name":"A","Gateway":"","Apps":["x"],"Enabled":true}]},"AllowedApps":["x"]}""");
            using var edited = new RoutingSettings(path);
            Assert.Null(Assert.Single(edited.ExitGroups).Enabled);
            Assert.Null(Assert.Single(edited.AppGroups).Enabled);
            edited.SetLocalSubnets([]);
            Assert.DoesNotContain("Enabled", File.ReadAllText(path));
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
    public void Disabled_Domain_Groups_And_The_Domain_Section_Switch_Shape_The_Applied_Policy()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(true, "gw-default", [Rule("example\\.ru$", "n1", "Work"), Rule("example\\.", "n2", "Other")], [Group("Work", "n1"), Group("Other", "n2")]));
            Assert.Equal(["n1", "n2", "gw-default"], r.Policy.Candidates(["example.ru"]));
            Assert.True(r.Policy.WantsObservation);

            var changed = 0;
            r.Policy.Changed += () => Interlocked.Increment(ref changed);

            // A disabled group's rules never match: its domains fall to the next matching rule, then the unmatched target.
            Assert.Null(r.MergeExitBlock(false, null, null, [Group("Work", "n1", false), Group("Other", "n2")]));
            Assert.Equal(1, r.Policy.RuleCount);
            Assert.Equal(["n2", "gw-default"], r.Policy.Candidates(["example.ru"]));
            Assert.Equal("n2", r.Policy.FirstRuleMatch(["example.ru"]));
            Assert.Equal(1, changed); // applied live through Policy.Changed
            Assert.Equal(2, r.ExitRules.Count); // the rules stay stored

            // Every group off: no rule applies, and the rules no longer ask for observation.
            Assert.Null(r.MergeExitBlock(false, null, null, [Group("Work", "n1", false), Group("Other", "n2", false)]));
            Assert.Equal(0, r.Policy.RuleCount);
            Assert.False(r.Policy.WantsObservation);
            Assert.Equal("gw-default", r.Policy.Default);

            // Groups back on, the Domain rules section off: no rule at all, Default kept, observation only from ObserveDns.
            Assert.Null(r.MergeExitBlock(false, null, null, [Group("Work", "n1"), Group("Other", "n2")]));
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

            // Editing rules while the section is off keeps them out of the policy; switching on restores them live.
            Assert.Null(r.AddExitRule("n3", "other\\.net$", "Other"));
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
    [InlineData(true, true, true, "Video,Direct", "org.video")]   // everything on: both groups active
    [InlineData(true, false, true, "Direct", "")]                 // the tunnel group off: only the "this device" group
    [InlineData(true, true, false, "Video", "org.video")]         // the "this device" group off
    [InlineData(true, false, false, "", "")]                      // every group off
    [InlineData(false, true, true, "", "")]                       // the App rules section off: none, whatever the groups
    [InlineData(false, false, false, "", "")]
    public void Active_App_Groups_Follow_The_Section_And_Group_Switches(bool section, bool video, bool direct, string activeNames, string activeTunnel)
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.MergeExitBlock(false, null, null, null,
                [new AppGroup("Video", "n1", ["org.video"], video), new AppGroup("Direct", "local", ["org.maps"], direct)]));
            Assert.Null(r.SetAppRulesEnabled(section));

            Assert.Equal(activeNames, string.Join(",", r.ActiveAppGroups.Select(g => g.Name)));
            Assert.Equal(activeTunnel, string.Join(",", r.ActiveTunnelApps));

            // The stored views stay whole (the API and the UI edit them) — off never drops an app.
            Assert.Equal(["Video", "Direct"], r.AppGroups.Select(g => g.Name));
            Assert.Equal(["org.video"], r.TunnelApps);
            Assert.Equal(["org.maps"], r.LocalApps);
            Assert.Equal(["org.video"], r.AllowedApps); // the stored tunnel apps: the Android legacy landing must not re-migrate an all-off profile

            // The top-level AllowedApps FILE mirror carries the ACTIVE tunnel apps: an older build honours the off states for apps.
            var raw = File.ReadAllText(path);
            if (activeTunnel.Length > 0)
            {
                Assert.Contains($"\"AllowedApps\":[\"{activeTunnel}\"]", raw);
            }
            else
            {
                Assert.DoesNotContain("AllowedApps", raw);
            }

            using var reloaded = new RoutingSettings(path); // ExitNodes.AppGroups is present, so a missing mirror never re-migrates
            Assert.Equal(["Video", "Direct"], reloaded.AppGroups.Select(g => g.Name));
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
            Assert.Null(r.MergeExitBlock(false, null, [Rule("a\\.", "n1", "G")], [Group("G", "n1")], appRulesEnabled: false, domainRulesEnabled: false));
            Assert.False(r.AppRulesEnabled);
            Assert.False(r.DomainRulesEnabled);
            Assert.Equal(0, r.Policy.RuleCount); // applied in the same write

            Assert.Null(r.MergeExitBlock(false, null, null, null)); // absent (null) keeps both
            Assert.False(r.AppRulesEnabled);
            Assert.False(r.DomainRulesEnabled);

            // A rejected write (unknown group) changes nothing — not even the flags it carried.
            Assert.NotNull(r.MergeExitBlock(false, null, [Rule("b\\.", "n1", "Nope")], null, appRulesEnabled: true, domainRulesEnabled: true));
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
    public void The_Static_Rewrite_Paths_Keep_The_Switches()
    {
        var routing = TempPath();
        var profiles = TempPath("profiles");
        try
        {
            const string block = """ExitNodes":{"Groups":[{"Name":"G","Gateway":"n1","Enabled":false}],"Rules":[],"AppGroups":[{"Name":"A","Gateway":"n1","Apps":["com.a"],"Enabled":false}]}""";
            File.WriteAllText(routing, $$"""{"LocalSubnets":["10.1.0.0/16"],"{{block}},"AppRulesEnabled":false,"DomainRulesEnabled":false}""");

            RoutingSettings.Save(routing, ["10.2.0.0/16"]); // the first-start seed path rewrites the whole file…
            var raw = File.ReadAllText(routing);
            Assert.Contains(block, raw);                          // …keeping the group flags…
            Assert.Contains("\"AppRulesEnabled\":false", raw);    // …and the section flags
            Assert.Contains("\"DomainRulesEnabled\":false", raw);
            Assert.DoesNotContain("AllowedApps", raw);            // the only app group is off: no active tunnel app to mirror

            File.WriteAllText(profiles, """{"Profiles":[{"Id":"p1","Name":"a","DohProvider":"google"}],"Active":"p1"}""");
            RoutingSettings.SeedFromLegacyProfiles(profiles, routing);
            raw = File.ReadAllText(routing);
            Assert.Contains("\"DohProvider\":\"google\"", raw);
            Assert.Contains(block, raw);
            Assert.Contains("\"AppRulesEnabled\":false", raw);
            Assert.Contains("\"DomainRulesEnabled\":false", raw);
        }
        finally
        {
            foreach (var f in new[] { routing, profiles })
            {
                if (File.Exists(f))
                {
                    File.Delete(f);
                }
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
            Assert.Null(r.MergeExitBlock(false, null, [Rule("a\\.", "n1", "G")], [Group("G", "n1")], [new AppGroup("A", "n1", ["com.a"])]));
            Assert.Equal(1, r.Policy.RuleCount);

            await HandEditAsync(path, """{"LocalSubnets":[],"ExitNodes":{"Groups":[{"Name":"G","Gateway":"n1"}],"Rules":[{"Id":"1","Pattern":"a\\.","Gateway":"n1","Group":"G"}],"AppGroups":[{"Name":"A","Gateway":"n1","Apps":["com.a"]}]},"AppRulesEnabled":false,"DomainRulesEnabled":false}""",
                () => !r.DomainRulesEnabled && !r.AppRulesEnabled);
            Assert.Equal(0, r.Policy.RuleCount);
            Assert.Empty(r.ActiveAppGroups);

            await HandEditAsync(path, """{"LocalSubnets":[],"ExitNodes":{"Groups":[{"Name":"G","Gateway":"n1","Enabled":false}],"Rules":[{"Id":"1","Pattern":"a\\.","Gateway":"n1","Group":"G"}],"AppGroups":[{"Name":"A","Gateway":"n1","Apps":["com.a"],"Enabled":false}]}}""",
                () => r.DomainRulesEnabled && r.AppRulesEnabled);
            Assert.False(Assert.Single(r.ExitGroups).IsEnabled);
            Assert.Equal(0, r.Policy.RuleCount); // the group is off now
            Assert.Empty(r.ActiveAppGroups);
            Assert.Single(r.AppGroups);

            await HandEditAsync(path, """{"LocalSubnets":[],"ExitNodes":{"Groups":[{"Name":"G","Gateway":"n1"}],"Rules":[{"Id":"1","Pattern":"a\\.","Gateway":"n1","Group":"G"}],"AppGroups":[{"Name":"A","Gateway":"n1","Apps":["com.a"]}]}}""",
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
