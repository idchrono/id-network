using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Install;

namespace IdNet.Client.Storage;

/// <summary>The machine-local routing settings: what shapes how THIS device routes traffic while connected but has no
/// server-side meaning — so it is deliberately NOT part of a profile (a saved *server* configuration) and can only be
/// configured locally. Persisted as one JSON object at <c>~/.config/idnet/routing.json</c>, next to profiles.json: the
/// ONE ordered rule table (plan one-routing-table #283 — flat <see cref="Rules"/> first-match-wins with
/// <c>app | domain | ip</c> matchers and <c>gateway | local | block</c> actions, plus <see cref="Default"/> for the
/// unmatched traffic) and the machine-wide DNS egress choice (<see cref="DnsMode"/> + <see cref="DnsProviders"/>, plan
/// dns-two-mode-unification widened by dns-doh-failover-cache and renamed by dns-forwarding #135 — one for every
/// profile, applied at connect time). The retired keys <c>ExitNodes</c>, <c>InternetFilter</c> and <c>LocalSubnets</c>
/// (and the section switches / off-lists under <c>ExitNodes</c>) are ignored on load and dropped by the next save —
/// losing old settings is policy, not an oversight (#5), silent. Hot-reloaded through a FileSystemWatcher when edited
/// externally (the CLI's <c>rules</c> command, a hand edit) — the shared compiled <see cref="Policy"/> is swapped in
/// place so live sessions see edits on their next packet without reconnect. Memory is authoritative: a failed or
/// partial disk read keeps the last good state.</summary>
public sealed class RoutingSettings : IDisposable
{
    private readonly object _gate = new();
    private readonly string _path;
    private List<RuleRecord> _rules;
    private string? _default; // null = auto (the key is written only when set); "local" / "block" / a node id
    private bool? _observeDns;  // null = never set (pre-feature file) — treated as OFF: observation follows domain-row presence only (decision 11)
    private string? _dnsMode;     // null = never set (pre-move file) — reads as system; wire name, normalized on load/save (plan dns-two-mode-unification)
    private List<string>? _dnsProviders; // null = never set — reads as DohProviders.DefaultProviders; ordered preset names / http(s) URLs, each validated on load/save (plan dns-doh-failover-cache)
    private string? _transport; // null = never set (pre-feature file) or set back to udp — treated as udp; only an explicit "tcp" lands in the file (plan tcp-data-transport)
    private string? _direct;    // null = never set (pre-feature file) or set back to lan — treated as on; only an explicit "off" lands in the file (plan lan-direct #178)
    private FileSystemWatcher? _watcher;

    /// <summary>The seed LAN — the one row a missing file seeds ("keep the LAN off the tunnel out of the box"; profiles
    /// used to carry it, then <c>LocalSubnets</c> did — plan one-routing-table #283 folds it into the table).</summary>
    public const string DefaultLan = "192.168.1.0/24";

    /// <summary>User-local ReDoS guard: domain patterns longer than this are rejected at save (kept from
    /// exit-node-domain-rules; the policy backstops the same cap).</summary>
    public const int MaxPatternLength = RoutePolicy.MaxPatternLength;

    public static string DefaultPath => ConfigPaths.File("routing.json");

    /// <summary>The live compiled policy handed to every session the engine starts — the TUN path reads it on every
    /// packet, so a hot reload takes effect without reconnect (same shared-object pattern as AccessRuleStore): one
    /// instance, swapped contents via <see cref="RoutePolicy.Set"/> on every settled change (fingerprint no-op inside).</summary>
    public RoutePolicy Policy { get; } = new([], null);

