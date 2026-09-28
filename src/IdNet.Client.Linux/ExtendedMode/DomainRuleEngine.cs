using IdNet.Client.Rules;

namespace IdNet.Client.Linux.ExtendedMode;

public sealed class DomainRuleEngine
{
    private readonly List<DomainRule> _rules;

    public DomainRuleEngine(IReadOnlyList<DomainRule> rules)
    {
        _rules = rules.Where(r => r.Enabled).OrderBy(r => r.Type == DomainRuleType.Exclude ? 0 : 1)
            .ThenByDescending(r => r.Pattern.Length).ToList();
    }

    public (bool ShouldRoute, string? MatchedPattern) Match(string domain)
    {
        domain = domain.TrimEnd('.').ToLowerInvariant();
        foreach (var rule in _rules)
        {
            var pattern = rule.Pattern.TrimEnd('.').ToLowerInvariant();
            bool matches;
            if (pattern.StartsWith('.'))
            {
                var zone = pattern[1..];
                matches = domain == zone || domain.EndsWith("." + zone);
            }
            else
            {
                matches = domain == pattern;
            }
            if (matches)
                return (rule.Type == DomainRuleType.Include, rule.Pattern);
        }
        return (false, null);
    }
}
