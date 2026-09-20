namespace IdNet.Core;

/// <summary>One exit-routing rule: internet traffic to domains matching <see cref="Match"/> leaves the mesh via the
/// exit node named <see cref="Exit"/>. Rules are evaluated in list order — the FIRST match wins, so the list order
/// IS the priority (the web UI keeps it visible and reorderable). Both kinds use the same suffix semantics:
/// "ru" matches "ru" and everything under it; "mail.example.com" matches itself and its subdomains.</summary>
public sealed record RoutingRule
{
    public const string KindZone = "zone";      // a TLD/zone: "ru", "co.uk" — everything under it
    public const string KindDomain = "domain";  // a full domain: "mail.example.com" — it and its subdomains

    public required string Kind { get; init; }
    public required string Match { get; init; }
    public required string Exit { get; init; }

    internal bool Matches(string domain)
    {
        var m = Match.TrimEnd('.').ToLowerInvariant();
        return domain == m || domain.EndsWith("." + m, StringComparison.Ordinal);
    }
}

/// <summary>The network's exit-routing policy (configured per network in the server's web UI, delivered to members
/// in <see cref="Registered"/> and live via <see cref="RoutingUpdated"/>). Full-tunnel clients use it to pick which
/// of the mesh's exit nodes carries each destination: the first rule whose domain match hits the destination's
/// learned DNS name, else <see cref="DefaultExit"/> (null = the first advertised exit, the legacy single-exit
/// behavior). A chosen exit that is down fails over to the default — see <c>MeshNode.PickExitPeer</c>.</summary>
public sealed record RoutingPolicy
{
    public const int MaxRules = 100;

    /// <summary>Exit node name for traffic no rule matches. Empty/null = the first advertised exit (legacy).</summary>
    public string? DefaultExit { get; init; }

    /// <summary>Rules in priority order (first match wins).</summary>
    public IReadOnlyList<RoutingRule> Rules { get; init; } = [];

    /// <summary>When true, clients send ALL internet traffic to the default exit only. That exit applies
    /// <see cref="Rules"/> server-side and relays matching traffic to secondary exits on behalf of the client.
    /// Clients never connect to secondary exits directly and do not need to know they exist. When false or absent,
    /// clients apply rules locally and connect to each named exit directly (the legacy behavior).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RelayViaPrimary { get; init; }

    /// <summary>Device-name normalization for exit references: the directory shows sanitized names
    /// (<see cref="DnsServer.NormalizeName"/>), so a policy written against the UI's labels must compare equal to
    /// whatever raw hostname the exit registered with. Null/empty on unusable input.</summary>
    public static string NormalizeExitName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "" : DnsServer.NormalizeName(name.Trim());

    /// <summary>The exit a rule names for this domain, or null when no rule matches (callers then use
    /// <see cref="DefaultExit"/> / the first advertised exit). <paramref name="domain"/> is matched case-insensitively
    /// with or without a trailing dot.</summary>
    public string? RuleMatch(string? domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return null;
        var d = domain.TrimEnd('.').ToLowerInvariant();
        foreach (var r in Rules)
            if (r.Matches(d)) return r.Exit;
        return null;
    }

    /// <summary>The full decision for a domain: rule match, else the default exit (which may itself be null).</summary>
    public string? Match(string? domain) => RuleMatch(domain) ?? DefaultExit;

    /// <summary>Operator-input validation (web UI / networks.json load): a bad policy must fail loud at save time,
    /// not misroute traffic at packet time. Throws ArgumentException with a human-readable reason.</summary>
    public static void Validate(RoutingPolicy? policy)
    {
        if (policy is null) return;
        if (!string.IsNullOrEmpty(policy.DefaultExit) && !IsSafeExitName(policy.DefaultExit))
            throw new ArgumentException($"default exit '{policy.DefaultExit}' is not a valid device name (a-z, 0-9, '-')");
        if (policy.Rules is not { Count: > 0 }) return;
        if (policy.Rules.Count > MaxRules) throw new ArgumentException($"too many routing rules (max {MaxRules})");
        foreach (var r in policy.Rules)
        {
            var kind = r.Kind?.Trim().ToLowerInvariant() ?? "";
            if (kind is not (RoutingRule.KindZone or RoutingRule.KindDomain))
                throw new ArgumentException($"rule for '{r.Match}': kind must be '{RoutingRule.KindZone}' or '{RoutingRule.KindDomain}'");
            var m = r.Match?.Trim().ToLowerInvariant() ?? "";
            if (!IsValidDomainName(m)) throw new ArgumentException($"rule match '{r.Match}' is not a valid domain name");
            if (!IsSafeExitName(r.Exit)) throw new ArgumentException($"rule for '{r.Match}': exit '{r.Exit}' is not a valid device name (a-z, 0-9, '-')");
        }
    }

    /// <summary>DNS-label device name: a-z / 0-9 / '-', starts and ends alphanumeric, 1..63 (a directory name with
    /// its collision suffix fits). Exits are referenced by exactly the name the web UI shows.</summary>
    public static bool IsSafeExitName(string s)
    {
        if (s.Length is < 1 or > 63) return false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            bool alnum = c is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (!alnum && !(c == '-' && i > 0 && i < s.Length - 1)) return false;
        }
        return true;
    }

    private static bool IsValidDomainName(string s)
    {
        if (s.Length is < 1 or > 253) return false;
        foreach (var label in s.Split('.'))
            if (label.Length is < 1 or > 63 || !IsSafeExitName(label)) return false;
        return true;
    }
}
