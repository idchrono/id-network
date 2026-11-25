using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Client.Tunnel;
using IdNet.Client.Web;
using IdNet.Client.Web.Api;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan captured-domains-grouping: the registrable-domain key every captured name is grouped under. One family
/// checkbox becomes ONE rule for that key's whole subdomain tree, so the key must be eTLD+1 from the real Public Suffix
/// List — never a bare public suffix like <c>co.uk</c> — and a broken list must degrade, never throw.</summary>
public class PublicSuffixListTests
{
    [Fact]
    public void Embedded_Snapshot_Loads()
    {
        var psl = PublicSuffixList.FromResource(typeof(PublicSuffixList).Assembly, PublicSuffixList.ResourceName);
        Assert.False(psl.IsFallback); // the resource ships inside the binary — fallback here means the csproj wiring broke
    }

    [Theory]
    [InlineData("mail.google.com", "google.com")]
    [InlineData("www.google.com", "google.com")]
    [InlineData("a.b.c.google.com", "google.com")]
    [InlineData("google.com", "google.com")]            // apex stays apex
    [InlineData("a.b.co.uk", "b.co.uk")]                 // multi-part TLD: one label above co.uk…
    [InlineData("bbc.co.uk", "bbc.co.uk")]
    [InlineData("mail.bbc.co.uk", "bbc.co.uk")]          // …never the suffix itself (the TLD-wide rule this feature must not produce)
    [InlineData("api.example.co.uk", "example.co.uk")]
    [InlineData("localhost", "localhost")]               // a single label groups under itself
    [InlineData("co.uk", "co.uk")]                       // a bare public suffix has nothing above it — its own group
    [InlineData("MAIL.Google.COM.", "google.com")]       // normalized like DomainRulePatterns: trailing dot, case
    public void Registrable_Domain(string name, string expected) =>
        Assert.Equal(expected, PublicSuffixList.Registrable(name));

    // Vectors from the list's own test suite (publicsuffix.org tests/test_psl.txt); where it expects null (the input IS a
    // public suffix) this API returns the name itself, by design.
    [Theory]
    [InlineData("com", "com")]
    [InlineData("example.com", "example.com")]
    [InlineData("b.example.com", "example.com")]
    [InlineData("a.b.example.com", "example.com")]
    [InlineData("uk.com", "uk.com")]                     // listed suffix (private section)
    [InlineData("example.uk.com", "example.uk.com")]
    [InlineData("b.example.uk.com", "example.uk.com")]
    [InlineData("example.example", "example.example")]   // unlisted TLD: the implicit "*" rule
    [InlineData("b.example.example", "example.example")]
    [InlineData("ide.kyoto.jp", "ide.kyoto.jp")]         // exact multi-label suffix
    [InlineData("b.ide.kyoto.jp", "b.ide.kyoto.jp")]
    [InlineData("a.b.ide.kyoto.jp", "b.ide.kyoto.jp")]
    [InlineData("c.kobe.jp", "c.kobe.jp")]               // wildcard *.kobe.jp: c.kobe.jp is itself a suffix
    [InlineData("b.c.kobe.jp", "b.c.kobe.jp")]
    [InlineData("a.b.c.kobe.jp", "b.c.kobe.jp")]
    [InlineData("city.kobe.jp", "city.kobe.jp")]         // exception !city.kobe.jp: registrable after all
    [InlineData("www.city.kobe.jp", "city.kobe.jp")]
    [InlineData("test.ck", "test.ck")]                   // wildcard *.ck
    [InlineData("b.test.ck", "b.test.ck")]
    [InlineData("a.b.test.ck", "b.test.ck")]
    [InlineData("www.ck", "www.ck")]                     // exception !www.ck
    [InlineData("www.www.ck", "www.ck")]
    [InlineData("xn--85x722f.xn--55qx5d.cn", "xn--85x722f.xn--55qx5d.cn")] // IDN suffix 公司.cn matched in its punycode form (names arrive off the wire that way)
    [InlineData("www.xn--85x722f.xn--55qx5d.cn", "xn--85x722f.xn--55qx5d.cn")]
    public void Registrable_Follows_The_Lists_Own_Test_Vectors(string name, string expected) =>
        Assert.Equal(expected, PublicSuffixList.Registrable(name));

