using System.Net;
using System.Text.RegularExpressions;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The compiled exit-node routing policy + the per-session IP→domain map (plan exit-node-domain-rules):
/// candidate ordering is what PickExitPeer walks, so these tests pin its exact semantics — file order wins across an
/// IP's several names, deduped, default last, empty = no opinion.</summary>
public class ExitRoutingPolicyTests
{
    private static readonly ExitNodeRule Ru = new("r1", "example\\.ru$", "gw-ru");
    private static readonly ExitNodeRule Mail = new("r2", "^mail\\.", "gw-mail");

    [Fact]
    public void Empty_Policy_Expresses_No_Opinion()
    {
        var p = new ExitRoutingPolicy();
        Assert.Empty(p.Candidates(["example.ru"])); // no rules, no default — the legacy pick path is untouched
        Assert.Equal(0, p.RuleCount);
        Assert.Null(p.Default);
    }

    [Fact]
    public void Default_Only_Yields_The_Default_For_Anything()
    {
        var p = new ExitRoutingPolicy("gw-1");
        Assert.Equal(new[] { "gw-1" }, p.Candidates(["example.ru"]));
        Assert.Equal(new[] { "gw-1" }, p.Candidates(null)); // unmapped traffic (and the ActiveGatewayNodeId read) falls to it too
    }

    [Fact]
    public void Matching_Rules_Come_First_In_File_Order_Then_Default()
    {
        var p = new ExitRoutingPolicy("gw-default", [Ru, Mail]);
        Assert.Equal(new[] { "gw-ru", "gw-default" }, p.Candidates(["example.ru"])); // one match: that rule's gateway first, default as fallback...
        Assert.Equal(new[] { "gw-mail", "gw-default" }, p.Candidates(["mail.example.com"]));

        // One IP mapped from SEVERAL domains (shared/CDN address): every matching rule contributes, in FILE order —
        // the first is tried first at pick time. The default trails them all.
        Assert.Equal(new[] { "gw-ru", "gw-mail", "gw-default" }, p.Candidates(["example.ru", "mail.example.com"]));

        // No match: only the default remains (the fallback), never an empty list while a default is set.
        Assert.Equal(new[] { "gw-default" }, p.Candidates(["other.net"]));
    }

    [Fact]
    public void Candidates_Are_Deduped_When_Rule_And_Default_Share_A_Gateway()
    {
        var p = new ExitRoutingPolicy("gw-ru", [Ru]); // the rule and the default name the same node
        Assert.Equal(new[] { "gw-ru" }, p.Candidates(["example.ru"]));
    }

    [Fact]
    public void Patterns_Are_Case_Insensitive_And_Match_Substrings()
    {
        var p = new ExitRoutingPolicy(null, [new ExitNodeRule("r1", "EXAMPLE\\.RU$", "gw-ru")]); // uppercase pattern...
        Assert.Equal(new[] { "gw-ru" }, p.Candidates(["example.ru"])); // ...matches lowercase names (DNS has no case)

        var sub = new ExitRoutingPolicy(null, [new ExitNodeRule("r2", "\\.ru$", "gw-ru")]);
        Assert.Equal(new[] { "gw-ru" }, sub.Candidates(["a.b.example.ru"])); // unanchored patterns match anywhere in the name
    }

    [Fact]
    public void Set_Fires_Changed_Only_On_Real_Content_Change()
    {
        var p = new ExitRoutingPolicy();
        var fired = 0;
        p.Changed += () => Interlocked.Increment(ref fired);

        p.Set("gw-1", [Ru]);
        Assert.Equal(1, fired);

        // An equivalent re-save (same default + same patterns/gateways in order — even with fresh ids) is a no-op:
        p.Set("gw-1", [new ExitNodeRule("brand-new-id", "example\\.ru$", "gw-ru")]);
        Assert.Equal(1, fired); // hot reloads must not churn live plumbing over an unchanged file

        p.Set(null, []); // clearing IS a change
        Assert.Equal(2, fired);
    }

