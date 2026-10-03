using System.Net;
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
            m.Record($"site{i}.example", [IPAddress.Parse("1.2.3." + (i % 4))], 60);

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
}
