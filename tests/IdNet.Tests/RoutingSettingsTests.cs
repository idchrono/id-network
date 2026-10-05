using IdNet.Client.App;
using IdNet.Client.Storage;
using Xunit;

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
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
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
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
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
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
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
        finally { File.Delete(profiles); if (File.Exists(routing)) File.Delete(routing); }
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
            Assert.Equal(new[] { "gw-bbbb", "gw-cccc" }, reloaded.ExitRules.Select(x => x.Gateway));
            Assert.All(reloaded.ExitRules, x => Assert.False(string.IsNullOrEmpty(x.Id))); // ids were minted for the id-less rows

            var raw = File.ReadAllText(path);
            Assert.Contains("\"LocalSubnets\":[\"192.168.1.0/24\"]", raw); // subnets survive a policy save (read-modify-write)
            Assert.Contains("\"ExitNodes\"", raw);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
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
        finally { if (File.Exists(path)) File.Delete(path); }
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
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void AddRemove_ExitRules_Manage_Order_And_Minted_Ids()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.AddExitRule("gw-1", "one\\."));
            var secondErr = r.AddExitRule("gw-2", "two\\.");
            Assert.Null(secondErr);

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
        finally { if (File.Exists(path)) File.Delete(path); }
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
        finally { if (File.Exists(path)) File.Delete(path); }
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

            // An external writer (the CLI, a hand edit) rewrites the file — atomic tmp+move like any editor.
            File.WriteAllText(path + ".tmp", """{"LocalSubnets":["192.168.1.0/24"],"ExitNodes":{"Default":"gw-2","Rules":[{"Id":"r1","Pattern":"example\\\\.ru$","Gateway":"gw-3"}]}}""");
            File.Move(path + ".tmp", path, overwrite: true);

            var deadline = DateTime.UtcNow.AddSeconds(5); // watcher debounce is 150 ms — allow slow CI filesystems
            while (r.DefaultExitNodeId != "gw-2" && r.Policy.RuleCount == 0 && DateTime.UtcNow < deadline) await Task.Delay(50);

            Assert.Equal("gw-2", r.DefaultExitNodeId); // the live store picked up the external edit...
            Assert.Single(r.ExitRules);                 // ...without a reconnect or re-read by anyone else
            Assert.True(changed >= 1, "the shared policy must fire Changed on an external edit");

            // A corrupt rewrite keeps the last good state (a partial write in flight).
            File.WriteAllText(path, "{ not json at all");
            await Task.Delay(700);
            Assert.Equal("gw-2", r.DefaultExitNodeId);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Static_Save_Preserves_An_Existing_ExitBlock()
    {
        var path = TempPath();
        try
        {
            using (var r = new RoutingSettings(path)) Assert.Null(r.SetExitNodes("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "x\\.", "gw-2")]));

            // The first-start migration's writer must not wipe a configured policy.
            RoutingSettings.Save(path, ["10.0.0.0/8"]);

            using var reloaded = new RoutingSettings(path);
            Assert.Equal(new[] { "10.0.0.0/8" }, reloaded.LocalSubnets);
            Assert.Equal("gw-1", reloaded.DefaultExitNodeId); // the policy survived a subnets-only static save
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Master_Switch_Toggles_The_Policy_Without_Losing_Stored_Settings()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.True(r.ExitRoutingEnabled); // a missing key reads as ON — pre-toggle files keep working

            Assert.Null(r.SetExitNodes("gw-1", [new IdNet.Client.Tunnel.ExitNodeRule("", "example\\.ru$", "gw-2")]));
            Assert.Equal(1, r.Policy.RuleCount); // on: the policy is live...
            Assert.Contains("gw-2", r.Policy.Candidates(["example.ru"]));

            var changed = 0;
            r.Policy.Changed += () => Interlocked.Increment(ref changed);

            Assert.Null(r.SetExitRoutingEnabled(false)); // off: stored but IGNORED — no opinion at all, so the pick path and DNS observation both fall back
            Assert.Equal(0, r.Policy.RuleCount);
            Assert.Empty(r.Policy.Candidates(["example.ru"]));
            Assert.Single(r.ExitRules);                  // ...but the settings themselves are kept for re-enable...
            Assert.Equal("gw-1", r.DefaultExitNodeId);   // ...and a fresh process sees the same off state:
            using (var reloaded = new RoutingSettings(path)) { Assert.False(reloaded.ExitRoutingEnabled); Assert.Empty(reloaded.Policy.Candidates(["example.ru"])); }
            Assert.Contains("\"ExitRulesEnabled\":false", File.ReadAllText(path));

            // Editing rules while disabled must not activate the feature (the switch is the only way in)...
            Assert.Null(r.AddExitRule("gw-3", "other\\."));
            Assert.Equal(0, r.Policy.RuleCount);

            // ...and re-enabling restores exactly what was stored — with a Changed for the live session to react to.
            Assert.True(changed >= 1, "disabling must fire Changed so the engine tears down DNS observation");
            var before = changed;
            Assert.Null(r.SetExitRoutingEnabled(true));
            Assert.Equal(2, r.ExitRules.Count);
            Assert.Contains("gw-3", r.Policy.Candidates(["other.net"]));
            Assert.True(changed > before, "re-enabling must fire Changed so the engine re-applies its DNS plumbing");

            using var final = new RoutingSettings(path); // and it survives a restart in the on state
            Assert.True(final.ExitRoutingEnabled);
            Assert.Equal(2, final.Policy.RuleCount);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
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
        finally { if (File.Exists(path)) File.Delete(path); }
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
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Master_Disable_Suppresses_Observe_Even_With_Rules_And_Flags()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.SetExitNodes(null, [new IdNet.Client.Tunnel.ExitNodeRule("", "example\\.ru$", "gw-1")])); // a rule…
            Assert.Null(r.SetObserveDns(true)); // …and the flag: observation is on either way

            Assert.Null(r.SetExitRoutingEnabled(false)); // off: NOTHING observes, even with rules + flag set — existing semantics preserved
            Assert.False(r.Policy.WantsObservation);
            Assert.Empty(r.Policy.Candidates(["example.ru"]));

            Assert.Null(r.SetExitRoutingEnabled(true)); // re-enabling restores observation per the stored state (rules OR flag)
            Assert.True(r.Policy.WantsObservation);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void AddExitRules_Bulk_Validates_Skips_Already_Covered_And_Is_Idempotent()
    {
        var path = TempPath();
        try
        {
            using var r = new RoutingSettings(path);
            Assert.Null(r.AddExitRule("gw-0", "existing\\.example")); // one pre-existing rule

            var res = r.AddExitRules("gw-1", ["a.example", "b.example", "c.example"]);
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
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
