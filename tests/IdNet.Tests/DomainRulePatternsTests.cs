using System.Text.RegularExpressions;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>The ONE rule-pattern generator for captured domains (plan exit-node-domain-capture; ported out of
/// ExitRoutingTests by plan one-routing-table #283): UI, file and rules all call it, so its match semantics are
/// pinned here — a domain + any subdomain, never a parent or sibling.</summary>
public class DomainRulePatternsTests
{
    private static bool Matches(string pattern, string name) =>
        new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).IsMatch(name); // exactly how RoutePolicy compiles a domain row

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