    [Fact]
    public void Missing_Resource_Falls_Back_To_Last_Two_Labels()
    {
        var psl = PublicSuffixList.FromResource(typeof(PublicSuffixList).Assembly, "no.such.resource");
        Assert.True(psl.IsFallback);
        Assert.Equal("google.com", psl.RegistrableDomain("mail.google.com"));
        Assert.Equal("co.uk", psl.RegistrableDomain("mail.bbc.co.uk")); // the known weakness the real list exists to avoid — degraded, not broken
        Assert.Equal("localhost", psl.RegistrableDomain("localhost"));
    }

    [Fact]
    public void Corrupt_List_Falls_Back_Without_Throwing()
    {
        var psl = PublicSuffixList.Parse(new StringReader("// only comments\n\n*\n!\n")); // nothing usable
        Assert.True(psl.IsFallback);
        Assert.Equal("co.uk", psl.RegistrableDomain("api.example.co.uk")); // last two labels — and no exception escaped Parse
    }

    [Fact]
    public void Parse_Honors_Exact_Wildcard_And_Exception_Rules()
    {
        var psl = PublicSuffixList.Parse(new StringReader("// test\nuk\nco.uk\n*.ck\n!www.ck\nfoo.bar  trailing-junk\n"));
        Assert.False(psl.IsFallback);
        Assert.Equal("bbc.co.uk", psl.RegistrableDomain("news.bbc.co.uk"));
        Assert.Equal("b.test.ck", psl.RegistrableDomain("a.b.test.ck"));
        Assert.Equal("www.ck", psl.RegistrableDomain("a.www.ck"));
        Assert.Equal("x.foo.bar", psl.RegistrableDomain("y.x.foo.bar")); // only the first token of a line is the rule
    }
}

/// <summary>Plan captured-domains-grouping: every <c>GET /api/domains</c> item carries its family key and the family rule,
/// both from the shared helpers — what the UI shows is exactly what lands in routing.json.</summary>
public class CapturedDomainsProjectionTests
{
    [Fact]
    public void Items_Carry_Domain_Group_And_Group_Pattern_From_The_Shared_Generator()
    {
        var t = new DateTime(2026, 10, 6, 12, 0, 0, DateTimeKind.Utc);
        var items = DomainsApi.Project(
        [
            new IpDomainMap.CapturedDomain("api.example.co.uk", 1, t, t.AddSeconds(3)),
            new IpDomainMap.CapturedDomain("mail.google.com", 4, t, t.AddSeconds(2)),
            new IpDomainMap.CapturedDomain("www.google.com", 2, t, t.AddSeconds(1)),
        ]).ToList();

        Assert.Equal(["api.example.co.uk", "mail.google.com", "www.google.com"], items.Select(i => i.Domain)); // server order kept
        Assert.Equal(["example.co.uk", "google.com", "google.com"], items.Select(i => i.DomainGroup));
        foreach (var i in items)
        {
            Assert.Equal(DomainRulePatterns.For(i.Domain), i.SuggestedPattern);          // today's narrow pattern, unchanged
            Assert.Equal(DomainRulePatterns.For(i.DomainGroup), i.GroupSuggestedPattern); // the family rule: same generator on the key
        }
        Assert.Equal("(?:^|\\.)google\\.com$", items[1].GroupSuggestedPattern);

        var family = new Regex(items[1].GroupSuggestedPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); // compiled like RoutePolicy's domain rows do
        foreach (var n in new[] { "mail.google.com", "www.google.com", "google.com", "new.cdn.google.com" })
        {
            Assert.Matches(family, n); // the whole tree, even names not captured yet
        }

        Assert.DoesNotMatch(family, "notgoogle.com");
    }

    [Fact]
    public void Wire_Shape_Is_CamelCase_With_Both_New_Fields()
    {
        var item = DomainsApi.Project([new IpDomainMap.CapturedDomain("mail.google.com", 1, DateTime.UtcNow, DateTime.UtcNow)]).Single();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(item, ApiResults.Json)); // the exact options the endpoint writes with
        var root = doc.RootElement;
        Assert.Equal("mail.google.com", root.GetProperty("domain").GetString());
        Assert.Equal("google.com", root.GetProperty("domainGroup").GetString());
        Assert.Equal("(?:^|\\.)google\\.com$", root.GetProperty("groupSuggestedPattern").GetString());
        Assert.Equal("(?:^|\\.)mail\\.google\\.com$", root.GetProperty("suggestedPattern").GetString());
        foreach (var f in new[] { "count", "firstSeenUtc", "lastSeenUtc" })
        {
            Assert.True(root.TryGetProperty(f, out _), f);
        }
    }
}
