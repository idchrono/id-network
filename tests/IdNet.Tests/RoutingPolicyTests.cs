using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Exit-routing policy unit tests: domain/zone suffix semantics, first-match priority, default fallback,
/// and the save-time validation that must fail loud before a bad policy can misroute traffic.</summary>
public class RoutingPolicyTests
{
    [Theory]
    [InlineData(RoutingRule.KindZone, "ru", "ru", true)]
    [InlineData(RoutingRule.KindZone, "ru", "yandex.ru", true)]
    [InlineData(RoutingRule.KindZone, "ru", "a.b.ru", true)]
    [InlineData(RoutingRule.KindZone, "ru", "yandex.ru2", false)]
    [InlineData(RoutingRule.KindZone, "ru", "notru", false)]
    [InlineData(RoutingRule.KindZone, "ru", "ru.example.com", false)] // "ru" must be a whole label suffix, not a substring
    [InlineData(RoutingRule.KindZone, "co.uk", "bbc.co.uk", true)]
    [InlineData(RoutingRule.KindZone, "co.uk", "uk", false)]
    [InlineData(RoutingRule.KindDomain, "mail.example.com", "mail.example.com", true)]
    [InlineData(RoutingRule.KindDomain, "mail.example.com", "x.mail.example.com", true)]
    [InlineData(RoutingRule.KindDomain, "mail.example.com", "example.com", false)]
    [InlineData(RoutingRule.KindDomain, "mail.example.com", "mail.example.com.evil.io", false)]
    public void Rule_Matching_Uses_Domain_Suffix_Semantics(string kind, string match, string domain, bool expected)
    {
        var policy = new RoutingPolicy { Rules = [new RoutingRule { Kind = kind, Match = match, Exit = "exit-1" }] };
        Assert.Equal(expected, policy.RuleMatch(domain) is not null);
    }

    [Theory]
    [InlineData("YANDEX.RU", "ru")]
    [InlineData("yandex.ru.", "ru")]
    [InlineData("Mail.Example.COM", "mail.example.com")]
    public void Matching_Is_Case_Insensitive_And_Trailing_Dot_Tolerant(string domain, string match)
    {
        var policy = new RoutingPolicy { Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = match, Exit = "exit-1" }] };
        Assert.Equal("exit-1", policy.RuleMatch(domain));
    }

    [Fact]
    public void First_Matching_Rule_Wins_List_Order_Is_Priority()
    {
        var policy = new RoutingPolicy
        {
            DefaultExit = "default-exit",
            Rules =
            [
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "exit-first" },
                new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "exit-second" },
                new RoutingRule { Kind = RoutingRule.KindDomain, Match = "yandex.ru", Exit = "exit-never" },
            ],
        };
        Assert.Equal("exit-first", policy.Match("yandex.ru"));
        Assert.Equal("default-exit", policy.Match("example.com")); // no rule hits -> the default
        Assert.Equal("default-exit", policy.Match(null));         // unknown domain -> the default, never a blackhole
        Assert.Null(policy.RuleMatch(null));                      // but no rule claims an unknown domain
        Assert.Null(policy.RuleMatch(""));
        Assert.Null(policy.RuleMatch("   "));
    }

    [Fact]
    public void Match_Falls_Back_To_Default_Exit()
    {
        var withDefault = new RoutingPolicy
        {
            DefaultExit = "gw-eu",
            Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }],
        };
        Assert.Equal("gw-ru", withDefault.Match("yandex.ru"));
        Assert.Equal("gw-eu", withDefault.Match("example.com"));

        var noDefault = new RoutingPolicy { Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }] };
        Assert.Null(noDefault.Match("example.com")); // no rule, no default -> caller uses the first advertised exit
    }

    [Fact]
    public void Validate_Accepts_Null_And_Empty_Policies()
    {
        RoutingPolicy.Validate(null); // must not throw
        RoutingPolicy.Validate(new RoutingPolicy()); // must not throw
        RoutingPolicy.Validate(new RoutingPolicy { DefaultExit = "gw-eu", Rules = [new RoutingRule { Kind = RoutingRule.KindZone, Match = "ru", Exit = "gw-ru" }] });
    }

    [Theory]
    [InlineData(null, "ru", "gw-ru", "kind must be")]
    [InlineData("carrier-pigeon", "ru", "gw-ru", "kind must be")]
    [InlineData("zone", "", "gw-ru", "not a valid domain name")]
    [InlineData("zone", "bad_host", "gw-ru", "not a valid domain name")]
    [InlineData("zone", "a..b", "gw-ru", "not a valid domain name")]
    [InlineData("zone", "ru", "My Exit", "not a valid device name")]
    [InlineData("zone", "ru", "exit_1", "not a valid device name")]
    [InlineData("zone", "ru", "-exit", "not a valid device name")]
    [InlineData("zone", "ru", "", "not a valid device name")]
    public void Validate_Rejects_Bad_Rules(string? kind, string match, string exit, string messagePart)
    {
        var ex = Assert.Throws<ArgumentException>(() => RoutingPolicy.Validate(new RoutingPolicy
        {
            Rules = [new RoutingRule { Kind = kind!, Match = match, Exit = exit }],
        }));
        Assert.Contains(messagePart, ex.Message);
    }

    [Fact]
    public void Validate_Rejects_Bad_Default_Exit()
    {
        var ex = Assert.Throws<ArgumentException>(() => RoutingPolicy.Validate(new RoutingPolicy { DefaultExit = "Bad Name!" }));
        Assert.Contains("not a valid device name", ex.Message);
    }

    [Fact]
    public void Validate_Rejects_Too_Many_Rules()
    {
        var rules = Enumerable.Range(0, RoutingPolicy.MaxRules + 1)
            .Select(i => new RoutingRule { Kind = RoutingRule.KindZone, Match = $"zone{i}.test", Exit = "gw-1" })
            .ToList();
        var ex = Assert.Throws<ArgumentException>(() => RoutingPolicy.Validate(new RoutingPolicy { Rules = rules }));
        Assert.Contains("too many routing rules", ex.Message);
    }

    [Theory]
    [InlineData("gw-ru", true)]
    [InlineData("a", true)]
    [InlineData("exit-1-2", true)]
    [InlineData("My Exit", false)]
    [InlineData("exit_1", false)]
    [InlineData("-exit", false)]
    [InlineData("exit-", false)]
    [InlineData("", false)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)] // 64
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]    // 63
    public void IsSafeExitName_Accepts_Dns_Label_Device_Names(string name, bool expected) =>
        Assert.Equal(expected, RoutingPolicy.IsSafeExitName(name));

    [Fact]
    public void NormalizeExitName_Maps_Ui_Labels_To_Directory_Names()
    {
        // The policy is written against the labels the web UI shows; peers hold whatever raw hostname they
        // registered with — both must normalize to the same comparison form.
        Assert.Equal("my-exit", RoutingPolicy.NormalizeExitName("My Exit"));
        Assert.Equal("gw-ru", RoutingPolicy.NormalizeExitName("gw-ru"));
        Assert.Equal("", RoutingPolicy.NormalizeExitName(null));
        Assert.Equal("", RoutingPolicy.NormalizeExitName("   "));
    }
}