    [Fact]
    public void Set_Throws_On_A_Pattern_That_Does_Not_Compile() =>
        Assert.Throws<ArgumentException>(() => new ExitRoutingPolicy().Set(null, [new ExitNodeRule("r1", "(unclosed", "gw-1")]));

    // ---- observation wish (plan exit-node-domain-capture): the flag decouples plumbing from rule presence -------

    [Fact]
    public void WantsObservation_Follows_The_Flag_Not_Rule_Count()
    {
        var p = new ExitRoutingPolicy();
        Assert.False(p.WantsObservation); // fresh: no rules, no wish — pre-feature behavior

        p.Set(null, [], wantsObservation: true); // observe-only: zero rules but the plumbing is wanted…
        Assert.True(p.WantsObservation);
        Assert.Empty(p.Candidates(["example.ru"])); // …while routing expresses NO opinion (no default either) — byte-identical pick path

        p.Set(null, [Ru], wantsObservation: false); // a caller MAY wish off with rules present; the policy stores what it is told…
        Assert.False(p.WantsObservation);           // …(RoutingSettings derives "rules>0 OR flag", so production never does this)
        Assert.Equal(new[] { "gw-ru" }, p.Candidates(["example.ru"])); // routing semantics are untouched by the wish either way

        p.Set(null, [Ru], wantsObservation: true);  // rules + wish on — the normal rule mode
        Assert.True(p.WantsObservation);
    }

    [Fact]
    public void Flag_Only_Flip_Fires_Changed_And_Equivalent_Resets_Stay_Silent()
    {
        var p = new ExitRoutingPolicy(); // zero rules throughout: ONLY the flag moves, so any Changed is proof the fingerprint carries it
        var fired = 0;
        p.Changed += () => Interlocked.Increment(ref fired);

        p.Set(null, [], wantsObservation: true);   // off→on with identical (empty) content…
        Assert.Equal(1, fired);                     // …still fires — the engine must install its DNS plumbing hot
        p.Set(null, [], wantsObservation: true);   // equivalent re-set over unchanged content is a no-op…
        Assert.Equal(1, fired);                     // …hot reloads never churn live plumbing
        p.Set(null, [], wantsObservation: false);  // on→off fires for the teardown direction too
        Assert.Equal(2, fired);

        var withDefault = new ExitRoutingPolicy("gw-1"); // and it holds while a default is set (the common observe-only-with-fallback case)
        p.Set("gw-1", [], wantsObservation: true);
        Assert.True(p.WantsObservation);
        Assert.Equal(new[] { "gw-1" }, p.Candidates(["example.ru"])); // the default still applies to everything — observation adds no routing opinion
    }

    [Fact]
    public void Observe_Only_Policy_Changes_Nothing_About_Candidate_Selection()
    {
        // The pick path must be byte-identical with or without the observe wish: same inputs, same candidates.
        var plain = new ExitRoutingPolicy("gw-default");                       // today's zero-rule state…
        var observing = new ExitRoutingPolicy();                               // …and its observe-only twin (plan exit-node-domain-capture)
        observing.Set("gw-default", [], wantsObservation: true);

        foreach (var domains in new[] { (IReadOnlyCollection<string>?)null, ["example.ru"], ["a.b.example.ru", "mail.other.net"] })
        {
            Assert.Equal(plain.Candidates(domains), observing.Candidates(domains)); // unmapped AND mapped names alike — the wish never steers traffic
        }

        Assert.Null(observing.FirstRuleMatch(["example.ru"]));                 // no rule exists, so there is still no per-destination intent
    }

    // ---- FirstRuleMatch (plan local-exit-node): the per-destination intent decision -------------------------

