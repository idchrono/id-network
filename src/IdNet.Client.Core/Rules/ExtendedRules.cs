namespace IdNet.Client.Rules;

/// <summary>The extended-mode rule bookkeeping: domain rules — their CRUD and persistence to
/// ~/.config/idnet/domain-rules.json. Owns its own gate, so the DesktopApp no longer mixes this into profile state
/// (SRP). The engine re-reads the file from disk at connect time.</summary>
public sealed class ExtendedRules
{
    private readonly object _gate = new();
    private readonly string? _domainRulesPath;
    private List<DomainRule> _domainRules;

    public ExtendedRules(string? domainRulesPath = null)
    {
        _domainRulesPath = domainRulesPath;
        _domainRules = DomainRuleStore.Load(_domainRulesPath);
    }

    // ---- domain rules -------------------------------------------------------

    public IReadOnlyList<DomainRule> GetDomainRules() { lock (_gate) return _domainRules.ToList(); }

    public DomainRule AddDomainRule(string pattern, DomainRuleType type)
    {
        lock (_gate)
        {
            var rule = new DomainRule(Guid.NewGuid().ToString("N"), pattern, type, true);
            _domainRules.Add(rule);
            DomainRuleStore.Save(_domainRules, _domainRulesPath);
            return rule;
        }
    }

    public bool ToggleDomainRule(string id)
    {
        lock (_gate)
        {
            var idx = _domainRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            var old = _domainRules[idx];
            _domainRules[idx] = old with { Enabled = !old.Enabled };
            DomainRuleStore.Save(_domainRules, _domainRulesPath);
            return true;
        }
    }

    public bool DeleteDomainRule(string id)
    {
        lock (_gate)
        {
            var idx = _domainRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            _domainRules.RemoveAt(idx);
            DomainRuleStore.Save(_domainRules, _domainRulesPath);
            return true;
        }
    }
}