    /// <summary>Fires after a settled settings change (plan leak-guard-yields-this-device #172): synchronously at an
    /// in-process save (the <see cref="PersistLocked"/> choke point — memory is authoritative, so a failed disk write
    /// does not suppress it) and after a <em>successful</em> hot reload of an external edit (a corrupt/partial read
    /// that keeps the last-good state fires nothing; the constructor's initial load never fires). An in-process save
    /// normally produces a second event a watcher-debounce later, when our own atomic write is read back — there is no
    /// self-suppression, so subscribers must be idempotent. Subscribers run on the mutating thread, under the settings
    /// gate where the mutation held it — the same convention as <see cref="RoutePolicy.Changed"/> — so reading
    /// <see cref="Default"/> and friends from a handler sees the just-applied state. A throwing subscriber propagates
    /// (policy-event convention); handlers must be quick and never write routing.json back (that would loop).</summary>
    public event Action? Changed;

    public RoutingSettings(string? path = null)
    {
        _path = path ?? DefaultPath;
        var dir = Path.GetDirectoryName(_path);
        if (dir is not null)
        {
            try { Directory.CreateDirectory(dir); } catch { /* unwritable home — memory still works */ }
        }

        (_rules, _default, _observeDns, _dnsMode, _dnsProviders, _transport, _direct) = LoadAll(_path); // a corrupt file reseeds defaults rather than crashing the client
        ApplyPolicyLocked();
        StartWatcher();
    }

    // ---- the table ------------------------------------------------------------------------

    /// <summary>The ordered rules in file order — first match wins; a copy, safe to iterate off this object. Rows
    /// arrive in stored form: normalized kind/action, canonical ip <c>Match</c>, trimmed ids.</summary>
    public IReadOnlyList<RuleRecord> Rules { get { lock (_gate) { return _rules.ToList(); } } }

    /// <summary>The fall-through for unmatched traffic: null = auto (the ordinary tail), <c>"local"</c> (this device —
    /// the local-default base), <c>"block"</c> (refuse), anything else = that node id. The file writes the key only
    /// when set; <c>"auto"</c> normalizes to unset.</summary>
    public string? Default { get { lock (_gate) { return _default; } } }

    /// <summary>The observe-only capture flag (plan exit-node-domain-capture): when on, DNS observation runs even with
    /// ZERO domain rows — solving the chicken-and-egg where a fresh machine cannot start capturing before it has
    /// something to rule. A missing key reads as off: observation follows domain-row presence (decision 11).</summary>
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

    /// <summary>Replaces the whole ordered table and/or the default under the store lock (the web PUT's and the CLI's
    /// one write): a null <paramref name="rules"/> keeps the stored table, a present list replaces it wholesale
    /// (empty = empty table); <paramref name="setDefault"/> says whether <paramref name="defaultRaw"/> was PRESENT at
    /// all (present-null/"" clears to auto, a node id / "local" / "block" sets it). Rows with no id get a minted one.
    /// EVERYTHING is validated before anything is written (a rejected write changes neither file nor policy): row kinds
    /// and actions parse, matchers are non-empty and compile (domain regexes through the shared ReDoS-capped check,
    /// CIDRs canonicalized), the action/matcher matrix holds (<c>ip</c> never <c>gateway</c>; <c>gateway</c> names a
    /// node, <c>local</c>/<c>block</c> carry none), ids are unique, one <c>app</c> row per app id, every
    /// <c>local</c> row PRECEDES every non-<c>local</c> row ("off the tunnel" is applied by the OS before any of this
    /// runs — the error names the offending index), and no <c>block</c> row lives under <c>Default = local</c> (the
    /// refusal rides the tunnel). Persists and swaps the shared <see cref="Policy"/> before returning — a packet
    /// racing this call already sees the new table. Returns an error message or null when persisted.</summary>
    public string? MergeRules(IReadOnlyList<RuleRecord>? rules, bool setDefault, string? defaultRaw)
    {
        lock (_gate)
        {
            var merged = rules is { } fresh ? [.. fresh.Select(NormalizeRow)] : _rules;
            var def = setDefault ? CleanDefault(defaultRaw) : _default;
            if (Validate(merged, def) is { } err)
            {
                return err;
            }

            _rules = merged;
            _default = def;
            PersistLocked();
            ApplyPolicyLocked(); // swap BEFORE returning: a packet racing this call already sees the new table
        }

        return null;
    }

    // ---- DNS egress / transport / direct — unchanged slots (kept per #283 scope) -----------

