using System.Net;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The compiled internet-filter verdict matrix (plan internet-filter #161): mode semantics, CIDR-before-DNS,
/// the shared <c>IpDomainMap</c> view (any observed name matches), fail-closed staleness, lenient compile (a hand-edited
/// un-compilable entry is skipped, never a crash) and the fingerprint no-op that keeps hot reloads quiet over unchanged
/// content. The store roundtrip / validation / hot-reload side lives in <see cref="RoutingSettingsTests"/>.</summary>
public class InternetFilterPolicyTests
{
    private const string ExampleRegex = "(^|\\.)example\\.com$";

    private static InternetFilterPolicy Make(InternetFilterMode mode, string[]? domains = null, string[]? cidrs = null)
    {
        var p = new InternetFilterPolicy();
        p.Set(mode, domains ?? [], cidrs ?? []);
        return p;
    }

    private static IPAddress Ip(string s) => IPAddress.Parse(s);

    [Fact]
    public void Off_Allows_Everything_Even_Over_Lists()
    {
        var p = Make(InternetFilterMode.Off, [ExampleRegex], ["203.0.113.0/24"]);
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("203.0.113.10"), ["example.com"]));
        Assert.False(p.WantsObservation);
    }

    [Fact]
    public void All_Blocks_Everything_Even_An_Observed_Whitelist_Entry()
    {
        var p = Make(InternetFilterMode.All, [ExampleRegex], ["203.0.113.0/24"]);
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("203.0.113.10"), ["example.com"]));
        Assert.Equal(FilterVerdict.Block, Make(InternetFilterMode.All).VerdictFor(Ip("1.1.1.1"), null)); // no lists needed
        Assert.False(Make(InternetFilterMode.All, [ExampleRegex]).WantsObservation); // domains never consulted under `all`
    }

    [Fact]
    public void Whitelist_Allows_Only_Listed_Entries()
    {
        var p = Make(InternetFilterMode.Whitelist, [ExampleRegex], ["203.0.113.0/24"]);
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("203.0.113.10"), null)); // CIDR hit needs no DNS
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("8.8.8.8"), ["example.com"])); // domain hit
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("8.8.8.8"), ["cdn.example.com"])); // suffix form
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("8.8.8.8"), null)); // unmapped → fail-closed while the mapping is stale
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("8.8.8.8"), ["notexample.com"]));
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("198.51.100.9"), null));

        var empty = Make(InternetFilterMode.Whitelist); // an empty whitelist blocks every internet destination
        Assert.Equal(FilterVerdict.Block, empty.VerdictFor(Ip("1.1.1.1"), ["example.com"]));
    }

    [Fact]
    public void Blacklist_Blocks_Only_Listed_Entries()
    {
        var p = Make(InternetFilterMode.Blacklist, [ExampleRegex], ["203.0.113.0/24"]);
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("203.0.113.10"), null));
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("8.8.8.8"), ["sub.example.com"]));
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("8.8.8.8"), null));
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("198.51.100.9"), ["other.net"]));
        Assert.True(p.WantsObservation); // non-empty domain list under a mode that consults it
    }

    [Fact]
    public void Cidr_Matching_Needs_No_Dns_At_All()
    {
        var p = Make(InternetFilterMode.Blacklist, null, ["203.0.113.128/25"]);
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("203.0.113.200"), null)); // inside the /25
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("203.0.113.100"), null)); // outside it
        Assert.False(p.WantsObservation); // CIDR-only never asks for observation
    }

    [Fact]
    public void One_Ip_Mapped_From_Several_Names_Is_Listed_When_Any_Name_Matches()
    {
        var p = Make(InternetFilterMode.Whitelist, [ExampleRegex]);
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("8.8.8.8"), ["other.net", "example.com"]));
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("8.8.8.8"), ["other.net"]));
    }

    [Fact]
    public void Regex_Is_Case_Insensitive_And_Cidrs_Land_Canonical()
    {
        var p = Make(InternetFilterMode.Whitelist, [ExampleRegex], ["203.0.113.7/24"]);
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("8.8.8.8"), ["EXAMPLE.COM"]));
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("203.0.113.10"), null)); // the entry's host bits mask off — /24 covers it
        Assert.Equal(FilterVerdict.Block, p.VerdictFor(Ip("203.0.114.10"), null));
    }

    [Fact]
    public void Edge_Prefixes_Zero_And_ThirtyTwo()
    {
        Assert.Equal(FilterVerdict.Allow, Make(InternetFilterMode.Whitelist, null, ["0.0.0.0/0"]).VerdictFor(Ip("1.2.3.4"), null));
        var h32 = Make(InternetFilterMode.Blacklist, null, ["10.0.0.5/32"]);
        Assert.Equal(FilterVerdict.Block, h32.VerdictFor(Ip("10.0.0.5"), null));
        Assert.Equal(FilterVerdict.Allow, h32.VerdictFor(Ip("10.0.0.6"), null));
    }

    [Fact]
    public void Uncompilable_Hand_Edited_Entries_Are_Skipped_Not_Thrown()
    {
        var p = new InternetFilterPolicy();
        p.Set(InternetFilterMode.Whitelist, ["(", "a\\."], ["bogus", "10.0.0.0/8"]); // writes validate — only a hand edit lands here
        Assert.Equal(1, p.DomainCount); // the un-compilable regex skipped
        Assert.Equal(1, p.CidrCount); // the un-parseable CIDR skipped
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("10.1.1.1"), null));
        Assert.Equal(FilterVerdict.Allow, p.VerdictFor(Ip("8.8.8.8"), ["xa.y"])); // the good regex survives
    }

    [Fact]
    public void Equivalent_Resets_Are_No_Ops_And_Changes_Fire()
    {
        var p = new InternetFilterPolicy();
        var fired = 0;
        p.Changed += () => Interlocked.Increment(ref fired);

        p.Set(InternetFilterMode.Whitelist, [ExampleRegex], ["203.0.113.0/24"]);
        Assert.Equal(1, fired);
        p.Set(InternetFilterMode.Whitelist, [ExampleRegex], ["203.0.113.0/24"]); // equivalent re-set — no swap, no event
        Assert.Equal(1, fired);
        p.Set(InternetFilterMode.Blacklist, [ExampleRegex], ["203.0.113.0/24"]); // mode flipped
        Assert.Equal(2, fired);
        p.Set(InternetFilterMode.Blacklist, ["b\\."], ["203.0.113.0/24"]); // entry replaced
        Assert.Equal(3, fired);
    }

    [Fact]
    public void Current_View_Mirrors_What_Was_Set()
    {
        var p = Make(InternetFilterMode.Blacklist, [ExampleRegex], ["10.0.0.0/8"]);
        Assert.Equal(InternetFilterMode.Blacklist, p.Current.Mode);
        Assert.Equal([ExampleRegex], p.Current.Domains);
        Assert.Equal(["10.0.0.0/8"], p.Current.Cidrs);
        Assert.True(p.Current.WantsObservation);
    }
}