    [Fact]
    public void FirstRuleMatch_Returns_The_First_Matching_Rule_In_File_Order()
    {
        var p = new ExitRoutingPolicy("gw-default", [Ru, Mail]); // Ru first in file order...
        Assert.Equal("gw-ru", p.FirstRuleMatch(["example.ru"]));                          // ...one match: its gateway...
        Assert.Equal("gw-mail", p.FirstRuleMatch(["mail.example.com"]));                  // ...a different name matches the other rule...
        Assert.Equal("gw-ru", p.FirstRuleMatch(["example.ru", "mail.example.com"]));      // ...and across one IP's several names, FILE order wins — same precedence PickExitPeer applies

        var local = new ExitRoutingPolicy(Gateway.Local, [new ExitNodeRule("r3", "^mail\\.", Gateway.Local)]);
        Assert.Equal(Gateway.Local, local.FirstRuleMatch(["mail.example.com"])); // the sentinel is just another gateway value here
    }

    [Fact]
    public void FirstRuleMatch_Never_Appends_The_Default_And_Is_Null_Without_A_Match()
    {
        var p = new ExitRoutingPolicy("gw-default", [Ru]);
        Assert.Null(p.FirstRuleMatch(["other.net"]));  // no rule matches → NO OPINION (the mode default applies), never the fallback...
        Assert.Null(p.FirstRuleMatch(null));           // ...and unmapped traffic has nothing to match at all

        var bare = new ExitRoutingPolicy("gw-default"); // rules-less policy: a default alone is not a per-destination intent
        Assert.Null(bare.FirstRuleMatch(["example.ru"]));
    }

    // ---- MatchingRuleGateways (plan rules-override-gateway-pick): what outranks the Connection-page selection -------

    [Fact]
    public void MatchingRuleGateways_Lists_Every_Match_In_File_Order_Deduped()
    {
        var p = new ExitRoutingPolicy("gw-default", [Ru, Mail, new ExitNodeRule("r3", "example", "gw-ru")]);
        Assert.Equal(new[] { "gw-ru" }, p.MatchingRuleGateways(["example.ru"]));                             // r1 + r3 share a gateway — listed once
        Assert.Equal(new[] { "gw-ru", "gw-mail" }, p.MatchingRuleGateways(["mail.example.com", "example.ru"])); // file order, not domain order

        var local = new ExitRoutingPolicy("gw-default", [new ExitNodeRule("r4", "\\.ru$", Gateway.Local), Mail]);
        Assert.Equal(new[] { Gateway.Local }, local.MatchingRuleGateways(["example.ru"])); // the sentinel is kept — the mesh skips it as never-advertised
    }

    [Fact]
    public void MatchingRuleGateways_Never_Appends_The_Default()
    {
        var p = new ExitRoutingPolicy("gw-default", [Ru]);
        Assert.Empty(p.MatchingRuleGateways(["other.net"])); // no match → no opinion: the selection, then the default, decide
        Assert.Empty(p.MatchingRuleGateways(null));          // unmapped traffic
        Assert.Empty(p.MatchingRuleGateways([]));
        Assert.Empty(new ExitRoutingPolicy("gw-default").MatchingRuleGateways(["example.ru"])); // a bare default is not a rule
        Assert.Empty(new ExitRoutingPolicy().MatchingRuleGateways(["example.ru"]));             // empty policy (master switch off)
    }
}

/// <summary>The per-session IP→domain observation map: TTL-clamped entries, one IP mapped from several live names,
/// lazy expiry on read + the periodic sweep. The TUN hot path calls DomainsFor() per packet.</summary>
public class IpDomainMapTests
{
    private static readonly IPAddress One = IPAddress.Parse("93.184.216.34");