    /// <summary>Where this machine's foreign-name lookups go while connected (plan dns-two-mode-unification): one
    /// machine-wide choice for every profile, applied at connect time (no mid-session hot-swap — a live session keeps
    /// the mode it connected with). A never-set key reads as the default (<see cref="ClientDnsModes.Default"/>, system);
    /// an unparseable hand edit — and a stored removed name (tunnel-doh/gateway) — reads as the default too. Wire
    /// names: dns-forwarding | system. The DoH provider is not required for system; whatever is stored is kept.</summary>
    public ClientDnsMode DnsMode { get { lock (_gate) { return ClientDnsModes.ParseOrDefault(_dnsMode); } } }

    /// <summary>The ordered forwarder chain for the dns-forwarding mode (plan dns-doh-failover-cache, renamed by
    /// dns-forwarding #135): preset names (<see cref="DohProviders.PresetNames"/>) or http(s) URLs, tried in order. A
    /// never-set key (or a file still carrying the retired scalar) reads as <see cref="DohProviders.DefaultProviders"/>.</summary>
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

    public void Dispose()
    {
        lock (_gate)
        {
            try { _watcher?.Dispose(); } catch { /* shutting down anyway */ }
            _watcher = null;
        }
    }

    // ---- internals ------------------------------------------------------------------------

    /// <summary>Swaps the shared policy to match current state: the whole table (row <c>Enabled</c> carries the per-row
    /// switch — the section switches died with the old shape) + the default + the explicit observation wish (decision
    /// 11 combines it with the domain-row presence inside the policy). Called with <c>_gate</c> held from every
    /// mutation and reload. The policy is ALWAYS built; the Engine decides per session (only a rule-applying session
    /// applies it — an exit-node one ignores it).</summary>
    private void ApplyPolicyLocked() => Policy.Set(ToRouteRules(_rules), _default, _observeDns == true);

    /// <summary>Stored rows → compiled rows. Every row here has passed (or survived leniently as already dropped by)
    /// validation, so the parses below cannot fail; an unparseable residue would simply not compile into a matcher —
    /// the policy's own constructor backstops with <see cref="ArgumentException"/>.</summary>
    private static List<RouteRule> ToRouteRules(IReadOnlyList<RuleRecord> rows)
    {
        var list = new List<RouteRule>(rows.Count);
        foreach (var r in rows)
        {
            list.Add(new RouteRule(r.Id, r.IsEnabled, ParseKind(r.Kind)!.Value, r.Match, ParseAction(r.Action)!.Value, r.NodeId));
        }

        return list;
    }

    /// <summary>The persisted row (plan one-routing-table #283): <c>{ Id, Enabled (only false is written), Kind
    /// ("app"|"domain"|"ip"), Match, Action ("gateway"|"local"|"block"), NodeId (gateway rows only) }</c>. Every part
    /// is a string / nullable so a hand-edited shape still deserializes and reads leniently (a bad row drops with a
    /// warning, never a crash); writes go through validation.</summary>
    public sealed record RuleRecord(
        string Id,
        string Kind,
        string Match,
        string Action,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NodeId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled = null)
    {
        /// <summary>A row is on unless it explicitly stores <c>false</c> (the compact encoding: only a disabled row
        /// writes the key).</summary>
        [JsonIgnore]
        public bool IsEnabled => Enabled != false;
    }

