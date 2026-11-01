using System.Text.Json;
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
/// the machine-wide DNS egress choice (<see cref="DnsMode"/> + <see cref="DohProvider"/>, plan dns-two-mode-unification —
/// one for every profile, applied at connect time), the route mode (<see cref="RouteMode"/>, plan route-mode-selector —
/// full/mesh since plan full-tunnel-app-domain-rules, applied at connect time; <see cref="MeshOnly"/> is derived from it) and the per-domain exit-node routing block (<see cref="ExitRules"/> +
/// <see cref="DefaultExitNodeId"/>, plan exit-node-domain-rules; the app groups <see cref="AppGroups"/> ride in it since plan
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
    private string? _dohProvider; // null = never set — reads as the default preset; preset name or http(s) URL, validated on load/save
    private string? _defaultExitNode;
    private List<ExitNodeRule> _exitRules;
    private List<ExitNodeGroup> _exitGroups;
    private string? _transport; // null = never set (pre-feature file) or set back to udp — treated as udp; only an explicit "tcp" lands in the file (plan tcp-data-transport)
    private RouteMode? _routeMode; // plan route-mode-selector: the mode as stored in the file — null = no key (full, which is written as no key). A present but unknown value loads as Mesh
    private string? _warnedRouteMode; // plan full-tunnel-app-domain-rules: the unknown stored value already warned about — one warning per distinct value, not one per watcher event
    private List<AppGroup> _appGroups; // plan traffic-rules-app-groups: the app groups in file order (ExitNodes.AppGroups) — the truth for selected apps. Empty = no app selected; only a non-empty list lands in the file, so files without apps keep their exact old shape.
    private bool? _appRulesEnabled;    // plan traffic-rules-switches: the App rules section switch — null = on (missing key), false = off; only false lands in the file
    private bool? _domainRulesEnabled; // plan traffic-rules-switches: the Domain rules section switch — same encoding
    private FileSystemWatcher? _watcher;

    /// <summary>The default LAN — the seed value profiles used to carry, so a fresh install behaves exactly as before.</summary>
    public const string DefaultLan = "192.168.1.0/24";

    /// <summary>User-local ReDoS guard: patterns longer than this are rejected at save (plan exit-node-domain-rules).</summary>
    public const int MaxPatternLength = 512;

    /// <summary>Group names are short labels ("Youtube Video") — capped so a typo cannot bloat the file (plan exit-node-rule-groups).</summary>
    public const int MaxGroupNameLength = 64;

    /// <summary>The most distinct exit nodes all app groups together may name (plan traffic-rules-app-groups): Linux carries an app's
    /// node in one of 8 SNAT port-range slots. "This device" (<c>local</c>) and not chosen (<c>""</c>) do not count.</summary>
    public const int MaxAppExitNodes = 8;

    public static string DefaultPath => ConfigPaths.File("routing.json");

    /// <summary>The live compiled policy handed to every session the engine starts — the TUN path reads it on every
    /// packet, so a hot reload takes effect without reconnect (same shared-object pattern as AccessRuleStore).</summary>
    public ExitRoutingPolicy Policy { get; } = new();

    public RoutingSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(_path);
        if (dir is not null)
        {
            try { Directory.CreateDirectory(dir); } catch { /* unwritable home — memory still works */ }
        }

        (_localSubnets, _advertisedSubnets, _observeDns, _dnsMode, _dohProvider, _defaultExitNode, _exitRules, _exitGroups, _transport, _appGroups, _routeMode, _appRulesEnabled, _domainRulesEnabled) = LoadAll(_path, WarnUnknownRouteMode); // a corrupt file reseeds defaults rather than crashing the client
        ApplyPolicyLocked();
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
    /// keeps every app group stored, listed and editable (<see cref="AppGroups"/>), but none applies: <see cref="ActiveAppGroups"/> is
    /// empty, so every app routes as if it were in no group.</summary>
    public bool AppRulesEnabled { get { lock (_gate) { return _appRulesEnabled != false; } } }

    /// <summary>The Domain rules section switch (plan traffic-rules-switches; key <c>DomainRulesEnabled</c>, a missing key reads as on).
    /// Off keeps every rule and group stored, but none is compiled into the shared <see cref="Policy"/>: no rule matches and the rules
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

    /// <summary>Where this machine's foreign-name lookups go while connected (plan dns-two-mode-unification): one
    /// machine-wide choice for every profile, applied at connect time (no mid-session hot-swap — a live session keeps
    /// the mode it connected with). A never-set key reads as the default (<see cref="ClientDnsModes.Default"/>, system);
    /// an unparseable hand edit — and a stored removed name (tunnel-doh/gateway) — reads as the default too. Wire
    /// names: direct-doh | system (the provider is not required for system; whatever is stored is kept).</summary>
    public ClientDnsMode DnsMode { get { lock (_gate) { return ClientDnsModes.ParseOrDefault(_dnsMode); } } }

    /// <summary>The DoH provider for the doh modes: a preset name (<see cref="DohProviders.PresetNames"/>) or an http(s)
    /// URL. A never-set key reads as <see cref="DohProviders.DefaultPreset"/>.</summary>
    public string DohProvider { get { lock (_gate) { return _dohProvider ?? DohProviders.DefaultPreset; } } }

    /// <summary>Merges one DNS-egress write (the web PUT's path): each non-null argument replaces its slot, a null keeps
    /// what is stored; a present-but-blank provider resets to the default preset. BOTH values are validated before
    /// anything is written, so a rejected edit never leaves a half-applied state on disk or in memory. The policy is
    /// not touched — the choice applies at connect time only. Returns an error message, or null when persisted.</summary>
    public string? SetDns(string? dnsMode, string? dohProvider)
    {
        ClientDnsMode? mode = null;
        if (dnsMode is not null)
        {
            mode = ClientDnsModes.TryParse(dnsMode);
            if (mode is null)
            {
                return $"unknown DNS mode '{dnsMode.Trim()}' — use direct-doh or system";
            }
        }
        string? provider = null;
        if (dohProvider is not null)
        {
            provider = dohProvider.Trim();
            if (provider.Length == 0)
            {
                provider = DohProviders.DefaultPreset; // an explicit blank resets to the default
            }
            else if (DohProviders.Resolve(provider) is null)
            {
                return $"unknown DoH provider '{provider}' — use {string.Join(", ", DohProviders.PresetNames)} or an https URL";
            }
        }

        lock (_gate)
        {
            if (mode is not null)
            {
                _dnsMode = mode.Value.ToWire(); // normalized: a tolerant input (" Tunnel-DOH ") lands canonical
            }

            if (provider is not null)
            {
                _dohProvider = provider;
            }

            PersistLocked();
        }
        return null;
    }

    /// <summary>Whether connecting joins the mesh only (plan mesh-only-mode) — <see cref="RouteMode"/> is <see cref="RouteMode.Mesh"/>:
    /// reach peers by their overlay IPs only — no default route, no carve-in routes, no system DNS redirection; everything else on
    /// the host stays untouched. One machine-wide choice for every profile, applied at CONNECT time only — hot-reloaded into memory
    /// when the file is edited externally, but a live session keeps the mode it connected with (no mid-session hot-swap, same rule
    /// as <see cref="DnsMode"/>).</summary>
    public bool MeshOnly => RouteMode == RouteMode.Mesh;

    /// <summary>The route mode for the next connect (plan route-mode-selector): the stored <c>RouteMode</c> key; a missing key reads
    /// as <see cref="RouteMode.Full"/>. A present but unknown value reads as <see cref="RouteMode.Mesh"/> with one warning, and the
    /// next save rewrites it canonically. Connect-time only, like <see cref="MeshOnly"/>.</summary>
    public RouteMode RouteMode { get { lock (_gate) { return RouteModeLocked(); } } }

    /// <summary>Sets the route mode and persists it. Switching never clears what full tunnel applies — the app list, rules, groups
    /// and the default exit-node all stay stored. No policy re-apply: the value shapes the next connect only.
    /// Returns an error message for an undefined value, or null when persisted.</summary>
    public string? SetRouteMode(RouteMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            return $"unknown route mode '{(int)mode}' — use {RouteModes.Names}";
        }

        lock (_gate)
        {
            _routeMode = mode;
            PersistLocked();
        }
        return null;
    }

    /// <summary>The by-name form for the API/CLI: <c>full | mesh</c> (trimmed, case-insensitive); anything else is rejected with
    /// <see cref="UnknownRouteModeError"/> before anything is written. Returns an error message, or null when persisted.</summary>
    public string? SetRouteMode(string? mode) =>
        RouteModes.Parse(mode) is { } parsed ? SetRouteMode(parsed) : UnknownRouteModeError(mode);

    /// <summary>The rejection text for an unknown route-mode name — shared with the web API.</summary>
    public static string UnknownRouteModeError(string? mode) => $"unknown route mode '{mode?.Trim()}' — use {RouteModes.Names}";

    private RouteMode RouteModeLocked() => _routeMode ?? RouteMode.Full;

    /// <summary>The file projection of the mode, run by every save: full is written as NO key, mesh as <c>"mesh"</c>. A loaded
    /// unknown value (already read as mesh) is thereby rewritten canonically. Memory mirrors the file.</summary>
    private string? RouteModeForFileLocked()
    {
        var mesh = RouteModeLocked() == RouteMode.Mesh;
        _routeMode = mesh ? RouteMode.Mesh : null;
        return mesh ? RouteModes.Mesh : null;
    }

    /// <summary>The one warning for a stored route mode this build does not know — logged once per distinct value (the constructor
    /// and every watcher reload report here; a valid or absent value, reported as null, re-arms it).</summary>
    private void WarnUnknownRouteMode(string? raw)
    {
        lock (_gate)
        {
            if (raw is null)
            {
                _warnedRouteMode = null;
                return;
            }

            if (raw == _warnedRouteMode)
            {
                return;
            }

            _warnedRouteMode = raw;
        }

        AppLog.Warn($"routing.json: unknown route mode '{raw}' — reading it as mesh only; pick Full tunnel to route internet traffic");
    }

    /// <summary>The stored <c>RouteMode</c> key as loaded: absent → null (full); a known name → that mode; anything else present →
    /// <see cref="RouteMode.Mesh"/>, reported through <paramref name="onUnknown"/> (which gets null for a valid or absent value).</summary>
    private static RouteMode? ReadRouteMode(string? raw, Action<string?>? onUnknown)
    {
        if (raw is null)
        {
            onUnknown?.Invoke(null);
            return null;
        }

        var parsed = RouteModes.Parse(raw);
        onUnknown?.Invoke(parsed is null ? raw.Trim() : null);
        return parsed ?? RouteMode.Mesh;
    }

    /// <summary>The data-plane transport for the next connect (plan tcp-data-transport): <see cref="DataTransport.Udp"/>
    /// (every frame as a UDP datagram to the server relay) or <see cref="DataTransport.Tcp"/> (every frame over one TCP
    /// data-link to the coordination server). One machine-wide choice, applied at CONNECT time only — a live session keeps
    /// the transport it connected with. A missing key (pre-feature files) or an unrecognized hand edit reads as udp.</summary>
    public DataTransport Transport { get { lock (_gate) { return ParseTransport(_transport) ?? DataTransport.Udp; } } }

    /// <summary>Sets the transport (<c>udp</c> | <c>tcp</c>, case-insensitive) and persists it. Only an explicit tcp lands in
    /// the file — udp removes the key, so a machine that never switches keeps the exact old file shape. No policy re-apply:
    /// the value shapes the next connect only (like <see cref="SetRouteMode(RouteMode)"/>). Returns an error message, or null when persisted.</summary>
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

    /// <summary>The app groups in file order (plan traffic-rules-app-groups): a name, ONE gateway — a node id, <c>local</c> (this
    /// device: the members stay outside the tunnel) or <c>""</c> (not chosen: the members use the tunnel and follow the Connection
    /// page target) — and the member apps (Android package names / Linux desktop ids), each in at most one group. Stored as
    /// <c>ExitNodes.AppGroups</c>. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<AppGroup> AppGroups { get { lock (_gate) { return _appGroups.ToList(); } } }

    /// <summary>The apps that use the tunnel (plan traffic-rules-app-groups): the members of every group whose gateway is not
    /// <c>local</c> — a node or not chosen — in group order: the per-app tunnel allowlist (EMPTY means no app is selected). Android
    /// bakes it into every <c>VpnService.Builder.Establish()</c> via <c>AddAllowedApplication</c>; Linux marks these apps' cgroup
    /// scopes. Connect-time only: like <see cref="RouteMode"/>, edits shape the NEXT connect, not the live session.</summary>
    public IReadOnlyList<string> TunnelApps { get { lock (_gate) { return TunnelAppsOf(_appGroups); } } }

    /// <summary>The apps of "this device" groups (plan traffic-rules-app-groups, gateway <c>local</c>): they leave outside the tunnel.</summary>
    public IReadOnlyList<string> LocalApps { get { lock (_gate) { return [.. _appGroups.Where(g => g.Gateway == Gateway.Local).SelectMany(g => g.Apps)]; } } }

    /// <summary>The app groups that APPLY (plan traffic-rules-switches): the enabled groups while the App rules section is on, none
    /// while it is off — what every routing-deciding reader uses (<c>DesktopApp.SessionAppRoutes</c> and the connect-time helpers),
    /// so the apps of a switched-off group route as if they were in no group. <see cref="AppGroups"/> / <see cref="TunnelApps"/> /
    /// <see cref="LocalApps"/> stay the STORED values the API and the UI edit. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<AppGroup> ActiveAppGroups { get { lock (_gate) { return ActiveAppGroupsOf(_appGroups, _appRulesEnabled); } } }

    /// <summary>The tunnel apps of <see cref="ActiveAppGroups"/> (plan traffic-rules-switches): what the connect-time "any app uses the
    /// tunnel" decisions read.</summary>
    public IReadOnlyList<string> ActiveTunnelApps { get { lock (_gate) { return TunnelAppsOf(ActiveAppGroupsOf(_appGroups, _appRulesEnabled)); } } }

    /// <summary>The applying subset of <paramref name="groups"/> (plan traffic-rules-switches): none while the section switch
    /// <paramref name="sectionEnabled"/> is off (<c>false</c>; null = on), else the groups whose own switch is on, in file order.</summary>
    private static List<AppGroup> ActiveAppGroupsOf(IReadOnlyList<AppGroup> groups, bool? sectionEnabled) =>
        sectionEnabled == false ? [] : [.. groups.Where(g => g.IsEnabled)];

    /// <summary>The tunnel apps of <paramref name="groups"/>: every member of a group whose gateway is not <c>local</c>, in group order.</summary>
    private static List<string> TunnelAppsOf(IReadOnlyList<AppGroup> groups) => [.. groups.Where(g => g.Gateway != Gateway.Local).SelectMany(g => g.Apps)];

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

    /// <summary>Swaps the shared policy to match current state: stored default + APPLIED rules. A rule is applied only while its group resolves against the store's groups (case-insensitive) — a hand-edited ref naming no stored group stays persisted and listed but is never compiled into the live policy (plan exit-rules-mandatory-groups-collapse). The
    /// observation wish is "≥1 APPLIED rule OR observe flag" — so a bare observe-on with zero applied rules still turns on the
    /// plumbing while expressing NO routing opinion at all. Called with <c>_gate</c> held from every mutation and reload.
    /// Plan route-mode-selector: the policy is ALWAYS built; the Engine decides per session (only a domain-routing session applies it).
    /// Plan traffic-rules-switches: the Domain rules switch (<see cref="DomainRulesEnabled"/>) does gate it — off applies no rule at
    /// all (so the observation wish comes from <see cref="ObserveDns"/> alone) while the <c>Default</c> stays; a disabled group's rules
    /// are skipped by <see cref="AppliedRules"/>.</summary>
    private void ApplyPolicyLocked()
    {
        // Rows with a dangling group ref (hand-edited) and rows of switched-off groups stay in _exitRules untouched — they just never reach the policy, and observation follows the APPLIED count.
        var applied = _domainRulesEnabled != false ? AppliedRules(_exitRules, _exitGroups) : [];
        Policy.Set(_defaultExitNode, applied, applied.Count > 0 || _observeDns == true);
    }

    /// <summary>The rules that actually compile into the policy: those whose group ref resolves against <paramref name="groups"/>
    /// (trimmed, case-insensitive) to a group that is switched on (plan traffic-rules-switches — a repeated name resolves to its first
    /// group, like a load keeps the first). Used by <see cref="ApplyPolicyLocked"/> only.</summary>
    private static List<ExitNodeRule> AppliedRules(IReadOnlyList<ExitNodeRule> rules, IReadOnlyList<ExitNodeGroup> groups)
    {
        var enabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
        {
            enabled.TryAdd(g.Name.Trim(), g.IsEnabled);
        }

        return rules.Where(r => { var group = (r.Group ?? "").Trim(); return group.Length > 0 && enabled.TryGetValue(group, out var on) && on; }).ToList();
    }

    private sealed record FileShape(
        List<string>? LocalSubnets,
        // Omitted from the file entirely when empty — non-exit machines (and pre-feature files) keep their exact old shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? AdvertisedSubnets,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ObserveDns,
        // DNS egress (plan client-dns-modes): omitted while never set, so a pre-move file keeps its exact old shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DnsMode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DohProvider,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExitNodesBlock? ExitNodes,
        // Data-plane transport (plan tcp-data-transport): omitted unless tcp — a machine that never switches keeps the exact old file shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Transport = null,
        // Route mode (plan route-mode-selector): a wire name; omitted for full.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RouteMode = null,
        // Section switches (plan traffic-rules-switches): written only when off (false) — on is NO key, so every pre-feature and
        // all-on file keeps its exact shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AppRulesEnabled = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DomainRulesEnabled = null);

    /// <summary>The persisted exit-node block. Omitted from the file entirely when neither a default nor any rule nor any
    /// group nor any app group is set — pre-feature files (and machines that never configure this) keep their exact old shape.</summary>
    private sealed record ExitNodesBlock(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Default,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<ExitNodeGroup>? Groups,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<ExitNodeRule>? Rules,
        // App groups (plan traffic-rules-app-groups): omitted while there are none — a file without app groups keeps its exact old shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<AppGroupDto?>? AppGroups = null);

    /// <summary>One stored app group (plan traffic-rules-app-groups): <c>{ "Name", "Gateway", "Apps": [...] }</c>. Every member is
    /// nullable so a hand-edited entry missing a key still loads (leniently, see <see cref="ReadAppGroups"/>). <c>Enabled</c> (plan
    /// traffic-rules-switches) is written only as <c>false</c> — an enabled group keeps its exact pre-feature shape.</summary>
    private sealed record AppGroupDto(string? Name, string? Gateway, List<string?>? Apps,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled = null);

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

    /// <summary>The named rule groups in file order (plan exit-node-rule-groups): each owns ONE gateway for all its member
    /// rules. A copy, safe to iterate off this object.</summary>
    public IReadOnlyList<ExitNodeGroup> ExitGroups { get { lock (_gate) { return _exitGroups.ToList(); } } }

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

    /// <summary>Bulk-replaces the exit-node block (the web UI's save path): validates every rule — patterns, gateways and group membership against what stays stored — so a bad edit never reaches disk or the live policy. Returns an error message or null when persisted.</summary>
    public string? SetExitNodes(string? defaultGateway, IEnumerable<ExitNodeRule> rules, IEnumerable<ExitNodeGroup>? groups = null) =>
        MergeExitBlock(true, defaultGateway, (rules ?? []).ToList(), groups?.ToList());

    /// <summary>Merges one exit-block write under the store lock: each non-null argument replaces its slot; a null keeps what is
    /// stored. The web PUT uses this so an ABSENT key never wipes a sibling slot — a client that predates rule-groups must not lose
    /// groups on a plain rules save, and two overlapping partial saves cannot clobber each other (the merge happens inside the lock).
    /// Validation runs on the MERGED result, so a dangling membership ref introduced by any combination of slots is caught before
    /// anything reaches disk or the live policy. Plan traffic-rules-app-groups: <paramref name="appGroups"/> joins the same write — a
    /// present list replaces the app groups after <see cref="ValidateAppGroups"/> passed (<paramref name="requireAppGateway"/>: this host
    /// can pick a node per app, so every group must name a gateway); EVERY slot is validated before any is written, so one error
    /// writes nothing. A null list keeps the stored app groups unvalidated — a hand edit over the node limit or a group
    /// without a gateway must not block a domain-rules save. Plan traffic-rules-switches: the group switches ride in the group lists
    /// (<c>Enabled</c>, stored as <c>false</c> or nothing), and <paramref name="appRulesEnabled"/> / <paramref name="domainRulesEnabled"/>
    /// set the section switches in the SAME validated write (null = keep the stored value) — a rejected write changes neither.
    /// Returns an error message or null when persisted.</summary>
    public string? MergeExitBlock(bool setDefault, string? defaultGateway, List<ExitNodeRule>? rules, List<ExitNodeGroup>? groups,
        List<AppGroup>? appGroups = null, bool requireAppGateway = false, bool? appRulesEnabled = null, bool? domainRulesEnabled = null)
    {
        lock (_gate)
        {
            var def = setDefault ? CleanId(defaultGateway) : _defaultExitNode; // absent key keeps the stored pick — an explicit null/"" still clears (the UI sends it to clear)
            // New rows arrive without an id (the UI mints nothing): give them one so remove-by-id stays unambiguous; group names/gateways are trimmed like rules', the switch normalized (on = null).
            var groupList = groups is { } g ? [.. g.Select(x => x with { Name = x.Name.Trim(), Gateway = x.Gateway.Trim(), Enabled = StoredEnabled(x.Enabled) })] : _exitGroups.ToList();
            // A blank membership ref normalizes to null and is then rejected by Validate below — every rule must belong to a group.
            var cleanRef = (string? g) => { g = (g ?? "").Trim(); return g.Length > 0 ? g : null; };
            var ruleList = rules is { } rl ? [.. rl.Select(r => r with
                { Id = string.IsNullOrWhiteSpace(r.Id) ? Guid.NewGuid().ToString("N") : r.Id.Trim(), Pattern = r.Pattern.Trim(), Group = cleanRef(r.Group) })] : _exitRules.ToList();
            var appGroupList = appGroups is { } ag ? CleanAppGroups(ag) : _appGroups; // names, gateways and ids trimmed, empty ids dropped

            // The stored default (when kept) is already clean — validate the raw incoming value only when it replaces.
            var err = setDefault ? Validate(defaultGateway, ruleList, groupList) : Validate(null, ruleList, groupList);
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
            _exitGroups = groupList;
            _appGroups = appGroupList;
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

    /// <summary>Adds one rule in the named group (the CLI's path), inserting before <paramref name="beforeId"/> when given. The ref must resolve to an existing group case-insensitively — validated against what is stored, so a missing or unknown group returns an error before anything reaches disk or the live policy. Returns an
    /// error message or null when persisted.</summary>
    public string? AddExitRule(string gateway, string pattern, string groupName, string? beforeId = null)
    {
        lock (_gate)
        {
            var rule = new ExitNodeRule(Guid.NewGuid().ToString("N"), pattern.Trim(), gateway.Trim(), CleanGroupRef(groupName));
            // Resolving the ref needs the store's own group list — validate under the same lock as the mutation.
            if (Validate(null, [rule], _exitGroups) is { } err)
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
            ApplyPolicyLocked(); // plan route-mode-selector: always compiled — the session's route mode decides whether it applies
        }
        return null;
    }

    /// <summary>The outcome of one bulk add: an error message, how many rules were appended and how many input patterns were
    /// skipped because a rule with that exact pattern already exists (idempotent re-runs — plan exit-node-domain-capture).</summary>
    public sealed record AddExitRulesResult(string? Error, int Added, int Skipped);

    /// <summary>Bulk-adds rules for one gateway from a list of patterns in the named group (the CLI's capture import): validates EVERY pattern and the ref against what is stored first, so bad input never reaches disk or the live policy; skips patterns an existing rule already carries verbatim; appends the
    /// rest in ONE validate+persist pass. Returns <see cref="AddExitRulesResult"/> — Error non-null means nothing was persisted.</summary>
    public AddExitRulesResult AddExitRules(string gateway, IEnumerable<string> patterns, string groupName)
    {
        var clean = (patterns ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (clean.Count == 0)
        {
            return new("no domains to add — the capture list is empty", 0, 0);
        }

        lock (_gate)
        {
            var group = CleanGroupRef(groupName);
            // Resolving the ref needs the store's own group list — validate under the same lock as the mutation.
            if (Validate(null, clean.Select(p => new ExitNodeRule("", p, gateway.Trim(), group)).ToList(), _exitGroups) is { } err)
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

                _exitRules.Add(new ExitNodeRule(Guid.NewGuid().ToString("N"), pattern, gateway.Trim(), group));
                added++;
            }
            var skipped = clean.Count - added;
            if (added > 0) { PersistLocked(); ApplyPolicyLocked(); } // plan route-mode-selector: always compiled — the session's route mode decides whether it applies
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
            var fresh = TryLoadAll(_path, WarnUnknownRouteMode);
            if (fresh is null)
            {
                return; // corrupt/partial — keep what we have
            }

            _localSubnets = fresh.Value.Subnets;
            _advertisedSubnets = fresh.Value.Advertised; // a hand edit / CLI write that drops the key clears it — same last-good-state rule as subnets themselves
            _observeDns = fresh.Value.Observe;
            _dnsMode = fresh.Value.Dns;         // a hand edit that drops the key resets to the default at the next connect
            _dohProvider = fresh.Value.Provider;
            _transport = fresh.Value.Transport;   // likewise: a dropped key resets to udp at the next connect
            _appGroups = fresh.Value.AppGroups;     // a hand edit that drops ExitNodes.AppGroups clears the app groups (no app selected)
            _routeMode = fresh.Value.RouteMode;     // a hand edit that drops the key resets to full at the next connect; a garbled one reads as mesh (warned once)
            _defaultExitNode = fresh.Value.Default;
            _exitRules = fresh.Value.Rules;
            _exitGroups = fresh.Value.Groups; // a hand edit / CLI write that drops the key clears groups — same last-good-state rule as rules themselves
            _appRulesEnabled = fresh.Value.AppRulesEnabled;       // plan traffic-rules-switches: a hand edit / CLI write that drops the key turns the section back on
            _domainRulesEnabled = fresh.Value.DomainRulesEnabled; // likewise — re-applied into the policy just below
            ApplyPolicyLocked();
        }
    }

    /// <summary>Null on read/parse failure (the caller keeps what it has); a missing file reseeds the defaults. Absent or
    /// unknown keys fall back to their defaults (no groups → an empty group list). DNS values are normalized here: an unknown
    /// mode or an unresolvable provider from a hand edit reads as null (= the defaults), so garbage never reaches connect.
    /// App groups (plan traffic-rules-app-groups, <see cref="ReadAppGroups"/>): <c>ExitNodes.AppGroups</c>, none when absent. The
    /// switches (plan traffic-rules-switches) load normalized: a section key or a group <c>Enabled</c> reads as off only when it is <c>false</c>.</summary>
    private static (List<string> Subnets, List<string> Advertised, bool? Observe, string? Dns, string? Provider, string? Default, List<ExitNodeRule> Rules, List<ExitNodeGroup> Groups, string? Transport, List<AppGroup> AppGroups, RouteMode? RouteMode, bool? AppRulesEnabled, bool? DomainRulesEnabled)? TryLoadAll(string path, Action<string?>? onUnknownRouteMode = null)
    {
        if (!File.Exists(path))
        {
            return ([DefaultLan], [], null, null, null, null, [], [], null, [], null, null, null);
        }

        try
        {
            var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path));
            // Trim on read so a hand-edited file with stray whitespace still validates at the next save; empties drop out.
            return (shape?.LocalSubnets is not null ? new List<string>(shape.LocalSubnets) : [DefaultLan],
                shape?.AdvertisedSubnets is { } adv ? [.. adv.Select(s => s.Trim()).Where(s => s.Length > 0)] : [],
                shape?.ObserveDns,
                ClientDnsModes.TryParse(shape?.DnsMode)?.ToWire(),
                shape?.DohProvider is { } dp && dp.Trim().Length > 0 && DohProviders.Resolve(dp.Trim()) is not null ? dp.Trim() : null,
                CleanId(shape?.ExitNodes?.Default),
                // A rule without a group ref is not read — it vanishes on the next save.
                shape?.ExitNodes?.Rules is { } rules && rules.Count > 0 ? new List<ExitNodeRule>(rules.Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Group))) : [],
                // Trim on read so a hand-edited file with stray whitespace still resolves its rule refs (matched case-insensitively).
                shape?.ExitNodes?.Groups is { } groups && groups.Count > 0 ? [.. groups.Where(g => g is not null).Select(g => g with { Name = g.Name.Trim(), Gateway = g.Gateway.Trim(), Enabled = StoredEnabled(g.Enabled) })] : [],
                // Normalized like the DNS keys: only an explicit tcp survives; udp or an unknown value reads as null (= udp).
                ParseTransport(shape?.Transport) == DataTransport.Tcp ? "tcp" : null,
                // App groups (plan traffic-rules-app-groups): ExitNodes.AppGroups is the truth; absent = none.
                ReadAppGroups(shape?.ExitNodes?.AppGroups),
                // Route mode: parsed tolerantly (trimmed, case-insensitive); absent = full; an unknown value reads as mesh,
                // rewritten canonically on the next save.
                ReadRouteMode(shape?.RouteMode, onUnknownRouteMode),
                // Section switches (plan traffic-rules-switches): only an explicit false is off; true is normalized to "no key".
                StoredEnabled(shape?.AppRulesEnabled),
                StoredEnabled(shape?.DomainRulesEnabled));
        }
        catch (Exception) { return null; } // corrupt/partial/unreadable — the caller keeps what it has
    }

    /// <summary>Load with defaults on any failure — first start.</summary>
    private static (List<string>, List<string>, bool?, string?, string?, string?, List<ExitNodeRule>, List<ExitNodeGroup>, string?, List<AppGroup>, RouteMode?, bool?, bool?) LoadAll(string path, Action<string?>? onUnknownRouteMode = null) => TryLoadAll(path, onUnknownRouteMode) ?? ([DefaultLan], [], null, null, null, null, [], [], null, [], null, null, null);

    /// <summary>The app groups as loaded (plan traffic-rules-app-groups). <paramref name="stored"/> (<c>ExitNodes.AppGroups</c>) present →
    /// the truth, read leniently: names, gateways and app ids trimmed, empty ids dropped; an app already in an earlier group and a
    /// group whose name repeats an earlier one (case-insensitive) are dropped with a warning — the first wins. A hand edit naming
    /// more than <see cref="MaxAppExitNodes"/> nodes loads as is (only writes are validated). Absent → none.</summary>
    private static List<AppGroup> ReadAppGroups(List<AppGroupDto?>? stored)
    {
        if (stored is null)
        {
            return [];
        }

        var groups = new List<AppGroup>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal); // app id → the group that keeps it
        foreach (var dto in stored.Where(d => d is not null))
        {
            var name = (dto!.Name ?? "").Trim();
            if (!names.Add(name))
            {
                AppLog.Warn($"routing.json: a second app group named “{name}” — keeping the first, dropping this one");
                continue;
            }

            var apps = new List<string>();
            foreach (var app in CleanApps(dto.Apps))
            {
                if (owners.TryGetValue(app, out var first))
                {
                    AppLog.Warn($"routing.json: app “{app}” is in two groups: “{first}” and “{name}” — keeping it in “{first}”");
                    continue;
                }

                owners[app] = name;
                apps.Add(app);
            }

            groups.Add(new AppGroup(name, (dto.Gateway ?? "").Trim(), apps, StoredEnabled(dto.Enabled))); // plan traffic-rules-switches: a disabled group keeps its members (they still count for "in at most one group")
        }

        return groups;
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
                var routeMode = RouteModeForFileLocked();
                shape = new FileShape(new List<string>(_localSubnets), _advertisedSubnets.Count > 0 ? [.. _advertisedSubnets] : null, _observeDns, _dnsMode, _dohProvider, BuildBlock(_defaultExitNode, _exitGroups, _exitRules, _appGroups), _transport, routeMode,
                    _appRulesEnabled, _domainRulesEnabled);
            }

            WriteFile(_path, shape);
        }
        catch (Exception) { /* disk problem — memory stays authoritative; the next save retries */ }
    }

    // An empty group or app-group list serializes as NO key (WhenWritingNull on the property takes an actual null) — a file without groups stays minimal.
    private static ExitNodesBlock? BuildBlock(string? defaultGateway, IReadOnlyList<ExitNodeGroup> groups, IReadOnlyList<ExitNodeRule> rules, IReadOnlyList<AppGroup> appGroups) =>
        string.IsNullOrEmpty(defaultGateway) && groups.Count == 0 && rules.Count == 0 && appGroups.Count == 0 ? null
            : new ExitNodesBlock(CleanId(defaultGateway), groups.Count > 0 ? [.. groups] : null, [.. rules],
                appGroups.Count > 0 ? [.. appGroups.Select(g => new AppGroupDto(g.Name, g.Gateway, [.. g.Apps], StoredEnabled(g.Enabled)))] : null);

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
    /// enforced as "non-empty" — an id that names no gateway simply never matches one at pick time. When <paramref name="groups"/>
    /// is supplied, group names must be non-empty/unique and their gateways non-empty too; every rule MUST carry a
    /// membership ref (rules without a resolvable group are stored but never applied — plan exit-rules-mandatory-groups-collapse),
    /// which then resolves to one of the groups case-insensitively. A null list means "no group info in this write" —
    /// shape checks and the mandatory-group check still run, only resolution is skipped.</summary>
    internal static string? Validate(string? defaultGateway, IReadOnlyList<ExitNodeRule> rules, IReadOnlyList<ExitNodeGroup>? groups = null)
    {
        if (defaultGateway is not null && CleanId(defaultGateway) is null)
        {
            return "the default exit-node must be a non-empty node id";
        }

        var groupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (groups is not null)
        {
            for (var i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                var name = (g?.Name ?? "").Trim();
                if (name.Length == 0)
                {
                    return $"group #{i + 1}: the name must not be empty";
                }

                if (name.Length > MaxGroupNameLength)
                {
                    return $"group #{i + 1}: the name is longer than {MaxGroupNameLength} characters";
                }

                if (!groupNames.Add(name))
                {
                    return $"'{name}' is already used as a group name — names must be unique";
                }

                if ((g?.Gateway ?? "").Trim().Length == 0)
                {
                    return $"group '{name}': the gateway must be a non-empty node id";
                }
            }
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

            var group = (r?.Group ?? "").Trim(); // membership is MANDATORY — a row without it stays on disk but never applies; when groups are checkable the ref must name one of them (case-insensitive)
            if (group.Length == 0)
            {
                return $"rule #{i + 1}: the group is required (rules without a group are not applied)";
            }

            if (groups is not null && !groupNames.Contains(group))
            {
                return $"rule #{i + 1}: unknown group '{group}'";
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

    /// <summary>An incoming app-group list in its stored form (plan traffic-rules-app-groups): names and gateways trimmed, app ids
    /// cleaned like <see cref="CleanApps"/>, the switch normalized (plan traffic-rules-switches: on = null). An app listed by two groups is
    /// left for <see cref="ValidateAppGroups"/> to reject — a disabled group's apps still count.</summary>
    private static List<AppGroup> CleanAppGroups(IEnumerable<AppGroup> groups) =>
        [.. groups.Select(g => new AppGroup((g.Name ?? "").Trim(), (g.Gateway ?? "").Trim(), CleanApps(g.Apps), StoredEnabled(g.Enabled)))];

    /// <summary>Save-time validation of a whole (cleaned) app-group list (plan traffic-rules-app-groups): names non-empty and unique
    /// among the app groups (case-insensitive); every app in at most one group; with <paramref name="requireGateway"/> (the host can
    /// pick a node per app) every gateway set — a node id or <c>local</c>; at most <see cref="MaxAppExitNodes"/> distinct node
    /// gateways across all groups (<c>local</c> and not chosen do not count). Empty groups are fine, like empty domain groups.
    /// Returns the first error, or null.</summary>
    private static string? ValidateAppGroups(IReadOnlyList<AppGroup> groups, bool requireGateway)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<string, string>(StringComparer.Ordinal); // app id → the earlier group listing it
        var nodes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (g.Name.Length == 0)
            {
                return $"app group #{i + 1}: the name must not be empty";
            }

            if (!names.Add(g.Name))
            {
                return $"an app group named “{g.Name}” already exists";
            }

            if (requireGateway && g.Gateway.Length == 0)
            {
                return $"app group “{g.Name}” needs an exit node or this device";
            }

            foreach (var app in g.Apps)
            {
                if (owners.TryGetValue(app, out var first))
                {
                    return $"app “{app}” is in two groups: “{first}” and “{g.Name}”";
                }

                owners[app] = g.Name;
            }

            if (g.Gateway.Length > 0 && g.Gateway != Gateway.Local)
            {
                nodes.Add(g.Gateway);
            }
        }

        return nodes.Count > MaxAppExitNodes ? $"app groups can use at most {MaxAppExitNodes} different exit nodes (found {nodes.Count})" : null;
    }

    private static string? CleanId(string? nodeIdHex) =>
        nodeIdHex is { Length: > 0 } ? (nodeIdHex.Trim().Length > 0 ? nodeIdHex.Trim() : null) : null;

    /// <summary>A blank group ref normalizes to null so no empty "Group" key ever lands in the file — and such a row is
    /// rejected by <see cref="Validate"/> as required, so every stored rule belongs to a group.</summary>
    private static string? CleanGroupRef(string? groupName) { var g = (groupName ?? "").Trim(); return g.Length > 0 ? g : null; }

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
