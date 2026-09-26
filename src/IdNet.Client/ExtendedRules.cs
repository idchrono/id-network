namespace IdNet.Client;

/// <summary>The extended-mode rule bookkeeping: app rules + domain rules, their CRUD and persistence to
/// ~/.config/idnet/{app,domain}-rules.json. Owns its own gate — the DesktopApp no longer mixes this into profile
/// state (SRP). The engine re-reads both files from disk at connect time, so edits apply on the next session.</summary>
public sealed class ExtendedRules
{
    private readonly object _gate = new();
    private readonly string? _appRulesPath;
    private readonly string? _domainRulesPath;
    private List<AppRule> _appRules;
    private List<DomainRule> _domainRules;

    /// <summary>Raised when app rules are added, toggled, or deleted — the SSE stream pushes a fresh snapshot.</summary>
    public event Action? AppRulesChanged;

    public ExtendedRules(string? appRulesPath = null, string? domainRulesPath = null)
    {
        _appRulesPath = appRulesPath;
        _domainRulesPath = domainRulesPath;
        _appRules = AppRuleStore.Load(_appRulesPath);
        _domainRules = DomainRuleStore.Load(_domainRulesPath);
    }

    // ---- app rules ----------------------------------------------------------

    public IReadOnlyList<AppRule> GetAppRules() { lock (_gate) return _appRules.ToList(); }

    public AppRule AddAppRule(string name, string? exePath)
    {
        AppRule rule;
        lock (_gate)
        {
            rule = new AppRule(Guid.NewGuid().ToString("N"), name, exePath, true);
            _appRules.Add(rule);
            AppRuleStore.Save(_appRules, _appRulesPath);
        }
        AppRulesChanged?.Invoke();
        return rule;
    }

    public bool ToggleAppRule(string id)
    {
        bool changed;
        lock (_gate)
        {
            var idx = _appRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            var old = _appRules[idx];
            _appRules[idx] = old with { Enabled = !old.Enabled };
            AppRuleStore.Save(_appRules, _appRulesPath);
            changed = true;
        }
        if (changed) AppRulesChanged?.Invoke();
        return changed;
    }

    public bool DeleteAppRule(string id)
    {
        bool changed;
        lock (_gate)
        {
            var idx = _appRules.FindIndex(r => r.Id == id);
            if (idx < 0) return false;
            _appRules.RemoveAt(idx);
            AppRuleStore.Save(_appRules, _appRulesPath);
            changed = true;
        }
        if (changed) AppRulesChanged?.Invoke();
        return changed;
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