    private sealed record FileShape(
        List<RuleRecord?>? Rules,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Default,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ObserveDns,
        // DNS egress (plan client-dns-modes): omitted while never set, so a pre-move file keeps its exact old shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DnsMode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? DnsProviders,
        // Data-plane transport (plan tcp-data-transport): omitted unless tcp — a machine that never switches keeps the exact old file shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Transport = null,
        // LAN direct path (plan lan-direct #178): omitted unless off — a machine that never disables it keeps the exact old file shape.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Direct = null);

    /// <summary>Re-reads the file after an external edit (the watcher's debounced callback). A failed read — a partial
    /// write in flight, permissions — keeps the last good state.</summary>
    private void ReloadFromDisk()
    {
        lock (_gate)
        {
            var fresh = TryLoadAll(_path);
            if (fresh is null)
            {
                return; // corrupt/partial — keep what we have
            }

            _rules = fresh.Value.Rules;
            _default = fresh.Value.Default;         // a hand edit that drops the key falls back to auto
            _observeDns = fresh.Value.Observe;
            _dnsMode = fresh.Value.Dns;             // a hand edit that drops the key resets to the default at the next connect
            _dnsProviders = fresh.Value.Providers;
            _transport = fresh.Value.Transport;     // likewise: a dropped key resets to udp at the next connect
            _direct = fresh.Value.Direct;           // plan lan-direct #178: a dropped key turns direct back on at the next connect
            ApplyPolicyLocked();

            // Plan leak-guard-yields-this-device #172: an external edit that actually replaced the last-good state is a
            // settled change too — one Changed per settled reload (the early return above on a failed read fires nothing).
            Changed?.Invoke();
        }
    }

    /// <summary>Null on read/parse failure (the caller keeps what it has); a missing file seeds the one
    /// <c>ip 192.168.1.0/24 → local</c> row and an unset default (plan one-routing-table #283) — and so does a
    /// file that parses but carries NO <c>Rules</c> key: a pre-#283 file whose table was never written (#345,
    /// reverting #307's empty-table load for the key-absent case; an explicit <c>"Rules": []</c> is a stored
    /// choice and stays empty, a stored table is never auto-modified). The retired keys
    /// <c>ExitNodes</c> / <c>InternetFilter</c> / <c>LocalSubnets</c> (+ their sub-keys) are unknown keys — ignored on
    /// load, dropped on the next save, silently (#5). DNS/transport/direct normalize exactly as before. Rows read
    /// LENIENTLY (see <see cref="ReadRules"/>): a bad hand-edited row drops with one Warn naming it; a table with a
    /// <c>local</c> row after a flow row loads and warns — <c>Matches</c> answers the rows as stored while
    /// <see cref="RoutePolicy.Plan"/> honors only the leading local run.</summary>
    private static (List<RuleRecord> Rules, string? Default, bool? Observe, string? Dns, List<string>? Providers, string? Transport, string? Direct)? TryLoadAll(string path)
    {
        if (!File.Exists(path))
        {
            return ([SeedRow()], null, null, null, null, null, null);
        }

        try
        {
            var shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path));
            // #345: the key is the discriminator — absent (a pre-#283 file) seeds the row again (#307's
            // empty-table load reverted for this case); an explicit table, empty or not, is a stored choice.
            List<RuleRecord> rules = shape?.Rules is null
                ? [SeedRow()]
                : ReadRules(shape.Rules);
            var def = CleanDefault(shape?.Default);
            var inert = rules.Where(r => r.IsEnabled && r.Action == "block").Select(r => $"“{r.Id}”").ToList();
            if (def == Gateway.Local && inert.Count > 0)
            {
                // Lenient like the local-after-flow-row warning: the file loads as stored, but with the tunnel gone under
                // the local default nothing could refuse the traffic — the block rows are inert until one side moves.
                // ONE line per load, naming the inert rows (like every other load warning names its rule).
                AppLog.Warn($"routing.json: a “block” row is not applied while the default is “local” — the refusal rides the tunnel; move the default off “local” or the block row out ({(inert.Count == 1 ? "rule" : "rules")} {string.Join(", ", inert)})");
            }

            return (rules,
                def,
                shape?.ObserveDns,
                ClientDnsModes.TryParse(shape?.DnsMode)?.ToWire(),
                shape?.DnsProviders is { } dpl // ordered, entries trimmed; an unresolvable entry drops out (garbage reads as the defaults); an empty surviving list stays EMPTY (a configured choice, plan dns-doh-failover-cache)
                    ? ReadDnsProviders(dpl) // the two drop classes — silent for garbage, one Warn per once-valid http→public entry (plan #221)
                    : null,
                // Normalized like the DNS keys: only an explicit tcp survives; udp or an unknown value reads as null (= udp).
                ParseTransport(shape?.Transport) == DataTransport.Tcp ? "tcp" : null,
                // LAN direct (plan lan-direct #178): only an explicit "off" survives; lan or garbage reads as null (= on).
                string.Equals(shape?.Direct?.Trim(), "off", StringComparison.OrdinalIgnoreCase) ? "off" : null);
        }
        catch (Exception) { return null; } // corrupt/partial/unreadable — the caller keeps what it has
    }

    /// <summary>Load with defaults on any failure — first start (the seed row included).</summary>
    private static (List<RuleRecord>, string?, bool?, string?, List<string>?, string?, string?) LoadAll(string path) =>
        TryLoadAll(path) ?? ([SeedRow()], null, null, null, null, null, null);

    /// <summary>The one row a missing file — and a pre-#283 file with no <c>Rules</c> key (#345) — seeds:
    /// "keep the LAN off the tunnel out of the box" (plan one-routing-table #283).</summary>
    private static RuleRecord SeedRow() => new(Guid.NewGuid().ToString("N"), "ip", DefaultLan, "local");

    /// <summary>The table as loaded, read LENIENTLY like every other key: non-string parts and unparseable rows drop
    /// with ONE <see cref="AppLog.Warn"/> naming each (garbage reads as the defaults, as always); ids/paths trim,
    /// kinds/actions normalize to their wire lowercase, CIDRs canonicalize; a duplicate id or a second row for one app
    /// keeps its FIRST occurrence (warned); a row missing its id gets a minted one. A <c>local</c> row after a flow
    /// row loads (the policy answers matches as stored; only the kernel prefix shrinks) with one Warn. Only WRITES
    /// reject.</summary>
    private static List<RuleRecord> ReadRules(List<RuleRecord?>? stored)
    {
        if (stored is null)
        {
            return [];
        }

        var rows = new List<RuleRecord>(stored.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var apps = new HashSet<string>(StringComparer.Ordinal);
        var flowSeen = false; // has a non-local row come before the current position? (the local-prefix warning fires once per row)
        foreach (var raw in stored)
        {
            var id = (raw?.Id ?? "").Trim();
            var kind = (raw?.Kind ?? "").Trim().ToLowerInvariant();
            var match = (raw?.Match ?? "").Trim();
            var action = (raw?.Action ?? "").Trim().ToLowerInvariant();
            var nodeId = FoldHexId((raw?.NodeId ?? "").Trim()); // node ids are lowercase hex — an uppercase hand edit would never match a peer

            if (ParseKind(kind) is null || match.Length == 0 || ParseAction(action) is null)
            {
                AppLog.Warn($"routing.json: dropped bad rule “{(match.Length > 0 ? match : id)}” (unknown kind/action or empty match) — fix the file or re-add it from the UI");
                continue;
            }

            if (id.Length == 0)
            {
                id = Guid.NewGuid().ToString("N");
            }

            if (!ids.Add(id))
            {
                AppLog.Warn($"routing.json: dropped duplicate rule id “{id}” — the first occurrence stands");
                continue;
            }

            if (action == "gateway" && nodeId.Length == 0)
            {
                AppLog.Warn($"routing.json: dropped rule “{id}” — a gateway row must name a node id");
                continue;
            }

            if (action != "gateway")
            {
                nodeId = ""; // local/block carrying a node id: the id is inert, stored clean
            }

            var k = ParseKind(kind)!.Value;
            var a = ParseAction(action)!.Value;
            switch (k)
            {
                case RouteMatchKind.Ip:
                    if (!Ipv4Cidr.TryParse(match, out var parsed))
                    {
                        AppLog.Warn($"routing.json: dropped rule “{id}” — “{match}” is not a valid IPv4 CIDR");
                        continue;
                    }

                    match = parsed.Cidr;
                    if (a == RouteActionKind.Gateway)
                    {
                        AppLog.Warn($"routing.json: dropped rule “{id}” — an ip row goes local or block, never to a gateway");
                        continue;
                    }

                    break;
                case RouteMatchKind.Domain:
                    if (ValidatePattern(match) is not null)
                    {
                        AppLog.Warn($"routing.json: dropped rule “{id}” — bad domain pattern “{match}”");
                        continue;
                    }

                    break;
                default: // App
                    if (!apps.Add(match))
                    {
                        AppLog.Warn($"routing.json: app “{match}” is assigned by two rules — the first stands, “{id}” dropped");
                        continue;
                    }

                    break;
            }

            if (a == RouteActionKind.Local && flowSeen)
            {
                AppLog.Warn($"routing.json: rule “{id}” is a local row AFTER a flow row — only the leading local rows leave the tunnel at the kernel; the rest never override what precedes them");
            }

            if (a != RouteActionKind.Local)
            {
                flowSeen = true;
            }

            rows.Add(new RuleRecord(id, KindWire(k), match, ActionWire(a), a == RouteActionKind.Gateway ? nodeId : null, raw!.Enabled == false ? false : null));
        }

        return rows;
    }

    /// <summary>A DNS-chain entry list as loaded — the two drop classes: an entry that never was valid drops silently
    /// — garbage reads as the defaults, as always — while a stored <c>http</c>-to-public entry, which every pre-#221
    /// build accepted and the grammar now rejects, drops with ONE <see cref="AppLog.Warn"/> naming it (a configured
    /// chain losing a member is not the silent garbage path). Runs on every settled load — initial and hot reload
    /// alike — one line per offending entry per load.</summary>
    private static List<string> ReadDnsProviders(IReadOnlyList<string?> stored)
    {
        var kept = new List<string>(stored.Count);
        foreach (var raw in stored)
        {
            var entry = (raw ?? "").Trim();
            if (IdNet.Core.Dns.DnsForwarderGrammar.IsEntry(entry))
            {
                kept.Add(entry);
                continue;
            }

            if (IdNet.Core.Dns.DnsForwarderGrammar.IsNonPrivateHttpEntry(entry))
            {
                AppLog.Warn($"routing.json: {IdNet.Core.Dns.DnsForwarderGrammar.Error(entry)} — dropped from the DNS chain (plain http is allowed only to a LAN/private address)");
            }
        }

        return kept;
    }

    /// <summary>One incoming row in its stored form (the caller's already-shape-checked values): trims, normalizes the
    /// kind/action to their wire lowercase, canonicalizes ip matches (<see cref="Validate"/> catches what cannot
    /// normalize), mints a missing id and drops an inert node id from non-gateway rows.</summary>
    private static RuleRecord NormalizeRow(RuleRecord? raw)
    {
        // Normalize WITHOUT repairing: trim + lowercase + canonical CIDR + a minted id — an unparseable kind/action
        // stays exactly as sent so <see cref="Validate"/> names the row that broke, and an inert nodeId survives to
        // its own rejection. (The LENIENT path that drops garbage is the file LOAD — ReadRules — never a write.)
        var id = (raw?.Id ?? "").Trim();
        var kind = (raw?.Kind ?? "").Trim().ToLowerInvariant();
        var action = (raw?.Action ?? "").Trim().ToLowerInvariant();
        var match = (raw?.Match ?? "").Trim();
        var nodeId = FoldHexId((raw?.NodeId ?? "").Trim()); // node ids are lowercase hex — fold an uppercase paste
        if (ParseKind(kind) == RouteMatchKind.Ip && Ipv4Cidr.TryParse(match, out var parsed))
        {
            match = parsed.Cidr;
        }

        return new RuleRecord(
            id.Length > 0 ? id : Guid.NewGuid().ToString("N"),
            kind,
            match,
            action,
            nodeId.Length > 0 ? nodeId : null,
            raw?.Enabled == false ? false : null);
    }

    private void PersistLocked() // caller holds _gate
    {
        try
        {
            WriteFile(_path, new FileShape([.. _rules], _default, _observeDns == true ? true : null,
                _dnsMode, _dnsProviders, _transport, _direct));
        }
        catch (Exception e)
        {
            // Disk problem (#317): never throw half-way through a mutation — the slots are already assigned, and the
            // caller still has to swap the policy. The file is a mirror; the next successful save rewrites it whole.
            AppLog.Warn($"routing.json: could not save ({e.Message}) — the change is live in memory, the next save retries");
        }

        // Memory is authoritative: the event fires even when the disk write failed above (the file is a mirror).
        Changed?.Invoke();
    }

    /// <summary>The one writer: tmp+move (rename is atomic on POSIX) + the conventional 0600 mode.</summary>
    private static void WriteFile(string path, FileShape shape)
    {
        // #211: state dir 0700, file BORN 0600 through the shared secret writer (atomic tmp+move) — the old
        // after-move chmod exposed the published file at umask mode until it ran, and skipped Android.
        ServiceFiles.EnsureDirectory(Path.GetDirectoryName(path)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        ServiceFiles.WriteSecretFile(path, JsonSerializer.Serialize(shape));
    }

    /// <summary>The refusal for a <c>local</c> default (or live "this device" pick) over an enabled <c>block</c> row —
    /// one wording for every door (the save, the live pick).</summary>
    internal const string BlockNeedsTunnel = "a “block” row needs the tunnel as default — the refusal rides it; move the default off “local” or the block row out";

    /// <summary>Save-time validation of the MERGED table (file order is the policy): per-row kind/action/matrix/compile
    /// checks (the error names the rule index the caller sent), unique ids, one row per app, every <c>local</c> row
    /// before every flow row (the ordering law — the kernel applies "off the tunnel" BEFORE any of this runs), and the
    /// Default combinations (<c>local</c> base + a <c>block</c> row = the 400). Returns the first error, or null.</summary>
    internal static string? Validate(IReadOnlyList<RuleRecord> rows, string? @default)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var apps = new HashSet<string>(StringComparer.Ordinal);
        var firstFlow = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (r is null)
            {
                return $"rule #{i + 1}: expected an object of id, kind, match and action";
            }

            var kind = ParseKind((r.Kind ?? "").Trim().ToLowerInvariant());
            var action = ParseAction((r.Action ?? "").Trim().ToLowerInvariant());
            if (kind is null)
            {
                return $"rule #{i + 1}: kind must be app, domain or ip — “{(r.Kind ?? "").Trim()}” is not one";
            }

            if (action is null)
            {
                return $"rule #{i + 1}: action must be gateway, local or block — “{(r.Action ?? "").Trim()}” is not one";
            }

            var id = (r.Id ?? "").Trim();
            if (id.Length == 0 || !ids.Add(id))
            {
                return $"rule #{i + 1}: the id must be non-empty and unique";
            }

            var match = (r.Match ?? "").Trim();
            if (match.Length == 0)
            {
                return $"rule #{i + 1}: the match must not be empty";
            }

            var nodeId = (r.NodeId ?? "").Trim();
            switch (action, kind)
            {
                case (RouteActionKind.Gateway, RouteMatchKind.Ip):
                    return $"rule #{i + 1}: an ip row cannot send traffic to a gateway — ip rows go local or block";
                case (RouteActionKind.Gateway, _) when nodeId.Length == 0:
                    return $"rule #{i + 1}: a gateway row must name a node id";
                case (RouteActionKind.Gateway, _) when nodeId.Equals(Gateway.Local, StringComparison.OrdinalIgnoreCase):
                    return $"rule #{i + 1}: “{Gateway.Local}” is this device, not a node — a gateway row cannot name it; keep the row a local row";
                case (RouteActionKind.Local or RouteActionKind.Block, _) when nodeId.Length > 0:
                    return $"rule #{i + 1}: only a gateway row carries a node id";
            }

            switch (kind)
            {
                case RouteMatchKind.Domain:
                    if (ValidatePattern(match) is { } perr)
                    {
                        return $"rule #{i + 1}: {perr}";
                    }

                    break;
                case RouteMatchKind.Ip:
                    if (!Ipv4Cidr.TryParse(match, out _))
                    {
                        return $"rule #{i + 1}: “{match}” is not a valid IPv4 CIDR — expected form 'a.b.c.d/prefix'";
                    }

                    break;
                default: // App
                    if (!apps.Add(match))
                    {
                        return $"rule #{i + 1}: app “{match}” is already assigned — one row per app";
                    }

                    break;
            }

            if (action == RouteActionKind.Local)
            {
                if (r.IsEnabled && firstFlow >= 0)
                {
                    return $"rule #{i + 1}: a “local” row must come before every flow row (the first flow row is #{firstFlow + 1}) — “off the tunnel” is applied by the OS before any of this runs";
                }
            }
            else if (firstFlow < 0 && r.IsEnabled)
            {
                firstFlow = i; // the first ENABLED flow row — every enabled local row must sit before it
            }
        }

        if (CanonicalGatewayWord(@default) == Gateway.Local && rows.Any(r => r is not null && r.IsEnabled && (r.Action ?? "").Trim().ToLowerInvariant() == "block"))
        {
            return BlockNeedsTunnel;
        }

        return null;
    }

    /// <summary>One domain pattern's shape check, shared by <see cref="Validate"/> and the web API's dry-run
    /// <c>POST /api/routing/check</c>: the trimmed pattern must be non-empty, within the length cap and compile with
    /// the policy's options. Returns null when valid, otherwise the error message (without the "rule #N:" prefix).</summary>
    internal static string? ValidatePattern(string pattern)
    {
        pattern = (pattern ?? "").Trim();
        if (pattern.Length == 0)
        {
            return "the match must not be empty";
        }

        if (pattern.Length > MaxPatternLength)
        {
            return $"the pattern is longer than {MaxPatternLength} characters";
        }

        try { new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
        catch (ArgumentException ex) { return $"bad regex '{pattern}': {ex.Message}"; }

        return null;
    }

    public static RouteMatchKind? ParseKind(string wire) => wire switch
    {
        "app" => RouteMatchKind.App,
        "domain" => RouteMatchKind.Domain,
        "ip" => RouteMatchKind.Ip,
        _ => null,
    };

    public static string KindWire(RouteMatchKind kind) => kind switch
    {
        RouteMatchKind.App => "app",
        RouteMatchKind.Domain => "domain",
        _ => "ip",
    };

    public static RouteActionKind? ParseAction(string wire) => wire switch
    {
        "gateway" => RouteActionKind.Gateway,
        "local" => RouteActionKind.Local,
        "block" => RouteActionKind.Block,
        _ => null,
    };

    public static string ActionWire(RouteActionKind action) => action switch
    {
        RouteActionKind.Gateway => "gateway",
        RouteActionKind.Local => "local",
        _ => "block",
    };

    /// <summary>A stored/incoming default in its canonical form (see <see cref="CanonicalGatewayWord"/>); auto writes no key.</summary>
    private static string? CleanDefault(string? raw) => CanonicalGatewayWord(raw);

    /// <summary>A gateway word in canonical case (#317): trimmed; empty / <c>auto</c> (any case) → null; <c>local</c> /
    /// <c>block</c> (any case) → lowercase — the policy and the router compare them ordinally; an all-hex node id →
    /// lowercase (node ids are lowercase hex, the peer directory looks them up as given); anything else trimmed as is.</summary>
    internal static string? CanonicalGatewayWord(string? raw)
    {
        var v = (raw ?? "").Trim();
        if (v.Length == 0 || v.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (v.Equals(Gateway.Local, StringComparison.OrdinalIgnoreCase) || v.Equals("block", StringComparison.OrdinalIgnoreCase))
        {
            return v.ToLowerInvariant();
        }

        return FoldHexId(v);
    }

    /// <summary>An all-hex id folded to lowercase (the form <c>NodeIdHex</c> takes); anything else unchanged.</summary>
    private static string FoldHexId(string v) => v.Length > 0 && v.All(char.IsAsciiHexDigit) ? v.ToLowerInvariant() : v;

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