    [Fact]
    public void Record_Makes_The_Name_Visible_For_Every_Answered_Ip()
    {
        using var m = new IpDomainMap();
        m.Record("example.ru", [One, IPAddress.Parse("93.184.216.35")], 60);

        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One));
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(IPAddress.Parse("93.184.216.35")));
        Assert.Empty(m.DomainsFor(IPAddress.Parse("1.1.1.1"))); // never observed — unmapped traffic
    }

    [Fact]
    public void Names_Are_Normalized_Trailing_Dot_And_Case()
    {
        using var m = new IpDomainMap();
        m.Record("EXAMPLE.RU.", [One], 60);
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One)); // the same entry, not a second one

        m.Record("", [One], 60); // an empty name is dropped outright
        Assert.Single(m.DomainsFor(One));
    }

    [Fact]
    public void One_Ip_Carries_Several_Live_Names()
    {
        using var m = new IpDomainMap();
        m.Record("cdn.example.com", [One], 60);
        m.Record("static.example.net", [One], 120);

        Assert.Equal(2, m.DomainsFor(One).Count); // shared/CDN address — both names steer it (policy orders them)
    }

    [Fact]
    public void Re_Recording_A_Name_Refreshes_Its_Expiry()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 60); // a one-second floor so the test can age entries out fast
        m.Record("example.ru", [One], 3600); // clamped to the cap...

        Thread.Sleep(1_200);                 // ...but past the effective TTL? No — capped at 60 s, still live:
        Assert.Single(m.DomainsFor(One));

        m.Record("example.ru", [One], 3600); // a re-resolve refreshes it (the resolver keeps answering)
        Thread.Sleep(1_200);
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One)); // one entry, not two — refreshed in place
    }

    [Fact]
    public void Expired_Names_Stop_Matching_And_Sweep_Drops_Empty_Ips()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2); // tiny TTLs — the test ages entries out in ~3 s
        m.Record("example.ru", [One], 60); // clamped to 2 s

        Assert.Single(m.DomainsFor(One));
        Thread.Sleep(2_500);

        Assert.Empty(m.DomainsFor(One)); // lazily expired on read — no sweeper needed for correctness
        m.Sweep();                       // the periodic pass drops the now-empty IP outright...
        Assert.Empty(m.DomainsFor(One)); // ...and a fresh record starts clean again:
        m.Record("example.ru", [One], 60);
        Assert.Single(m.DomainsFor(One));
    }

    [Fact]
    public void Ttls_Below_The_Floor_Are_Clamped_Up()
    {
        using var m = new IpDomainMap(minTtlSeconds: 5, maxTtlSeconds: 60);
        m.Record("example.ru", [One], 1); // a 1 s answer would churn the map — clamped to the floor

        Thread.Sleep(2_500);              // well past the raw TTL...
        Assert.Single(m.DomainsFor(One)); // ...but inside the floored one: still live at ~2.5 s < 5 s
    }

    [Fact]
    public void Recent_Keeps_Newest_First_And_Caps_At_Limit()
    {
        using var m = new IpDomainMap();
        for (var i = 0; i < IpDomainMap.RecentLimit + 5; i++) // overflow the ring on purpose
        {
            m.Record($"site{i}.example", [IPAddress.Parse("1.2.3." + (i % 4))], 60);
        }

        var recent = m.Recent;
        Assert.Equal(IpDomainMap.RecentLimit, recent.Count);                    // capped — a display ring, not history
        Assert.Equal($"site{IpDomainMap.RecentLimit + 4}.example", recent[0].Domain); // newest first: the last answer recorded
        Assert.Equal("1.2.3." + ((IpDomainMap.RecentLimit + 4) % 4), recent[0].FirstIp);
    }

    [Fact]
    public void LiveNameCount_Counts_Only_Live_Mappings()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 60); // a one-second floor so the test can age entries out fast
        Assert.Equal(0, m.LiveNameCount);

        m.Record("live.example", [One], 30);            // stays live for half a minute...
        m.Record("dead.example", [IPAddress.Parse("8.8.4.4")], 1); // ...this one expires almost immediately (TTL floor)

        Assert.Equal(2, m.LiveNameCount);
        Thread.Sleep(1_150);
        Assert.Equal(1, m.LiveNameCount); // the short-TTL name aged out; only what still steers traffic is counted
    }

    // ---- capture registry (plan exit-node-domain-capture): history for rule creation, never a routing input -------

    [Fact]
    public void Capture_Registry_Counts_Every_Answer_And_Tracks_First_Last_Seen()
    {
        using var m = new IpDomainMap();
        Assert.Equal(0, m.CaptureCount);
        Assert.Empty(m.CapturedDomains());

        var before = DateTime.UtcNow;
        m.Record("example.ru", [One], 60);                       // first answer…
        Thread.Sleep(20);                                        // …a measurable gap so first < last is real, not a clock artifact
        m.Record("EXAMPLE.RU.", [IPAddress.Parse("93.184.216.35")], 60); // same name (normalized), second answer…
        m.Record("other.net", [One], 60);                        // …and an unrelated one

        var snap = m.CapturedDomains();
        Assert.Equal(2, m.CaptureCount);                          // unique names — the shared IP does not double-count example.ru
        var ex = snap.Single(d => d.Domain == "example.ru");      // newest first: other.net (just recorded) leads…
        Assert.Equal("other.net", snap[0].Domain);                // …and case/trailing-dot normalization collapsed both answers into one entry
        Assert.Equal(2, ex.Count);                                // every resolver answer counts — high-frequency names stand out in the UI
        Assert.True(ex.FirstSeenUtc >= before && ex.LastSeenUtc >= ex.FirstSeenUtc, "first/last-seen must be sane UTC timestamps");

        m.Record("example.ru", [One], 60);                        // a third answer bumps only its own count…
        snap = m.CapturedDomains();                               // …and moves it to the front (LRU by last-seen)
        Assert.Equal(3, snap.Single(d => d.Domain == "example.ru").Count);
        Assert.Equal("example.ru", snap[0].Domain);
    }

    [Fact]
    public void Capture_Is_History_Not_Routing_Ttl_Expiry_Never_Removes_It()
    {
        using var m = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2); // tiny TTLs — the routing entries age out in ~3 s…
        m.Record("example.ru", [One], 60);

        Thread.Sleep(2_500);
        Assert.Empty(m.DomainsFor(One));   // …the LIVE mapping is gone (TTL expiry, exactly as before this feature)…
        Assert.Equal(1, m.CaptureCount);   // …but the capture entry survives — it is history for the user, not a steering input

        m.ClearCapture();                  // and Clear empties ONLY the round…
        Assert.Empty(m.CapturedDomains());
        Assert.Equal(0, m.CaptureCount);
    }

    [Fact]
    public void Capture_Clear_Does_Not_Touch_The_Live_Routing_Mappings()
    {
        using var m = new IpDomainMap(); // default TTLs — the live entries outlive this test by a wide margin
        m.Record("example.ru", [One], 60);

        m.ClearCapture();                 // mid-session Clear (UI/CLI) must not disturb what is steering traffic right now…
        Assert.Equal(new[] { "example.ru" }, m.DomainsFor(One));                  // …the live mapping is untouched…
        Assert.Single(m.LiveIps());                                             // …and the per-destination router's universe keeps working

        m.Record("other.net", [IPAddress.Parse("8.8.4.4")], 60);                 // a fresh round starts recording again after the clear
        var snap = m.CapturedDomains();
        var survivor = Assert.Single(snap);                                     // only post-clear names — example.ru's pre-clear history is gone by design (xUnit2013: Single asserts the count AND yields the one entry)
        Assert.Equal("other.net", survivor.Domain);
    }

    [Fact]
    public void Capture_Registry_Is_Lru_Capped_By_LastSeen()
    {
        using var m = new IpDomainMap(captureLimit: 3); // a tiny cap so the eviction is observable in one test
        m.Record("a.example", [One], 60);
        m.Record("b.example", [IPAddress.Parse("9.9.9.9")], 60);
        m.Record("c.example", [IPAddress.Parse("149.154.160.1")], 60); // at the cap: a, b, c

        Thread.Sleep(20);
        m.Record("a.example", [One], 60);   // touch 'a' — it is now the most recently seen…
        Thread.Sleep(20);
        m.Record("d.example", [IPAddress.Parse("1.1.1.53")], 60); // …so inserting a fourth evicts 'b', the OLDEST last-seen

        var domains = m.CapturedDomains().Select(d => d.Domain).ToHashSet();
        Assert.Equal(3, m.CaptureCount);    // bounded — never grows past the cap…
        Assert.Equal(new HashSet<string>(["a.example", "c.example", "d.example"]), domains); // …and 'b' (untouched longest) is what went

        for (var i = 0; i < 50; i++)
        {
            m.Record($"chatty{i}.example", [One], 60); // a chatty resolver keeps the cap, not the memory
        }

        Assert.Equal(3, m.CaptureCount);
    }

    [Fact]
    public void Capture_Registry_Is_Thread_Safe_Under_Concurrent_Records()
    {
        using var m = new IpDomainMap();
        const int threads = 8, perThread = 250;

        // The expected outcome computed from the SAME expression the workers use — no hand-waved arithmetic:
        var hotCount = 0;
        var uniqueNames = new HashSet<string>();
        for (var t = 0; t < threads; t++)
        {
            for (var i = 0; i < perThread; i++) // a shared hot name + one private per thread: the dedup must hold under contention
            {
                if (i % 7 == 0)
                {
                    hotCount++;
                }
                else
                {
                    uniqueNames.Add($"t{t}-{i}.example");
                }
            }
        }

        Parallel.For(0, threads, t =>
        {
            for (var i = 0; i < perThread; i++)
            {
                m.Record(i % 7 == 0 ? "hot.example" : $"t{t}-{i}.example", [One], 60);
            }
        });

        var snap = m.CapturedDomains();
        Assert.Equal(uniqueNames.Count + 1, snap.Count); // every unique name exactly once…
        Assert.Equal(hotCount, snap.Single(d => d.Domain == "hot.example").Count); // …and the shared one's count is exact — no lost updates under contention
    }
}

