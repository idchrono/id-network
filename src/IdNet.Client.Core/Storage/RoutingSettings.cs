using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;

namespace IdNet.Client.Storage;

/// <summary>The machine-local routing settings: what shapes how THIS device routes traffic while connected but has no
/// server-side meaning — so it is deliberately NOT part of a profile (a saved *server* configuration) and can only be
/// configured locally. Persisted as one JSON object at <c>~/.config/idnet/routing.json</c>, next to profiles.json: the
/// LAN-bypass subnets (CIDRs that must stay on the physical interface even in full-tunnel mode — LAN, printer, NAS…),
/// the machine-wide DNS egress choice (<see cref="DnsMode"/> + <see cref="DnsProviders"/>, plan dns-two-mode-unification widened by dns-doh-failover-cache and renamed by dns-forwarding #135 —
/// one for every profile, applied at connect time) and the per-domain exit-node routing block (<see cref="ExitRules"/> +
/// <see cref="DefaultExitNodeId"/>, plan exit-node-domain-rules; the app assignments <see cref="AppGroups"/> ride in it since plan
/// traffic-rules-app-groups). Hot-reloaded through a FileSystemWatcher when edited
/// externally (the CLI's <c>exit-rules</c> command, a hand edit) — the shared compiled <see cref="Policy"/> is swapped
/// in place so live sessions see edits on their next packet without reconnect. Memory is authoritative: a failed or
/// partial disk read keeps the last good state.</summary>
public sealed class RoutingSettings : IDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private List<string> _localSubnets;
    private List<string> _advertisedSubnets; // LAN CIDRs this device advertises as reachable through its exit node (plan exit-node-lan-access) — sent at registration only while the exit role is active
    private bool? _observeDns;  // null = never set (pre-feature file) — treated as OFF: observation follows rule presence only
    private string? _dnsMode;     // null = never set (pre-move file) — reads as system; wire name, normalized on load/save (plan dns-two-mode-unification)
    private List<string>? _dnsProviders; // null = never set — reads as DohProviders.DefaultProviders; ordered preset names / http(s) URLs, each validated on load/save (plan dns-doh-failover-cache)
    private string? _defaultExitNode;
    private List<ExitNodeRule> _exitRules;
    private List<string> _domainGroupsOff; // plan static-exit-node-groups: gateways whose DOMAIN rules are switched off (["&lt;nodeId&gt;", "local", …]); a rule whose gateway is listed here stays stored but never compiles into the policy
    private string? _transport; // null = never set (pre-feature file) or set back to udp — treated as udp; only an explicit "tcp" lands in the file (plan tcp-data-transport)
    private string? _direct;    // null = never set (pre-feature file) or set back to lan — treated as on; only an explicit "off" lands in the file (plan lan-direct #178)
    private List<AppGroup> _appGroups; // plan static-exit-node-groups: app assignments COLLECTED PER GATEWAY (Name = Gateway, Enabled always null — the off switch lives in _appGroupsOff). Stored flat as ExitNodes.Apps ([{App, Gateway}]); empty = no app assigned.
    private List<string> _appGroupsOff; // plan static-exit-node-groups: gateways whose APP assignments are switched off; may carry "" (the follow-the-target bucket)
    private bool? _appRulesEnabled;    // plan traffic-rules-switches: the App rules section switch — null = on (missing key), false = off; only false lands in the file
    private bool? _domainRulesEnabled; // plan traffic-rules-switches: the Domain rules section switch — same encoding
    private InternetFilter _internetFilter = InternetFilter.Off; // plan internet-filter #161: the All/WhiteList/Blacklist egress block — the absent InternetFilter key reads as off
    private FileSystemWatcher? _watcher;

    /// <summary>The default LAN — the seed value profiles used to carry, so a fresh install behaves exactly as before.</summary>
    public const string DefaultLan = "192.168.1.0/24";

    /// <summary>User-local ReDoS guard: patterns longer than this are rejected at save (plan exit-node-domain-rules).</summary>
    public const int MaxPatternLength = 512;

    /// <summary>The most distinct exit nodes all app assignments together may name (plan traffic-rules-app-groups): Linux carries an app's
    /// node in one of 8 SNAT port-range slots. "This device" (<c>local</c>) and not chosen (<c>""</c>) do not count.</summary>
    public const int MaxAppExitNodes = 8;

    public static string DefaultPath => ConfigPaths.File("routing.json");

    /// <summary>The live compiled policy handed to every session the engine starts — the TUN path reads it on every
    /// packet, so a hot reload takes effect without reconnect (same shared-object pattern as AccessRuleStore).</summary>
    public ExitRoutingPolicy Policy { get; } = new();

    /// <summary>The live compiled internet-filter snapshot (plan internet-filter #161), swapped in place on every store
    /// mutation and hot reload — the TUN pick consults it per packet, so edits apply without reconnect. Engine wires it
    /// into rule-applying sessions only.</summary>
    public InternetFilterPolicy FilterPolicy { get; } = new();

    /// <summary>Fires after a settled settings change (plan leak-guard-yields-this-device #172): synchronously at an
    /// in-process save (the <see cref="PersistLocked"/> choke point — memory is authoritative, so a failed disk write
    /// does not suppress it) and after a <em>successful</em> hot reload of an external edit (a corrupt/partial read
    /// that keeps the last-good state fires nothing; the constructor's initial load never fires). An in-process save
    /// normally produces a second event a watcher-debounce later, when our own atomic write is read back — there is no
    /// self-suppression, so subscribers must be idempotent. Subscribers run on the mutating thread, under the settings
    /// gate where the mutation held it — the same convention as <see cref="ExitRoutingPolicy.Changed"/> — so reading
    /// <see cref="DefaultExitNodeId"/> and friends from a handler sees the just-applied state. A throwing subscriber
    /// propagates (policy-event convention); handlers must be quick and never write routing.json back (that would
    /// loop).</summary>
    public event Action? Changed;

    public RoutingSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(_path);
        if (dir is not null)
        {
            try { Directory.CreateDirectory(dir); } catch { /* unwritable home — memory still works */ }
        }

        MigrateLegacy(_path); // the one-time dns-forwarding rename (plan dns-forwarding #135) — before anything reads the file
        (_localSubnets, _advertisedSubnets, _observeDns, _dnsMode, _dnsProviders, _defaultExitNode, _exitRules, _domainGroupsOff, _transport, _direct, _appGroups, _appGroupsOff, _appRulesEnabled, _domainRulesEnabled, _internetFilter) = LoadAll(_path); // a corrupt file reseeds defaults rather than crashing the client
        ApplyPolicyLocked();
        ApplyFilterLocked();
        StartWatcher();
    }

    /// <summary>The observe-only capture flag (plan exit-node-domain-capture): when on, DNS observation runs even with ZERO
    /// rules — solving the chicken-and-egg where a fresh machine cannot start capturing before it has something to rule.
    /// A missing key (pre-feature files) reads as off: observation follows rule presence exactly as before.</summary>
    public bool ObserveDns { get { lock (_gate) { return _observeDns ?? false; } } }

    /// <summary>Sets the observe flag and re-applies the shared policy in place — flipping it alone changes the policy's
    /// fingerprint, so a live session installs/removes its DNS plumbing hot (no reconnect), like any rule edit. Returns null when persisted.</summary>
    public string? SetObserveDns(bool on)
    {
        lock (_gate)
        {
            _observeDns = on;
            PersistLocked();
            ApplyPolicyLocked(); // fingerprint no-op check inside — an unchanged state fires nothing
        }
        return null;
    }

    /// <summary>The App rules section switch (plan traffic-rules-switches; key <c>AppRulesEnabled</c>, a missing key reads as on). Off
    /// keeps every app assignment stored, listed and editable (<see cref="AppGroups"/>), but none applies: <see cref="ActiveAppGroups"/> is
    /// empty, so every app routes as if it had no gateway.</summary>
    public bool AppRulesEnabled { get { lock (_gate) { return _appRulesEnabled != false; } } }

    /// <summary>The Domain rules section switch (plan traffic-rules-switches; key <c>DomainRulesEnabled</c>, a missing key reads as on).
    /// Off keeps every rule stored, but none is compiled into the shared <see cref="Policy"/>: no rule matches and the rules
    /// no longer ask for DNS observation (only <see cref="ObserveDns"/> still does); the unmatched-traffic <c>Default</c> is unaffected.</summary>
    public bool DomainRulesEnabled { get { lock (_gate) { return _domainRulesEnabled != false; } } }

    /// <summary>Sets the App rules section switch and persists it (on is written as NO key — the pre-feature shape). No policy re-apply:
    /// the app readers go through <see cref="ActiveAppGroups"/> (see <c>DesktopApp.SessionAppRoutes</c>) with their existing timing.
    /// Returns null when persisted.</summary>
    public string? SetAppRulesEnabled(bool on)
    {
        lock (_gate)
        {
            _appRulesEnabled = on ? null : false;
            PersistLocked();
        }
        return null;
    }

    /// <summary>Sets the Domain rules section switch, persists it (on is written as NO key) and re-applies the shared policy in place —
    /// a live full-tunnel session drops or restores the rules hot, like any rule edit. Returns null when persisted.</summary>
    public string? SetDomainRulesEnabled(bool on)
    {
        lock (_gate)
        {
            _domainRulesEnabled = on ? null : false;
            PersistLocked();
            ApplyPolicyLocked(); // fingerprint no-op check inside — an unchanged state fires nothing
        }
        return null;
    }

    /// <summary>The internet filter's stored state (plan internet-filter #161): mode + both entry lists — what
    /// <c>/api/routing</c>, the CLI and the doctor show. The absent key reads as <see cref="Tunnel.InternetFilter.Off"/>.</summary>
    public InternetFilter InternetFilterState { get { lock (_gate) { return _internetFilter; } } }

    /// <summary>Merges one internet-filter write (the web PUT's and CLI's path, plan internet-filter #161): each non-null
    /// argument replaces its slot, a null keeps what is stored; <paramref name="mode"/> = <c>off</c> clears the whole
    /// block (lists included — an off filter stores nothing). EVERY slot is validated before any is written: an unknown
    /// mode, an un-compilable domain regex (<see cref="ValidatePattern"/>, the same ReDoS-guarded check as the exit rules)
    /// or a malformed CIDR rejects the whole write with a per-entry error, leaving file and live policy untouched.
    /// CIDRs land in canonical form (host bits masked). Persists and swaps the shared <see cref="FilterPolicy"/> before
    /// returning — a packet racing this call already sees the new filter; a live session needs no reconnect.
    /// Returns an error message or null when persisted.</summary>
    public string? SetInternetFilter(string? mode, IReadOnlyList<string>? domains, IReadOnlyList<string>? cidrs)
    {
        InternetFilterMode? parsedMode = null;
        if (mode is not null)
        {
            parsedMode = InternetFilterModes.TryParse(mode);
            if (parsedMode is null)
            {
                return $"unknown internet-filter mode '{mode.Trim()}' — use all, whitelist, blacklist or off";
            }
        }

        List<string>? cleanDomains = null;
        if (domains is not null)
        {
            cleanDomains = [];
            for (var i = 0; i < domains.Count; i++)
            {
                var d = (domains[i] ?? "").Trim();
                if (ValidatePattern(d) is { } perr)
                {
                    return $"domain #{i + 1}: {perr}";
                }

                cleanDomains.Add(d);
            }
        }

        List<string>? cleanCidrs = null;
        if (cidrs is not null)
        {
            cleanCidrs = [];
            for (var i = 0; i < cidrs.Count; i++)
            {
                var raw = (cidrs[i] ?? "").Trim();
                if (!LanCidr.TryParse(raw, out var parsed))
                {
                    return $"cidr #{i + 1}: '{raw}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'";
                }

                if (!cleanCidrs.Contains(parsed.Cidr, StringComparer.Ordinal))
                {
                    cleanCidrs.Add(parsed.Cidr); // canonical form, deduped — "203.0.113.7/24" and "203.0.113.0/24" are one entry
                }
            }
        }

        lock (_gate)
        {
            var m = parsedMode ?? _internetFilter.Mode;
            _internetFilter = m == InternetFilterMode.Off
                ? InternetFilter.Off // off stores nothing — the lists ride the block, not a hidden shelf
                : new InternetFilter(m, cleanDomains ?? _internetFilter.Domains, cleanCidrs ?? _internetFilter.Cidrs);
            PersistLocked();
            ApplyFilterLocked(); // swap BEFORE returning: a packet racing this call already sees the new filter
        }
        return null;
    }

    /// <summary>Where this machine's foreign-name lookups go while connected (plan dns-two-mode-unification): one
    /// machine-wide choice for every profile, applied at connect time (no mid-session hot-swap — a live session keeps
    /// the mode it connected with). A never-set key reads as the default (<see cref="ClientDnsModes.Default"/>, system);
    /// an unparseable hand edit — and a stored removed name (tunnel-doh/gateway) — reads as the default too. Wire
    /// names: dns-forwarding | system (the provider is not required for system; whatever is stored is kept).</summary>
    public ClientDnsMode DnsMode { get { lock (_gate) { return ClientDnsModes.ParseOrDefault(_dnsMode); } } }

    /// <summary>The ordered forwarder chain for the dns-forwarding mode (plan dns-doh-failover-cache, renamed by dns-forwarding
    /// #135): preset names (<see cref="DohProviders.PresetNames"/>) or http(s) URLs, tried in order. A never-set key (or a file still
    /// carrying the retired scalar) reads as <see cref="DohProviders.DefaultProviders"/>.</summary>
    public IReadOnlyList<string> DnsProviders { get { lock (_gate) { return _dnsProviders ?? IdNet.Core.Dns.DohProviders.DefaultProviders; } } }

    /// <summary>Merges one DNS-egress write (the web PUT's path): each non-null argument replaces its slot, a null keeps
    /// what is stored; a present-but-blank provider resets to the default preset. BOTH values are validated before
    /// anything is written, so a rejected edit never leaves a half-applied state on disk or in memory. The policy is
    /// not touched — the choice applies at connect time only. Returns an error message, or null when persisted.</summary>
    public string? SetDns(string? dnsMode, IReadOnlyList<string>? providers)
    {
        ClientDnsMode? mode = null;
        if (dnsMode is not null)
        {
            mode = ClientDnsModes.TryParse(dnsMode);
            if (mode is null)
            {
                return $"unknown DNS mode '{dnsMode.Trim()}' — use dns-forwarding or system";
            }
        }
        List<string>? list = null;
        if (providers is not null)
        {
            list = [];
            foreach (var raw in providers) // each entry trimmed + resolvable; the FIRST bad entry rejects the whole write (nothing half-applied)
            {
                var entry = (raw ?? "").Trim();
                if (!IdNet.Core.Dns.DnsForwarderGrammar.TryParseEntry(entry, out _, out _))
                {
                    return IdNet.Core.Dns.DnsForwarderGrammar.Error(entry); // the shared wording — every door says it verbatim (plan dns-forwarding #135)
                }

                list.Add(entry);
            }
        }

        lock (_gate)
        {
            if (mode is not null)
            {
                _dnsMode = mode.Value.ToWire(); // normalized: a tolerant input (" Tunnel-DOH ") lands canonical
            }

            if (list is not null)
            {
                _dnsProviders = list; // an empty list is legal — the engine degrades when no provider survives connect
            }

            PersistLocked();
        }
        return null;
    }

    /// <summary>The data-plane transport for the next connect (plan tcp-data-transport): <see cref="DataTransport.Udp"/>
    /// (every frame as a UDP datagram to the server relay) or <see cref="DataTransport.Tcp"/> (every frame over one TCP
    /// data-link to the coordination server). One machine-wide choice, applied at CONNECT time only — a live session keeps
    /// the transport it connected with. A missing key (pre-feature files) or an unrecognized hand edit reads as udp.</summary>
    public DataTransport Transport { get { lock (_gate) { return ParseTransport(_transport) ?? DataTransport.Udp; } } }

    /// <summary>Sets the transport (<c>udp</c> | <c>tcp</c>, case-insensitive) and persists it. Only an explicit tcp lands in
    /// the file — udp removes the key, so a machine that never switches keeps the exact old file shape. No policy re-apply:
    /// the value shapes the next connect only. Returns an error message, or null when persisted.</summary>
    public string? SetTransport(string? transport)
    {
        if (ParseTransport(transport) is not { } parsed)
        {
            return $"unknown transport '{transport?.Trim()}' — use udp or tcp";
        }

        lock (_gate)
        {
            _transport = parsed == DataTransport.Tcp ? "tcp" : null; // null serializes as NO key (WhenWritingNull) — udp is the shape a pre-feature file already has
            PersistLocked();
        }
        return null;
    }

    /// <summary>The wire name of a transport — what routing.json, <c>/api/routing</c> and the CLI use.</summary>
    public static string TransportName(DataTransport t) => t == DataTransport.Tcp ? "tcp" : "udp";

    /// <summary>Parses a transport name (<c>udp</c> | <c>tcp</c>, trimmed, case-insensitive); null when unrecognized.</summary>
    public static DataTransport? ParseTransport(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "udp" => DataTransport.Udp,
        "tcp" => DataTransport.Tcp,
        _ => null,
    };

    /// <summary>The LAN direct-path policy for the next connect (plan lan-direct #178): on (the default — same-subnet peers
    /// get a dual-copy and can pin a direct line) or off (relay-only, byte-identical to the pre-feature client). One
    /// machine-wide choice, applied at CONNECT time only — a live session keeps the policy it connected with. A missing
    /// key (pre-feature files), an explicit <c>lan</c>, or an unrecognized hand edit reads as on.</summary>
    public bool Direct { get { lock (_gate) { return _direct is null; } } }

    /// <summary>The name of the direct policy — the value routing.json stores and the CLI takes (not exposed on <c>/api/routing</c>).</summary>
    public string DirectName => Direct ? "lan" : "off";

    /// <summary>Sets the direct policy (<c>off</c> | <c>lan</c>, case-insensitive) and persists it. Only an explicit off
    /// lands in the file — lan removes the key, so a machine that never disables direct keeps the exact old file shape.
    /// No re-apply: the value shapes the next connect only. Returns an error message, or null when persisted.</summary>
    public string? SetDirect(string? direct)
    {
        var v = (direct ?? "").Trim().ToLowerInvariant();
        if (v is not ("off" or "lan"))
        {
            return $"unknown direct '{direct?.Trim()}' — use off or lan";
        }

        lock (_gate)
        {
            _direct = v == "off" ? "off" : null; // null serializes as NO key (WhenWritingNull) — lan is the shape a pre-feature file already has
            PersistLocked();
        }

        return null;
    }

    /// <summary>The app assignments collected PER GATEWAY (plan static-exit-node-groups): one <see cref="AppGroup"/> per gateway in
    /// first-seen order — <c>Name</c> is the gateway itself, <c>Enabled</c> reflects <see cref="AppGroupsOff"/> (the STORED view: switched-off
    /// gateways included, flagged). Each gateway owns its member apps (Android package names / Linux desktop ids), every app assigned to at
    /// most one gateway. Stored flat as <c>ExitNodes.Apps</c> + <c>ExitNodes.AppGroupsOff</c>. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<AppGroup> AppGroups { get { lock (_gate) { return WithOffFlags(_appGroups, _appGroupsOff); } } }

    /// <summary>The gateways whose DOMAIN rules switch off (plan static-exit-node-groups): rules naming one of these stay stored and
    /// listed but never compile into the live policy. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<string> DomainGroupsOff { get { lock (_gate) { return _domainGroupsOff.ToList(); } } }

    /// <summary>The gateways whose APP assignments switch off (plan static-exit-node-groups): the members stay assigned but route as
    /// if they had no gateway. May name <c>""</c> — the follow-the-target bucket. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<string> AppGroupsOff { get { lock (_gate) { return _appGroupsOff.ToList(); } } }

    /// <summary>The apps that use the tunnel (plan traffic-rules-app-groups): the members of every gateway whose is not
    /// <c>local</c> — a node or not chosen — in gateway order: the per-app tunnel allowlist (EMPTY means no app is selected). Android
    /// bakes it into every <c>VpnService.Builder.Establish()</c> via <c>AddAllowedApplication</c>; Linux marks these apps' cgroup
    /// scopes. Connect-time only: edits shape the NEXT connect, not the live session.</summary>
    public IReadOnlyList<string> TunnelApps { get { lock (_gate) { return TunnelAppsOf(_appGroups); } } }

    /// <summary>The apps of the "this device" gateway (plan traffic-rules-app-groups, gateway <c>local</c>): they leave outside the tunnel.</summary>
    public IReadOnlyList<string> LocalApps { get { lock (_gate) { return [.. _appGroups.Where(g => g.Gateway == Gateway.Local).SelectMany(g => g.Apps)]; } } }

    /// <summary>The app assignments that APPLY (plan traffic-rules-switches): the enabled gateways while the App rules section is on, none
    /// while it is off — what every routing-deciding reader uses (<c>DesktopApp.SessionAppRoutes</c> and the connect-time helpers),
    /// so the apps of a switched-off gateway route as if they had no gateway. <see cref="AppGroups"/> / <see cref="TunnelApps"/> /
    /// <see cref="LocalApps"/> stay the STORED values the API and the UI edit. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<AppGroup> ActiveAppGroups { get { lock (_gate) { return ActiveAppGroupsOf(WithOffFlags(_appGroups, _appGroupsOff), _appRulesEnabled); } } }

    /// <summary>The tunnel apps of <see cref="ActiveAppGroups"/> (plan traffic-rules-switches): what the connect-time "any app uses the
    /// tunnel" decisions read.</summary>
    public IReadOnlyList<string> ActiveTunnelApps { get { lock (_gate) { return TunnelAppsOf(ActiveAppGroupsOf(WithOffFlags(_appGroups, _appGroupsOff), _appRulesEnabled)); } } }

    /// <summary>The applying subset of <paramref name="groups"/> (plan traffic-rules-switches): none while the section switch
    /// <paramref name="sectionEnabled"/> is off (<c>false</c>; null = on), else the groups whose own switch is on, in gateway order.</summary>
    private static List<AppGroup> ActiveAppGroupsOf(IReadOnlyList<AppGroup> groups, bool? sectionEnabled) =>
        sectionEnabled == false ? [] : [.. groups.Where(g => g.IsEnabled)];

    /// <summary>The tunnel apps of <paramref name="groups"/>: every member of a gateway whose is not <c>local</c>, in gateway order.</summary>
    private static List<string> TunnelAppsOf(IReadOnlyList<AppGroup> groups) => [.. groups.Where(g => g.Gateway != Gateway.Local).SelectMany(g => g.Apps)];

    /// <summary>The stored per-gateway groups with the <paramref name="off"/> list flagged onto <c>Enabled</c> (plan static-exit-node-groups:
    /// the off switch is a gateway-list membership, never a stored group field).</summary>
    private static List<AppGroup> WithOffFlags(IReadOnlyList<AppGroup> groups, IReadOnlyList<string> off)
    {
        var offSet = new HashSet<string>(off, StringComparer.Ordinal);
        return [.. groups.Select(g => offSet.Contains(g.Gateway) ? g with { Enabled = false } : g)];
    }

    /// <summary>App ids in their stored form: trimmed, empties dropped, a repeat kept once (order-preserving — the picker's order).</summary>
    private static List<string> CleanApps(IEnumerable<string?>? apps)
    {
        var clean = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var app in (apps ?? []).Select(s => (s ?? "").Trim()).Where(s => s.Length > 0))
        {
            if (seen.Add(app))
            {
                clean.Add(app);
            }
        }

        return clean;
    }

    /// <summary>Swaps the shared policy to match current state: stored default + APPLIED rules. A rule is applied only while its
    /// gateway is not listed in <see cref="DomainGroupsOff"/> (plan static-exit-node-groups — the section switch of a static per-gateway
    /// group). The observation wish is "≥1 APPLIED rule OR observe flag" — so a bare observe-on with zero applied rules still turns on the
    /// plumbing while expressing NO routing opinion at all. Called with <c>_gate</c> held from every mutation and reload.
    /// The policy is ALWAYS built; the Engine decides per session (only a rule-applying session applies it — an exit-node one ignores it).
    /// Plan traffic-rules-switches: the Domain rules switch (<see cref="DomainRulesEnabled"/>) does gate it — off applies no rule at
    /// all (so the observation wish comes from <see cref="ObserveDns"/> alone) while the <c>Default</c> stays; an off gateway's rules
    /// are skipped by <see cref="AppliedRules"/>.</summary>
    private void ApplyPolicyLocked()
    {
        // Rules naming an off gateway stay in _exitRules untouched — they just never reach the policy, and observation follows the APPLIED count.
        var applied = _domainRulesEnabled != false ? AppliedRules(_exitRules, _domainGroupsOff) : [];
        Policy.Set(_defaultExitNode, applied, applied.Count > 0 || _observeDns == true);
    }

    /// <summary>Swaps the shared internet-filter snapshot to match the stored block (plan internet-filter #161) — the
    /// fingerprint no-op inside keeps an unchanged state silent, so a hot reload over an unchanged file fires nothing.
    /// The snapshot is ALWAYS compiled; the Engine decides per session (only a rule-applying session consults it —
    /// an exit-node one ignores the filter, the block just stands stored).</summary>
    private void ApplyFilterLocked() => FilterPolicy.Set(_internetFilter.Mode, _internetFilter.Domains, _internetFilter.Cidrs);

    /// <summary>The rules that actually compile into the policy: those whose gateway is not switched off (trimmed, ordinal —
    /// gateway ids are hex). Used by <see cref="ApplyPolicyLocked"/> only.</summary>
    private static List<ExitNodeRule> AppliedRules(IReadOnlyList<ExitNodeRule> rules, IReadOnlyList<string> groupsOff)
    {
        var off = new HashSet<string>(groupsOff, StringComparer.Ordinal);
        return [.. rules.Where(r => !off.Contains(r.Gateway))];
    }

    private sealed record FileShape(
        List<string>? LocalSubnets,
        // Omitted from the file entirely when empty — non-exit machines (and pre-feature files) keep their exact old shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? AdvertisedSubnets,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ObserveDns,
        // DNS egress (plan client-dns-modes): omitted while never set, so a pre-move file keeps its exact old shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DnsMode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DnsProviders,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExitNodesBlock? ExitNodes,
        // Data-plane transport (plan tcp-data-transport): omitted unless tcp — a machine that never switches keeps the exact old file shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Transport = null,
        // LAN direct path (plan lan-direct #178): omitted unless off — a machine that never disables it keeps the exact old file shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Direct = null,
        // Section switches (plan traffic-rules-switches): written only when off (false) — on is NO key, so every pre-feature and
        // all-on file keeps its exact shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AppRulesEnabled = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DomainRulesEnabled = null,
        // Internet filter (plan internet-filter #161): omitted entirely while off — a machine that never sets it keeps the exact old file shape,
        // and an older build that meets the key ignores it (unknown key), exactly like every additive block before it.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InternetFilterBlock? InternetFilter = null);

    /// <summary>The persisted internet-filter block (plan internet-filter #161): <c>Mode</c> is the wire name
    /// (all|whitelist|blacklist — an absent key is off, so the block never carries "off"), <c>Domains</c> regexes and
    /// <c>Cidrs</c> IPv4 ranges; an empty list is written as no key. Loaded leniently (garbage mode reads as off),
    /// validated on write (one bad entry rejects the whole write).</summary>
    private sealed record InternetFilterBlock([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Domains,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Cidrs);

    /// <summary>The persisted exit-node block. Omitted from the file entirely when neither a default nor any rule nor any app
    /// assignment nor any off-list is set — pre-feature files (and machines that never configure this) keep their exact old shape.
    /// Plan static-exit-node-groups: the free-form <c>Groups</c>/<c>AppGroups</c> arrays are gone — rules name their gateway directly and
    /// apps ride flat <c>Apps</c> entries; the per-gateway switches are the two <c>*Off</c> gateway lists. A file still carrying the old
    /// keys loads through the rule entries' own gateways and the keys vanish on the next save (no migration — the house rule of #5).</summary>
    private sealed record ExitNodesBlock(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Default,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<ExitNodeRule>? Rules,
        // App assignments (plan static-exit-node-groups): one entry per app + its gateway; omitted while there are none.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<AppEntryDto?>? Apps = null,
        // The per-gateway switches (plan static-exit-node-groups): gateway ids whose section is off; omitted while empty.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? DomainGroupsOff = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? AppGroupsOff = null);

    /// <summary>One stored app assignment (plan static-exit-node-groups): <c>{ "App", "Gateway" }</c> — the app id (Android package /
    /// Linux desktop id) and the gateway its traffic leaves through (a node id, <c>local</c>, or <c>""</c> = follow the target).
    /// Every key nullable so a hand-edited entry missing a key still loads (leniently, see <see cref="ReadApps"/>).</summary>
    private sealed record AppEntryDto(string? App, string? Gateway);

    /// <summary>A group switch in its stored form (plan traffic-rules-switches): only an explicit off survives as <c>false</c>; on and
    /// absent are null, so an all-enabled profile never writes the field.</summary>
    private static bool? StoredEnabled(bool? enabled) => enabled == false ? false : null;

    /// <summary>The CIDRs that must bypass the tunnel (LAN, printer, NAS…). A missing/corrupt file falls back to
    /// <see cref="DefaultLan"/>; an explicit list — even empty ("route everything through the mesh") — is respected.</summary>
    public IReadOnlyList<string> LocalSubnets { get { lock (_gate) { return _localSubnets; } } }

    /// <summary>The LAN CIDRs this device advertises as reachable THROUGH its exit node (plan exit-node-lan-access): relayed to
    /// peers in the directory at registration so they can route per-subnet here. Sent only while the exit role is active — a saved
    /// list on a non-exit machine never leaves it. Empty = advertise nothing.</summary>
    public IReadOnlyList<string> AdvertisedSubnets { get { lock (_gate) { return _advertisedSubnets; } } }

    /// <summary>Bulk-replaces the advertised LAN list and persists it (the web UI's save path): every entry must be an acceptable
    /// IPv4 CIDR per <see cref="LanCidr"/> — a bad value is rejected with a clear error before anything reaches disk or the directory.
    /// Entries are normalized to their canonical form ("192.168.50.7/24" → "192.168.50.0/24") and deduped on it. Returns an error
    /// message, or null when persisted.</summary>
    public string? SetAdvertisedSubnets(IEnumerable<string>? subnets)
    {
        var clean = new List<string>();
        foreach (var raw in (subnets ?? []).Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            if (!LanCidr.TryParse(raw, out var parsed))
            {
                return $"'{raw}' is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'";
            }

            if (LanCidr.ValidatePolicy(parsed) is { } err)
            {
                return $"'{parsed.Cidr}': {err}";
            }

            if (!clean.Contains(parsed.Cidr))
            {
                clean.Add(parsed.Cidr); // canonical dedupe: host bits are masked off at parse time
            }
        }

        lock (_gate)
        {
            _advertisedSubnets = clean;
        }

        PersistLocked();
        return null;
    }

    /// <summary>The persisted default exit-node (fallback when no rule matches), or null = auto-pick as before this feature.</summary>
    public string? DefaultExitNodeId { get { lock (_gate) { return _defaultExitNode; } } }

    /// <summary>The per-domain rules in file order — first matching rule wins. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<ExitNodeRule> ExitRules { get { lock (_gate) { return _exitRules.ToList(); } } }

    /// <summary>Replaces the whole list and persists it. Entries are trimmed, empties dropped (a bad CIDR is kept —
    /// the kernel rejects it per-entry at connect time with a logged warning, same as before this setting moved).</summary>
    public void SetLocalSubnets(IEnumerable<string>? subnets)
    {
        var clean = new List<string>((subnets ?? []).Select(s => s.Trim()).Where(s => s.Length > 0));
        lock (_gate)
        {
            _localSubnets = clean;
        }

        PersistLocked();
    }

    /// <summary>Bulk-replaces the exit-node block (the CLI-friendly one-shot): validates every rule — patterns and gateways — so a bad
    /// edit never reaches disk or the live policy. Returns an error message or null when persisted.</summary>
    public string? SetExitNodes(string? defaultGateway, IEnumerable<ExitNodeRule> rules) =>
        MergeExitBlock(true, defaultGateway, (rules ?? []).ToList());

    /// <summary>Merges one exit-block write under the store lock: each non-null argument replaces its slot; a null keeps what is
    /// stored. The web PUT uses this so an ABSENT key never wipes a sibling slot — two overlapping partial saves cannot clobber each
    /// other (the merge happens inside the lock). Validation runs on the MERGED result, so an inconsistency introduced by any combination
    /// of slots is caught before anything reaches disk or the live policy. Plan static-exit-node-groups: <paramref name="rules"/> entries
    /// name their gateway directly (no group entity), <paramref name="domainGroupsOff"/> replaces the domain off-list,
    /// <paramref name="appGroups"/> is the app assignments COLLECTED PER GATEWAY (a present list replaces after
    /// <see cref="ValidateAppGroups"/> passed — <paramref name="requireAppGateway"/>: this host can pick a node per app, so every
    /// assignment must name a gateway), <paramref name="appGroupsOff"/> replaces the app off-list (it may name <c>""</c> — the
    /// follow-the-target bucket). A null list keeps its stored slot UNVALIDATED — a hand edit over the node limit must not block a
    /// domain-rules save. Plan traffic-rules-switches: <paramref name="appRulesEnabled"/> / <paramref name="domainRulesEnabled"/>
    /// set the section switches in the SAME validated write (null = keep the stored value) — a rejected write changes neither.
    /// EVERY slot is validated before any is written, so one error writes nothing.
    /// Returns an error message or null when persisted.</summary>
    public string? MergeExitBlock(bool setDefault, string? defaultGateway, List<ExitNodeRule>? rules,
        List<string>? domainGroupsOff = null, List<AppGroup>? appGroups = null, List<string>? appGroupsOff = null,
        bool requireAppGateway = false, bool? appRulesEnabled = null, bool? domainRulesEnabled = null)
    {
        lock (_gate)
        {
            var def = setDefault ? CleanId(defaultGateway) : _defaultExitNode; // absent key keeps the stored pick — an explicit null/"" still clears (the UI sends it to clear)
            // New rows arrive without an id (the UI mints nothing): give them one so remove-by-id stays unambiguous.
            var ruleList = rules is { } rl ? [.. rl.Select(r => r with { Id = string.IsNullOrWhiteSpace(r.Id) ? Guid.NewGuid().ToString("N") : r.Id.Trim(), Pattern = r.Pattern.Trim(), Gateway = (r.Gateway ?? "").Trim() })] : _exitRules.ToList();
            var domainOff = domainGroupsOff is { } doff ? CleanOffList(doff) : _domainGroupsOff;
            var appGroupList = appGroups is { } ag ? CleanAppGroups(ag) : _appGroups; // gateway + ids trimmed, empty ids dropped, same-gateway entries merged, Name := Gateway
            var appOff = appGroupsOff is { } aoff ? CleanOffList(aoff) : _appGroupsOff;

            // The stored default (when kept) is already clean — validate the raw incoming value only when it replaces.
            var err = setDefault ? Validate(defaultGateway, ruleList) : Validate(null, ruleList);
            if (err is null && appGroups is not null)
            {
                err = ValidateAppGroups(appGroupList, requireAppGateway);
            }

            if (err is not null)
            {
                return err;
            }

            _defaultExitNode = def;
            _exitRules = ruleList;
            _domainGroupsOff = domainOff;
            _appGroups = appGroupList;
            _appGroupsOff = appOff;
            if (appRulesEnabled is { } appOn)
            {
                _appRulesEnabled = appOn ? null : false;
            }

            if (domainRulesEnabled is { } domainOn)
            {
                _domainRulesEnabled = domainOn ? null : false;
            }

            PersistLocked();
            ApplyPolicyLocked(); // swap BEFORE returning: a packet racing this call already sees the new policy
        }
        return null;
    }

    /// <summary>Adds one rule for the given gateway (the CLI's path), inserting before <paramref name="beforeId"/> when given.
    /// The gateway names the static per-exit-node section the rule joins (plan static-exit-node-groups). Returns an
    /// error message or null when persisted.</summary>
    public string? AddExitRule(string gateway, string pattern, string? beforeId = null)
    {
        lock (_gate)
        {
            var rule = new ExitNodeRule(Guid.NewGuid().ToString("N"), pattern.Trim(), gateway.Trim());
            if (Validate(null, [rule]) is { } err)
            {
                return err;
            }

            var at = string.IsNullOrWhiteSpace(beforeId) ? _exitRules.Count : _exitRules.FindIndex(r => r.Id == beforeId);
            if (at < 0)
            {
                return $"no such rule id '{beforeId}'";
            }

            _exitRules.Insert(at, rule);
            PersistLocked();
            ApplyPolicyLocked(); // always compiled — every rule-applying (non-exit-node) session applies it
        }
        return null;
    }

    /// <summary>The outcome of one bulk add: an error message, how many rules were appended and how many input patterns were
    /// skipped because a rule with that exact pattern already exists (idempotent re-runs — plan exit-node-domain-capture).</summary>
    public sealed record AddExitRulesResult(string? Error, int Added, int Skipped);

    /// <summary>Bulk-adds rules for one gateway from a list of patterns (the CLI's capture import): validates EVERY pattern first, so
    /// bad input never reaches disk or the live policy; skips patterns an existing rule already carries verbatim; appends the
    /// rest in ONE validate+persist pass. Returns <see cref="AddExitRulesResult"/> — Error non-null means nothing was persisted.</summary>
    public AddExitRulesResult AddExitRules(string gateway, IEnumerable<string> patterns)
    {
        var clean = (patterns ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (clean.Count == 0)
        {
            return new("no domains to add — the capture list is empty", 0, 0);
        }

        lock (_gate)
        {
            if (Validate(null, clean.Select(p => new ExitNodeRule("", p, gateway.Trim())).ToList()) is { } err)
            {
                return new(err, 0, 0);
            }

            var added = 0;
            foreach (var pattern in clean.Distinct())
            {
                if (_exitRules.Any(r => r.Pattern == pattern))
                {
                    continue; // already covered — an identical re-run adds nothing
                }

                _exitRules.Add(new ExitNodeRule(Guid.NewGuid().ToString("N"), pattern, gateway.Trim()));
                added++;
            }
            var skipped = clean.Count - added;
            if (added > 0) { PersistLocked(); ApplyPolicyLocked(); } // always compiled — every rule-applying (non-exit-node) session applies it
            return new(null, added, skipped);
        }
    }

    /// <summary>Removes a rule by its id — or every rule with that exact pattern (the CLI form). True when anything was removed.</summary>
    public bool RemoveExitRule(string idOrPattern)
    {
        if (string.IsNullOrWhiteSpace(idOrPattern))
        {
            return false;
        }

        lock (_gate)
        {
            var key = idOrPattern.Trim();
            var before = _exitRules.Count;
            _exitRules.RemoveAll(r => r.Id == key || r.Pattern == key);
            if (_exitRules.Count == before)
            {
                return false;
            }

            PersistLocked();
            ApplyPolicyLocked();
            return true;
        }
    }

    /// <summary>Sets (or clears with null/empty) the persisted default exit-node. Returns an error message or null when persisted.</summary>
    public string? SetDefaultExitNode(string? nodeIdHex)
    {
        var err = Validate(nodeIdHex, []);
        if (err is not null)
        {
            return err;
        }

        lock (_gate)
        {
            _defaultExitNode = CleanId(nodeIdHex);
            PersistLocked();
            ApplyPolicyLocked();
        }
        return null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { _watcher?.Dispose(); } catch { /* shutting down anyway */ }
            _watcher = null;
        }
    }

    // ---- internals ------------------------------------------------------------------------

    /// <summary>Re-reads the file after an external edit (the watcher's debounced callback). A failed read — a partial
    /// write in flight, permissions — keeps the last good state.</summary>
    private void ReloadFromDisk()
    {
        lock (_gate)
        {
            MigrateLegacy(_path); // a hand edit can re-land the retired names — the migration rewrites them the same one-time way
            var fresh = TryLoadAll(_path);
            if (fresh is null)
            {
                return; // corrupt/partial — keep what we have
            }

            _localSubnets = fresh.Value.Subnets;
            _advertisedSubnets = fresh.Value.Advertised; // a hand edit / CLI write that drops the key clears it — same last-good-state rule as subnets themselves
            _observeDns = fresh.Value.Observe;
            _dnsMode = fresh.Value.Dns;         // a hand edit that drops the key resets to the default at the next connect
            _dnsProviders = fresh.Value.Providers;
            _transport = fresh.Value.Transport;   // likewise: a dropped key resets to udp at the next connect
            _direct = fresh.Value.Direct;         // plan lan-direct #178: a dropped key turns direct back on at the next connect
            _appGroups = fresh.Value.AppGroups;     // a hand edit that drops ExitNodes.Apps clears the app assignments (no app assigned)
            _defaultExitNode = fresh.Value.Default;
            _exitRules = fresh.Value.Rules;
            _domainGroupsOff = fresh.Value.DomainGroupsOff; // a hand edit / CLI write that drops the key turns every domain section back on — same last-good-state rule as rules themselves
            _appGroupsOff = fresh.Value.AppGroupsOff;       // likewise for the app sections
            _appRulesEnabled = fresh.Value.AppRulesEnabled;       // plan traffic-rules-switches: a hand edit / CLI write that drops the key turns the section back on
            _domainRulesEnabled = fresh.Value.DomainRulesEnabled; // likewise — re-applied into the policy just below
            _internetFilter = fresh.Value.InternetFilter;         // plan internet-filter #161: a hand edit / CLI write that drops the InternetFilter key turns the filter off — the swap just below applies it live
            ApplyPolicyLocked();
            ApplyFilterLocked();

            // Plan leak-guard-yields-this-device #172: an external edit that actually replaced the last-good state is a
            // settled change too — one Changed per settled reload (the early return above on a failed read fires nothing).
            Changed?.Invoke();
        }
    }

    /// <summary>The one-time dns-forwarding migration (plan dns-forwarding #135; issue #134 tracks deleting this method and
    /// <see cref="ClientDnsModes.TryParseMigrationAlias"/> — together they are the whole old-key tolerance): a routing.json
    /// still carrying <c>"DnsMode": "direct-doh"</c> and/or a <c>DohProviders</c> key is rewritten once with the new names —
    /// the mode through the migration alias, the list under its new key, entries verbatim — atomically (tmp + move, the
    /// <see cref="WriteFile"/> shape) before any parse reads it, so the first load sees the new shapes and every later load
    /// sees a file with no old names. A file without either marker is never touched; a corrupt/unreadable file migrates
    /// nothing (the load keeps its last-good rules), a failed rewrite leaves the old names to read as unknown (= defaults),
    /// exactly like any removed name would.</summary>
    private static void MigrateLegacy(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            if (JsonNode.Parse(File.ReadAllText(path))?.AsObject() is not { } root)
            {
                return;
            }

            var legacyMode = root["DnsMode"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : null;
            ClientDnsMode? mapped = ClientDnsModes.TryParseMigrationAlias(legacyMode);
            var needsMode = mapped is not null;
            var needsList = root["DohProviders"] is not null;
            if (!needsMode && !needsList)
            {
                return;
            }

            if (needsList)
            {
                root["DnsProviders"] = root["DohProviders"]!.DeepClone(); // key rename only — entries survive verbatim for the load filter
                root.Remove("DohProviders");
            }

            if (needsMode)
            {
                root["DnsMode"] = mapped!.Value.ToWire();
            }

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString());
            File.Move(tmp, path, overwrite: true);
            AppLog.Info("routing.json migrated to dns-forwarding names (#134 tracks removing the migration)");
        }
        catch (Exception) { /* corrupt or unwritable — nothing to migrate; the caller's load applies its last-good rules */ }
    }

    /// <summary>Null on read/parse failure (the caller keeps what it has); a missing file reseeds the defaults. Absent or
    /// unknown keys fall back to their defaults (no apps → an empty assignment list; a file still carrying the retired
    /// <c>Groups</c>/<c>AppGroups</c> keys simply has those keys ignored — plan static-exit-node-groups, no migration). DNS values are
    /// normalized here: an unknown mode or an unresolvable provider from a hand edit reads as null (= the defaults), so garbage never
    /// reaches connect. App assignments (<see cref="ReadApps"/>): <c>ExitNodes.Apps</c> + <c>ExitNodes.AppGroupsOff</c>, none when absent.
    /// The switches (plan traffic-rules-switches) load normalized: a section key reads as off only when it is <c>false</c>.</summary>
    private static (List<string> Subnets, List<string> Advertised, bool? Observe, string? Dns, List<string>? Providers, string? Default, List<ExitNodeRule> Rules, List<string> DomainGroupsOff, string? Transport, string? Direct, List<AppGroup> AppGroups, List<string> AppGroupsOff, bool? AppRulesEnabled, bool? DomainRulesEnabled, InternetFilter InternetFilter)? TryLoadAll(string path)
    {
        if (!File.Exists(path))
        {
            return ([DefaultLan], [], null, null, null, null, [], [], null, null, [], [], null, null, InternetFilter.Off);
        }

        try
        {
            var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path));
            // Trim on read so a hand-edited file with stray whitespace still validates at the next save; empties drop out.
            return (shape?.LocalSubnets is not null ? new List<string>(shape.LocalSubnets) : [DefaultLan],
                shape?.AdvertisedSubnets is { } adv ? [.. adv.Select(s => s.Trim()).Where(s => s.Length > 0)] : [],
                shape?.ObserveDns,
                ClientDnsModes.TryParse(shape?.DnsMode)?.ToWire(),
                shape?.DnsProviders is { } dpl // ordered, entries trimmed; an unresolvable entry drops out (garbage reads as the defaults, like the old scalar did); an empty surviving list stays EMPTY (a configured choice, plan dns-doh-failover-cache)
                    ? [.. dpl.Select(x => (x ?? "").Trim()).Where(x => IdNet.Core.Dns.DnsForwarderGrammar.IsEntry(x))] // presets, https URLs and plain IPv4[:port] survive; a hostname does not (plan dns-forwarding #135)
                    : null,
                CleanId(shape?.ExitNodes?.Default),
                // Every stored rule is read — a rule names its gateway directly (plan static-exit-node-groups); a legacy `Group` key on a row is an unknown key, ignored.
                shape?.ExitNodes?.Rules is { } rules && rules.Count > 0 ? new List<ExitNodeRule>(rules.Where(r => r is not null)) : [],
                ReadOffList(shape?.ExitNodes?.DomainGroupsOff),
                // Normalized like the DNS keys: only an explicit tcp survives; udp or an unknown value reads as null (= udp).
                ParseTransport(shape?.Transport) == DataTransport.Tcp ? "tcp" : null,
                // LAN direct (plan lan-direct #178): only an explicit "off" survives; lan or garbage reads as null (= on).
                string.Equals(shape?.Direct?.Trim(), "off", StringComparison.OrdinalIgnoreCase) ? "off" : null,
                // App assignments (plan static-exit-node-groups): ExitNodes.Apps is the truth, AppGroupsOff the per-gateway switch; absent = none.
                ReadApps(shape?.ExitNodes?.Apps),
                ReadOffList(shape?.ExitNodes?.AppGroupsOff),
                // Section switches (plan traffic-rules-switches): only an explicit false is off; true is normalized to "no key".
                StoredEnabled(shape?.AppRulesEnabled),
                StoredEnabled(shape?.DomainRulesEnabled),
                // Internet filter (plan internet-filter #161): absent key / unknown mode reads as off; entries trimmed, empties dropped.
                ReadFilter(shape?.InternetFilter));
        }
        catch (Exception) { return null; } // corrupt/partial/unreadable — the caller keeps what it has
    }

    /// <summary>Load with defaults on any failure — first start.</summary>
    private static (List<string>, List<string>, bool?, string?, List<string>?, string?, List<ExitNodeRule>, List<string>, string?, string?, List<AppGroup>, List<string>, bool?, bool?, InternetFilter) LoadAll(string path) => TryLoadAll(path) ?? ([DefaultLan], [], null, null, null, null, [], [], null, null, [], [], null, null, InternetFilter.Off);

    /// <summary>A gateway off-list as loaded (plan static-exit-node-groups): entries trimmed, deduped ordinally; <c>""</c> (the
    /// follow-the-target bucket) is a legitimate member. Absent → none.</summary>
    private static List<string> ReadOffList(List<string>? stored) => stored is null ? [] : CleanOffList(stored);

    /// <summary>The internet filter as loaded (plan internet-filter #161), read LENIENTLY like every other key: an absent
    /// block or an unrecognized mode reads as off (with the lists then irrelevant, dropped), entries are trimmed and
    /// empties dropped — a hand-edited bad regex/CIDR survives the load untouched (the compiled policy skips what it
    /// cannot compile); only WRITES validate.</summary>
    private static InternetFilter ReadFilter(InternetFilterBlock? stored)
    {
        if (stored is null)
        {
            return InternetFilter.Off;
        }

        var mode = InternetFilterModes.TryParse(stored.Mode) ?? InternetFilterMode.Off;
        if (mode == InternetFilterMode.Off)
        {
            return InternetFilter.Off;
        }

        var domains = stored.Domains is { } d ? new List<string>(d.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0)) : [];
        var cidrs = stored.Cidrs is { } c ? new List<string>(c.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0)) : [];
        return new InternetFilter(mode, domains, cidrs);
    }

    /// <summary>An incoming off-list in its stored form: entries trimmed, deduped ordinally, order kept; nulls dropped. A whole-list
    /// replace — the caller sends the section switches it knows about, so no merge per entry is needed.</summary>
    private static List<string> CleanOffList(IEnumerable<string?> off)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. off.Where(s => s is not null).Select(s => s!.Trim()).Where(seen.Add)];
    }

    /// <summary>The app assignments as loaded (plan static-exit-node-groups), COLLECTED PER GATEWAY in first-seen order. <paramref
    /// name="stored"/> (<c>ExitNodes.Apps</c>) present → the truth, read leniently: gateway and app ids trimmed, entries with an empty
    /// app id dropped; an app assigned a second time keeps its first gateway (warned). A hand edit naming more than
    /// <see cref="MaxAppExitNodes"/> nodes loads as is (only writes are validated). Absent → none.</summary>
    private static List<AppGroup> ReadApps(List<AppEntryDto?>? stored)
    {
        if (stored is null)
        {
            return [];
        }

        var byGateway = new List<AppGroup>();
        var at = new Dictionary<string, int>(StringComparer.Ordinal); // gateway → index in byGateway
        var owners = new Dictionary<string, string>(StringComparer.Ordinal); // app id → the gateway that keeps it
        foreach (var dto in stored.Where(d => d is not null))
        {
            var gateway = (dto!.Gateway ?? "").Trim();
            foreach (var app in CleanApps([dto.App]))
            {
                if (owners.TryGetValue(app, out var first))
                {
                    if (first != gateway)
                    {
                        AppLog.Warn($"routing.json: app “{app}” is assigned to two gateways: “{first}” and “{gateway}” — keeping “{first}”");
                    }

                    continue; // a repeat (inside one gateway silently, across gateways warned) keeps its first assignment
                }

                owners[app] = gateway;
                if (!at.TryGetValue(gateway, out var i))
                {
                    at[gateway] = i = byGateway.Count;
                    byGateway.Add(new AppGroup(gateway, gateway, []));
                }

                byGateway[i] = byGateway[i] with { Apps = [.. byGateway[i].Apps, app] };
            }
        }

        return byGateway;
    }

    /// <summary>Atomic tmp+move so an external reader (the CLI, a hand edit) never sees a half-written file.</summary>
    private void PersistLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            FileShape shape;
            lock (_gate) // re-entrant for the callers already holding it; SetLocalSubnets/SetAdvertisedSubnets persist after releasing it
            {
                shape = new FileShape(new List<string>(_localSubnets), _advertisedSubnets.Count > 0 ? [.. _advertisedSubnets] : null, _observeDns, _dnsMode, _dnsProviders is { Count: > 0 } dp ? [.. dp] : _dnsProviders is { Count: 0 } ? [] : null, BuildBlock(_defaultExitNode, _exitRules, _appGroups, _domainGroupsOff, _appGroupsOff), _transport, _direct,
                    _appRulesEnabled, _domainRulesEnabled, BuildFilterBlock(_internetFilter));
            }

            WriteFile(_path, shape);
        }
        catch (Exception) { /* disk problem — memory stays authoritative; the next save retries */ }

        // Plan leak-guard-yields-this-device #172: the one event choke point for in-process changes — every persisting
        // setter funnels here, fired after the state settled regardless of whether the disk write succeeded
        // (memory is authoritative; a subscriber reacts to the intent, not to the disk).
        Changed?.Invoke();
    }

    // An empty off-list or app list serializes as NO key (WhenWritingNull on the property takes an actual null) — a file without them stays minimal.
    private static ExitNodesBlock? BuildBlock(string? defaultGateway, IReadOnlyList<ExitNodeRule> rules, IReadOnlyList<AppGroup> appGroups, IReadOnlyList<string> domainOff, IReadOnlyList<string> appOff) =>
        string.IsNullOrEmpty(defaultGateway) && rules.Count == 0 && appGroups.Count == 0 && domainOff.Count == 0 && appOff.Count == 0 ? null
            : new ExitNodesBlock(CleanId(defaultGateway), [.. rules],
                appGroups.Count > 0 ? [.. appGroups.SelectMany(g => g.Apps.Select(a => new AppEntryDto(a, g.Gateway)))] : null,
                domainOff.Count > 0 ? [.. domainOff] : null,
                appOff.Count > 0 ? [.. appOff] : null);

    // The internet filter (plan internet-filter #161): off serializes as NO key at all — the exact pre-feature file shape; empty lists drop their keys.
    private static InternetFilterBlock? BuildFilterBlock(InternetFilter filter) =>
        filter.Mode == InternetFilterMode.Off ? null
            : new InternetFilterBlock(filter.Mode.ToWire(),
                filter.Domains.Count > 0 ? [.. filter.Domains] : null,
                filter.Cidrs.Count > 0 ? [.. filter.Cidrs] : null);

    /// <summary>The one writer: tmp+move (rename is atomic on POSIX) + the conventional 0600 mode.</summary>
    private static void WriteFile(string path, FileShape shape)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(shape));
        File.Move(tmp, path, overwrite: true);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try { System.IO.File.SetUnixFileMode(path, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite); } catch { /* best effort */ }
        }
    }

    /// <summary>Save-time validation: patterns must be non-empty, within the length cap and compilable; gateways must
    /// not be empty. Node ids cannot be checked against a live mesh here (the client may be offline), so "unknown" is
    /// enforced as "non-empty" — an id that names no gateway simply never matches one at pick time. Plan static-exit-node-groups:
    /// there is no group entity to resolve anymore — every rule names its gateway directly.</summary>
    internal static string? Validate(string? defaultGateway, IReadOnlyList<ExitNodeRule> rules)
    {
        if (defaultGateway is not null && CleanId(defaultGateway) is null)
        {
            return "the default exit-node must be a non-empty node id";
        }

        for (var i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (ValidatePattern(r?.Pattern ?? "") is { } perr)
            {
                return $"rule #{i + 1}: {perr}";
            }

            if ((r?.Gateway.Trim() ?? "").Length == 0)
            {
                return $"rule #{i + 1}: the gateway must be a non-empty node id";
            }
        }
        return null;
    }

    /// <summary>One rule pattern's shape check, shared by the save-time <see cref="Validate"/> and the web API's dry-run
    /// <c>POST /api/routing/check</c>: the trimmed pattern must be non-empty, within the length cap and compile with the
    /// policy's options. Returns null when valid, otherwise the error message (without the "rule #N:" prefix).</summary>
    internal static string? ValidatePattern(string pattern)
    {
        pattern = (pattern ?? "").Trim();
        if (pattern.Length == 0)
        {
            return "the pattern must not be empty";
        }

        if (pattern.Length > MaxPatternLength)
        {
            return $"the pattern is longer than {MaxPatternLength} characters";
        }

        try { new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
        catch (ArgumentException ex) { return $"bad regex '{pattern}': {ex.Message}"; }
        return null;
    }

    /// <summary>An incoming app-assignment list in its stored form (plan static-exit-node-groups): the caller's entries are COLLECTED
    /// PER GATEWAY — same-gateway entries merge in order, <c>Name</c> becomes the gateway, the caller's name/switch are ignored (the off
    /// switch is the <c>AppGroupsOff</c> list), app ids are cleaned like <see cref="CleanApps"/>. An app listed by two gateways is left
    /// for <see cref="ValidateAppGroups"/> to reject.</summary>
    private static List<AppGroup> CleanAppGroups(IEnumerable<AppGroup> groups)
    {
        var byGateway = new List<AppGroup>();
        var at = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var g in groups)
        {
            var gateway = (g.Gateway ?? "").Trim();
            if (!at.TryGetValue(gateway, out var i))
            {
                at[gateway] = i = byGateway.Count;
                byGateway.Add(new AppGroup(gateway, gateway, []));
            }

            byGateway[i] = byGateway[i] with { Apps = [.. byGateway[i].Apps, .. CleanApps(g.Apps)] };
        }

        return [.. byGateway.Where(g => g.Apps.Count > 0)]; // an empty section stores nothing — there is no assignment to keep (plan static-exit-node-groups)
    }

    /// <summary>Save-time validation of a whole (cleaned) app-assignment list (plan static-exit-node-groups): every app in at most one
    /// gateway; with <paramref name="requireGateway"/> (the host can pick a node per app) every gateway set — a node id or <c>local</c>,
    /// while the <c>""</c> follow-the-target bucket is for hosts that cannot pick; at most <see cref="MaxAppExitNodes"/> distinct node
    /// gateways across all assignments (<c>local</c> and <c>""</c> do not count). Gateways without apps are fine (a switched-off or
    /// not-yet-filled static section). Returns the first error, or null.</summary>
    private static string? ValidateAppGroups(IReadOnlyList<AppGroup> groups, bool requireGateway)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal); // app id → the earlier gateway listing it
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (requireGateway && g.Gateway.Length == 0 && g.Apps.Count > 0)
            {
                return $"app “{g.Apps[0]}” needs an exit node or this device — this host picks a node per app, so there is no follow-the-target section";
            }

            foreach (var app in g.Apps)
            {
                if (owners.TryGetValue(app, out var first))
                {
                    return $"app “{app}” is assigned to two gateways: “{first}” and “{g.Name}”";
                }

                owners[app] = g.Name;
            }

            if (g.Gateway.Length > 0 && g.Gateway != Gateway.Local)
            {
                nodes.Add(g.Gateway);
            }
        }

        return nodes.Count > MaxAppExitNodes ? $"app assignments can use at most {MaxAppExitNodes} different exit nodes (found {nodes.Count})" : null;
    }

    private static string? CleanId(string? nodeIdHex) =>
        nodeIdHex is { Length: > 0 } ? (nodeIdHex.Trim().Length > 0 ? nodeIdHex.Trim() : null) : null;

    private void StartWatcher()
    {
        var dir = Path.GetDirectoryName(_path);
        if (dir is null || !Directory.Exists(dir))
        {
            return; // nothing to watch yet — saves create it, and a later reload picks up external edits anyway
        }

        try
        {
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(_path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
            };
            // All three: editors write in place (Changed), create the file fresh (Created), or save via temp+rename —
            // which is also how THIS store persists, so Renamed must be watched to survive our own writes.
            _watcher.Changed += OnFileEvent;
            _watcher.Created += OnFileEvent;
            _watcher.Renamed += OnFileEvent;
            _watcher.EnableRaisingEvents = true;
        }
        catch { /* watching is best-effort — the settings still apply, they just need a reconnect to pick up external edits */ }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e) =>
        // Debounce: one save fires several events (and our own atomic move fires Renamed+Created); settle before re-reading.
        _ = Task.Delay(TimeSpan.FromMilliseconds(150)).ContinueWith(_ => ReloadFromDisk());
}