/// <summary>The ONE rule-pattern generator for captured domains (plan exit-node-domain-capture): UI, file and rules all call it,
/// so its match semantics are pinned here — a domain + any subdomain, never a parent or sibling.</summary>
public class DomainRulePatternsTests
{
    private static bool Matches(string pattern, string name) =>
        new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).IsMatch(name); // exactly how ExitRoutingPolicy compiles rules

    [Fact]
    public void Pattern_Matches_The_Domain_Itself()
    {
        var p = DomainRulePatterns.For("example.ru");
        Assert.True(Matches(p, "example.ru"));
        Assert.True(Matches(p, "EXAMPLE.RU")); // DNS has no case — the policy compiles IgnoreCase either way
    }

    [Fact]
    public void Pattern_Matches_Subdomains_At_Any_Depth()
    {
        var p = DomainRulePatterns.For("example.ru");
        Assert.True(Matches(p, "cdn.example.ru"));      // one level down…
        Assert.True(Matches(p, "a.b.cdn.example.ru"));  // …and arbitrarily deep — a CDN's subdomain zoo is the whole point of capture
    }

    [Fact]
    public void Pattern_Never_Matches_A_Parent_Or_Sibling()
    {
        var p = DomainRulePatterns.For("example.ru");
        Assert.False(Matches(p, "ru"));                  // a parent…
        Assert.False(Matches(p, "notexample.ru"));       // …or a sibling that merely ends in the same characters — the classic unanchored-regex footgun

        var x = DomainRulePatterns.For("x.com");         // the shortest realistic case: 'x' must not catch 'notx.com'
        Assert.False(Matches(x, "notx.com"));
        Assert.True(Matches(x, "sub.x.com"));            // while its real subdomains still match
    }

    [Fact]
    public void Pattern_Input_Is_Normalized_Like_Every_Observed_Name()
    {
        Assert.Equal(DomainRulePatterns.For("example.ru"), DomainRulePatterns.For("EXAMPLE.RU.")); // trailing dot + case: same name, one pattern — UI/file/rules can never disagree
        Assert.Equal("(?:^|\\.)a\\.b\\.c$", DomainRulePatterns.For("A.B.C"));                      // dots are escaped — a captured name is data, not regex
    }
}
