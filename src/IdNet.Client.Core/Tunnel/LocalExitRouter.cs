using System.Net;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;

namespace IdNet.Client.Tunnel;

/// <summary>The dynamic per-destination routes of the local exit node (plan local-exit-node): the kernel decides, PER DESTINATION IP, whether traffic leaves through this machine's own internet or enters the tunnel — driven by what the session's DNS observation has seen and where its policy says to send it.
/// <para/>
/// Two modes, chosen by the EFFECTIVE default (the runtime preferred gateway when set, else the FROZEN connect target —
/// #347: a policy hot-reload moves the rows, never the default slot):
/// <list type="bullet">
/// <item><b>TUN-default</b> — a global default-via-tunnel is installed; an IP gets a bypass route only while its first matching rule says <see cref="Gateway.Local"/>.</item>
/// <item><b>LOCAL-default</b> — no global tunnel rule at all (everything exits directly); an IP gets an into-tunnel route only while its first matching rule names a real node, and an <c>ip → gateway</c> row's whole CIDR gets a PREFIX rule into the tunnel (issue #622) — the /32 sets stay walk-consistent around it (a leading local verdict over a prefix CIDR carves the observed IP back out with a /32 direct route).</item>
/// </list>
/// A REAL preferred gateway only replaces the default (plan rules-override-gateway-pick): it keeps the TUN-default base, yet per-destination bypass routes for local rules stay installed — matched rules outrank the selection, which covers unmatched traffic only. "First matching rule" is file order across ALL of the IP's live domains — the same precedence <c>PickExitPeer</c> applies, so kernel state always mirrors what the mesh would do with a packet that reaches it (a CDN address claimed by both kinds of rules follows its earliest rule).
/// <para/>
/// Every change source (connect, policy hot-reload — the rows —, map <see cref="IpDomainMap.Changed"/>) funnels into one diff-based pass that runs on the router's DEDICATED route-install thread (#645): the map's Changed event and the grace timer only <see cref="RouteInstallDispatcher.Signal">signal</see> it (a DNS-churn burst coalesces into at most one pass per ~250 ms window), and an explicit <see cref="Apply"/> runs through it and waits — so the blocking <c>ip rule</c> calls never occupy a pool thread, and the pass stays idempotent over failures: an IP whose route add failed stays out of "applied" and is retried on the next change. The applied sets are mirrored to a state file so crash recovery (<c>cleanup-routing</c>, another process) can remove what a killed run left behind.
/// <para/>A DIRECT carve-out is a route AND a leak-guard allow (spec #373): <see cref="IClientPlatform.AddCarveAllow"/> rides with the direct set so the two never diverge at a stable point. And a departed mapping's route (and allow) survives for <see cref="DefaultGraceSeconds"/> — a short-TTL domain's connection must not drop the moment its observation expires; the deadline fires on the router's own timer, and a contradicting observation removes it immediately.</summary>
public sealed class LocalExitRouter : IDisposable
{
    /// <summary>Spec #373: how long a carved route (and its guard allow) survives its mapping's expiry without a contradicting observation — long enough to bridge a browser's DNS-cache cycle for a short-TTL domain, short enough that a moved address stops steering quickly. Tests inject smaller values.</summary>
    public const int DefaultGraceSeconds = 120;

    private readonly IClientPlatform _platform;
    private readonly Func<RoutePolicy?> _policyProvider; // the shared compiled table, read live (hot reloads included)
    private readonly IpDomainMap? _map;                        // null = no observation this session — nothing to route per-destination
    private readonly Func<string?> _preferredProvider;         // the mesh node's current preferred gateway (null = auto-pick) — connect-frozen since #347 removed the runtime setter
    private readonly string? _connectDefault;                  // #347: the session's FROZEN exit target (the routing table's Default at connect) — the default slot every apply reads
    private readonly Action<string> _diag;
    private readonly string _statePath;
    private readonly Func<IPAddress, bool>? _excluded;         // IPs another session-owned helper routes (plan client-dns-modes: pinned DoH provider addresses) — never ours to add or remove
    private readonly string? _missingDefault;                  // plan route-mode-selector: what an unset policy default means; null = no default (auto — the engine passes null since plan full-tunnel-app-domain-rules)
    private readonly bool _noCarveOuts;                        // plan macos-app-groups: app mode — the effective default is tracked, but no route is ever installed or removed
    private readonly int _graceSeconds;                        // spec #373: how long a departed carve-out (route + allow) outlives its expired mapping
    private readonly Dictionary<IPAddress, DateTime> _grace = []; // spec #373: departed IPs still under grace → their removal deadline (one dict for both sets — an IP is wanted in at most one of them)
    private Timer? _graceTimer;                                // spec #373: single-shot, rescheduled to the earliest deadline — an expiry must not wait for the next map event

    private readonly object _gate = new();
    private readonly RouteInstallDispatcher _installs;     // #645: the dedicated route-install thread — map changes and grace deadlines SIGNAL it (coalesced); an explicit Apply() runs through it and waits. The blocking platform calls never ride a pool thread.
    private int _passCount;                                // #645 test seam support: install passes ran (Interlocked) — the coalescing bound is observable without watching the kernel
    private bool _isLocalMode;          // which base this session runs under — drives Install/RemoveGlobalTunnelDefault on a switch
    private bool _disposed;             // spec #373: teardown ran — an Apply that waited the gate out recomputes nothing (ApplyLocked returns)
    private HashSet<IPAddress> _appliedDirect = [];  // what the kernel currently has, per our last successful apply: diff source AND state-file content
    private HashSet<IPAddress> _appliedTunnel = [];
    private HashSet<string> _appliedTunnelPrefixes = []; // issue #622: the CIDR prefix rules (LOCAL mode only) — canonical CIDR strings, same diff/state role as the /32 sets

    /// <param name="initialLocalMode">Whether the session's base install was already done in local-default mode (the engine chose it at connect time).</param>
    /// <param name="excluded">Destinations owned by another route owner (the DoH provider routes, plan client-dns-modes) — skipped when computing the per-IP sets, so the two owners never add/remove the same route. Null = none.</param>
    /// <param name="missingDefault">Plan route-mode-selector: the default to assume while neither a preferred gateway nor the policy names one. Null = no default (TUN-default), what the engine passes since plan full-tunnel-app-domain-rules (a missing default is auto).</param>
    /// <param name="noCarveOuts">Plan macos-app-groups: the macOS app mode — the session keeps the TUN base whatever the default and every
    /// direct verdict is made per flow in the mesh node (reflected), so this router only tracks the effective default
    /// (<see cref="IsLocalDefault"/>, what the API reports as the active gateway): it never calls <c>Install/RemoveGlobalTunnelDefault</c>,
    /// <c>AddDirectRoute</c> or <c>AddTunnelRoute</c>. <paramref name="initialLocalMode"/> is then the effective
    /// default at connect, not the base. False = the routing router above, unchanged.</param>
    /// <param name="connectDefault">#347: the session's FROZEN exit target — the routing table's <c>Default</c> as it stood at
    /// connect (<c>"local"</c> | a node id | <c>"block"</c> | null = auto). The default slot every apply reads: a policy
    /// hot-reload moves the rows (read live), never this. Null = the engine froze no target (auto or an exit-role session).</param>
    /// <param name="graceSeconds">Spec #373: how long a departed carve-out (its route and its guard allow) survives its expired mapping before the router removes it. 0 = no grace — an expired mapping's route dies on the next apply. Tests inject small values.</param>
    public LocalExitRouter(IClientPlatform platform, Func<RoutePolicy?> policyProvider, IpDomainMap? map, Func<string?> preferredProvider, Action<string> diag, string statePath, bool initialLocalMode,
        Func<IPAddress, bool>? excluded = null, string? missingDefault = null, bool noCarveOuts = false, string? connectDefault = null, int graceSeconds = DefaultGraceSeconds)
    {
        _noCarveOuts = noCarveOuts;
        _graceSeconds = Math.Max(0, graceSeconds);
        _missingDefault = missingDefault;
        _excluded = excluded;
        _connectDefault = connectDefault;
        _platform = platform;
        _policyProvider = policyProvider;
        _map = map;
        _preferredProvider = preferredProvider;
        _diag = diag;
        _statePath = statePath;
        _isLocalMode = initialLocalMode;
        _installs = new RouteInstallDispatcher("idnet-local-exit-routes", TimeSpan.FromMilliseconds(RouteInstallDispatcher.DefaultCoalesceMilliseconds),
            e => _diag($"a route-install pass failed: {e.Message}")); // #645: one dedicated thread runs every pass — a hung install never eats a pool thread
        if (_map is { } m)
        {
            m.Changed += OnMapChanged; // fires outside the map's locks (see IpDomainMap.Record/Sweep), so re-entering it from Apply() cannot deadlock — and Dispose unsubscribes, so a torn-down session never leaks its handler onto a fresh map
        }
    }

    private void OnMapChanged() => _installs.Signal(ApplyPass); // #645: signal only — the dedicated install thread does the diff + install, a burst of answers coalesces into at most one pass per window, and no answer's thread ever runs a blocking `ip rule`

    /// <summary>Raised after an <see cref="Apply"/> pass actually switched the base mode (argument: now local-default) — other
    /// session route owners whose needs depend on the base (the DoH provider routes, plan client-dns-modes) re-apply on it.
    /// Fires on the router's route-install thread (#645) while this router's lock is held: handlers must not call back into this router.</summary>
    public event Action<bool>? ModeChanged; // marshalled through _gate; a no-op diff is cheap (Record fires on every answer even when only an expiry moved)

    /// <summary>#645 test seam: how many install passes ran — each explicit <see cref="Apply"/> and each coalesced
    /// signal burst. The coalescing bound is observable without watching the kernel: a churn burst of N answers
    /// converges in about one pass per window, not N.</summary>
    internal int ApplyPassCount => Volatile.Read(ref _passCount);

    /// <summary>Whether the session currently runs in local-default mode (everything direct unless carved into the tunnel).</summary>
    public bool IsLocalDefault { get { lock (_gate) { return _isLocalMode; } } private set => _isLocalMode = value; }

    /// <summary>Read-only (spec #300 route trace): whether the last apply installed a per-destination bypass route for
    /// <paramref name="ip"/> — the OS sends it out this device before the tunnel sees it.</summary>
    public bool HasDirectRoute(IPAddress ip) { lock (_gate) { return _appliedDirect.Contains(ip); } }

    /// <summary>Read-only (spec #300 route trace): whether the last apply installed an into-tunnel route for
    /// <paramref name="ip"/> (local-default mode carves only these into the tunnel).</summary>
    public bool HasTunnelRoute(IPAddress ip) { lock (_gate) { return _appliedTunnel.Contains(ip); } }

    /// <summary>Read-only (spec #300 route trace): whether the last apply installed an into-tunnel PREFIX rule whose
    /// CIDR contains <paramref name="ip"/> (issue #622: under the LOCAL base an ip→gateway row's whole CIDR rides the
    /// tunnel as one prefix rule, so a destination inside it has no /32 of its own — <see cref="HasTunnelRoute"/> stays
    /// false for it, yet the kernel still hands it to the tunnel). IPv4 only — the data plane is IPv4; the prefix set is
    /// LOCAL-only, so this answers false under the TUN base.</summary>
    public bool HasTunnelPrefixRoute(IPAddress ip)
    {
        lock (_gate)
        {
            if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return false;
            }

            var u = Ipv4Cidr.ToUInt32(ip);
            foreach (var cidr in _appliedTunnelPrefixes)
            {
                if (Ipv4Cidr.TryParse(cidr, out var parsed) && Ipv4Cidr.Contains(parsed, u))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Spec #373: the applied DIRECT set — every destination whose bypass route AND guard allow are live,
    /// grace-retained departures included (they are kernel state until removed). The leak guard's arm/refresh
    /// re-syncs the platform's carve-out surface (macOS' pf runtime table) from it; read-only.</summary>
    internal IReadOnlyList<IPAddress> AppliedDirect { get { lock (_gate) { return [.. _appliedDirect]; } } }

    /// <summary>(Re-)compute the desired routing from live policy + observation and apply only the delta. Called on connect, after a preferred-gateway switch, on policy hot-reload, and from the map's Changed event — the pass itself runs on the router's dedicated route-install thread (#645): this call queues it and WAITS for it, preserving the synchronous "returns converged" contract every caller and test rides (the engine's ordering — rows landed before the state frame fires — depends on it).</summary>
    public void Apply() => _installs.Run(ApplyPass);

    /// <summary>One install pass (#645): the whole diff under the router's lock, run by the dedicated route-install
    /// thread — never by an answer's thread, a pool thread or the caller's. The pass counter rides here so the
    /// coalescing bound is observable (ApplyPassCount).</summary>
    private void ApplyPass()
    {
        Interlocked.Increment(ref _passCount);
        lock (_gate)
        {
            ApplyLocked();
        }
    }

    private void ApplyLocked()
    {
        // Spec #373: teardown owns the session now — a grace-timer callback or map event that fired just before Dispose
        // waits on the gate and must not recompute the want sets from the still-live map/policy provider (the engine
        // disposes the router before the map) and re-add the routes + carve allows teardown just removed, nor recreate
        // the state file via SaveState.
        if (_disposed) { return; }

        var policy = _policyProvider();
        var preferred = _preferredProvider();

        // #347: the default slot is FROZEN at connect — the engine hands the session's frozen target in, and a hot reload
        // moves the rows (read live below) but never this. A real (non-local) frozen target forces the TUN-default base;
        // per-IP rule routes below still apply.
        var globalPickActive = preferred is not null && preferred != Gateway.Local;
        var wantLocalMode = !globalPickActive && (preferred ?? _connectDefault ?? _missingDefault) == Gateway.Local;

        if (_noCarveOuts)
        {
            IsLocalDefault = wantLocalMode; // plan macos-app-groups: app mode — the node decides per flow; no base switch, no route, nothing to save
            return;
        }

        // Mode switch first — it changes what the per-IP sets mean below. On failure keep the old mode and skip this round: the next change retries everything.
        if (wantLocalMode != _isLocalMode)
        {
            try
            {
                if (wantLocalMode)
                {
                    _platform.RemoveGlobalTunnelDefault(); // TUN → LOCAL: drop the catch-all; into-tunnel routes below take over per destination
                }
                else
                {
                    _platform.InstallGlobalTunnelDefault();              // LOCAL → TUN: restore it — order vs the sets does not matter, both converge on this same pass
                }
            }
            catch (Exception e) { _diag($"could not switch the routing mode: {e.Message}"); return; }
        }
        var switched = wantLocalMode != _isLocalMode;
        IsLocalDefault = wantLocalMode;
        if (switched)
        {
            _grace.Clear(); // spec #373: the base moved — every applied route re-converges on this pass; a stale deadline would hold a route the new mode does not want (and its timer is rescheduled below)
        }

        // Issue #622: the ip rows' CIDR prefix rules — the LOCAL base's into-tunnel set for whole subnets.
        // Desired = the enabled ip→gateway rows' CIDRs, minus any contained in an enabled ip→local row AHEAD of
        // them (the table says local — under LOCAL base that space is direct anyway). TUN mode: empty — the
        // catch-all supersedes every prefix rule. Table-derived: no grace window; a CIDR leaves on row
        // delete/disable/mode switch and its rule goes on this same pass.
        var wantPrefixes = new HashSet<string>(StringComparer.Ordinal);
        var prefixCidrs = new List<Ipv4Cidr.Parsed>();
        if (_isLocalMode && policy is { } pol)
        {
            var localAhead = new List<Ipv4Cidr.Parsed>(); // enabled ip→local rows seen so far, in file order
            foreach (var r in pol.Rows)
            {
                if (!r.Enabled || r.Kind != RouteMatchKind.Ip || !Ipv4Cidr.TryParse(r.Match, out var cidr))
                {
                    continue;
                }

                if (r.Action == RouteActionKind.Local)
                {
                    localAhead.Add(cidr);
                }
                else if (r.Action == RouteActionKind.Gateway && !localAhead.Any(l => l.PrefixLen <= cidr.PrefixLen && Ipv4Cidr.Contains(l, cidr.Network)))
                {
                    prefixCidrs.Add(cidr); // canonical form — the policy compiled the row's match masked
                    wantPrefixes.Add(cidr.Cidr);
                }
            }
        }

        var wantDirect = new HashSet<IPAddress>();
        var wantTunnel = new HashSet<IPAddress>();
        if (_map is { } map)
        {
            foreach (var ip in map.LiveIps())
            {
                if (_excluded?.Invoke(ip) == true)
                {
                    continue; // another owner's route (plan client-dns-modes) — leave it alone
                }

                var firstRule = FirstRuleGateway(policy, ip, map.DomainsFor(ip)); // file order across the IP's destination AND its live domains — PickExitPeer's precedence
                if (firstRule is null)
                {
                    continue; // no rule opinion → follows the mode default: tunnel in TUN-mode, direct in LOCAL-mode. Nothing to install either way.
                }

                if (_isLocalMode)
                {
                    if (firstRule != Gateway.Local)
                    {
                        if (!InAnyPrefix(ip, prefixCidrs)) { wantTunnel.Add(ip); } // issue #622: a prefix rule already carries the whole CIDR into the tunnel — the /32 would be redundant
                    }
                    else if (InAnyPrefix(ip, prefixCidrs))
                    {
                        wantDirect.Add(ip); // issue #622: a leading local verdict over a prefix CIDR — the /32 direct override (PrioDirect 98 outranks the prefix rule at 100): the kernel and the walk stay consistent, no blackhole
                    }
                }   // LOCAL-default: a real-node rule carves it INTO the mesh; local = already direct
                else if (firstRule == Gateway.Local)
                {
                    wantDirect.Add(ip);                     // TUN-default: only an explicit local rule carves it OUT
                }
            }
        }

        ApplySet(ref _appliedTunnel, wantTunnel, wantDirect, _platform.AddTunnelRoute, _platform.RemoveTunnelRoute, "tunnel", switched ? null : _grace);
        // Spec #373: a direct carve-out is a route AND a guard allow — the allow rides with the route (allow first: a failed
        // route leaves a harmless allow, retried on the next change; the route first on removal: a stale allow is inert without it).
        ApplySet(ref _appliedDirect, wantDirect, wantTunnel, AddDirectWithCarveAllow, RemoveDirectWithCarveAllow, "direct", switched ? null : _grace);
        ApplyPrefixSet(wantPrefixes); // issue #622: table-derived — no grace, the diff converges on this pass

        SaveState();
        RescheduleGraceTimer(); // spec #373: deadline-driven removals fire on their own — no waiting for the next map event
        if (switched)
        {
            try { ModeChanged?.Invoke(wantLocalMode); } catch (Exception e) { _diag($"a mode-change listener failed: {e.Message}"); } // after our own sets converged — the listener's routes never race ours
        }
    }

    /// <summary>Spec #373: the direct set's add/remove composed with the leak-guard allow — the two move together so they never diverge at a stable point.</summary>
    private void AddDirectWithCarveAllow(IPAddress ip) { _platform.AddCarveAllow(ip); _platform.AddDirectRoute(ip); }
    private void RemoveDirectWithCarveAllow(IPAddress ip) { _platform.RemoveDirectRoute(ip); _platform.RemoveCarveAllow(ip); }

    private void ApplySet(ref HashSet<IPAddress> applied, HashSet<IPAddress> wanted, HashSet<IPAddress> opposed, Action<IPAddress> add, Action<IPAddress> remove, string what, Dictionary<IPAddress, DateTime>? grace = null)
    {
        var now = DateTime.UtcNow;
        foreach (var item in applied.Except(wanted).ToList())
        {
            if (opposed.Contains(item)) { remove(item); applied.Remove(item); grace?.Remove(item); continue; } // spec #373: the policy moved it to the other set — no grace, it goes now
            if (grace is { } g && g.TryGetValue(item, out var deadline))
            {
                if (deadline > now) { continue; } // spec #373: still under grace — the route (and its allow) outlives the expired mapping until the deadline
                g.Remove(item);                  // grace expired — this pass removes it
            }
            else if (grace is not null)
            {
                var fresh = now.AddSeconds(_graceSeconds);
                if (fresh > now) { grace[item] = fresh; continue; } // first departure — the grace window starts now (grace 0 falls through: no window at all)
            }

            remove(item); applied.Remove(item); // removes are best-effort by platform contract — drop either way; a stale route dies with cleanup-routing
        }

        if (grace is { } g2) { foreach (var item in wanted) { g2.Remove(item); } } // spec #373: re-observed — a stale deadline must not fire after a later departure

        foreach (var item in wanted.Except(applied))
        {
            try { add(item); applied.Add(item); }   // throws on failure → stays out of "applied" and is retried on the next change
            catch (Exception e) { _diag($"could not install a {what} route for {item}: {e.Message}"); }
        }
    }

    /// <summary>Issue #622: the prefix rules' diff — table-derived, so NO grace window: a CIDR leaves the
    /// table (row deleted/disabled, or the base switched to TUN) and its rule goes on this same pass. Adds
    /// throw on failure → the CIDR stays out of "applied" and is retried on the next change, like the /32 sets.</summary>
    private void ApplyPrefixSet(HashSet<string> wanted)
    {
        foreach (var cidr in _appliedTunnelPrefixes.Except(wanted).ToList())
        {
            _platform.RemoveTunnelPrefixRoute(cidr); // best effort by platform contract — drop either way; a stale rule dies with cleanup-routing
            _appliedTunnelPrefixes.Remove(cidr);
        }

        foreach (var cidr in wanted.Except(_appliedTunnelPrefixes))
        {
            try { _platform.AddTunnelPrefixRoute(cidr); _appliedTunnelPrefixes.Add(cidr); }
            catch (Exception e) { _diag($"could not install a prefix tunnel route for {cidr}: {e.Message}"); }
        }
    }

    /// <summary>Issue #622: whether a destination falls inside any of the desired prefix CIDRs — the /32
    /// sets' walk-consistency test (skip the redundant /32 a prefix rule already carries; carve back out the
    /// observed IP a leading local verdict keeps direct). IPv4 only — the data plane is IPv4.</summary>
    private static bool InAnyPrefix(IPAddress ip, List<Ipv4Cidr.Parsed> cidrs)
    {
        if (cidrs.Count == 0 || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        var u = Ipv4Cidr.ToUInt32(ip);
        return cidrs.Any(c => Ipv4Cidr.Contains(c, u));
    }

    /// <summary>Spec #373: the grace deadlines get their own single-shot timer — an expired mapping's route must come down at
    /// its deadline even when nothing else fires <see cref="IpDomainMap.Changed"/> (a quiet session with one departed IP).
    /// Rescheduled on every apply; disposed with the router. Called under <see cref="_gate"/>.</summary>
    private void RescheduleGraceTimer()
    {
        _graceTimer?.Dispose();
        _graceTimer = null;
        if (_grace.Count == 0 || _graceSeconds <= 0) { return; }

        var due = _grace.Values.Min() - DateTime.UtcNow;
        if (due < TimeSpan.Zero) { due = TimeSpan.Zero; }
        _graceTimer = new Timer(_ => { try { _installs.Signal(ApplyPass); } catch { /* Signal never throws by contract — a bare timer callback that threw would take the process down */ } }, null, due, Timeout.InfiniteTimeSpan); // #645: the deadline SIGNALS the dedicated install thread — the removal pass runs there, never on the timer's pool callback
    }

    /// <summary>Session end: remove everything we installed (best effort, never throws), stop listening for map changes and clear the state file. The global rule itself is removed by TeardownFullTunnel.</summary>
    public void Dispose()
    {
        if (_map is { } m)
        {
            try { m.Changed -= OnMapChanged; } catch { /* already gone */ } // unsubscribe BEFORE removing routes: a racing Record must not re-apply after teardown owns the session
        }

        _installs.Stop(); // #645: the dedicated install thread ends after the queue drains — before the teardown below, so an in-flight pass finishes (it holds _gate) and no signaled pass re-applies afterwards

        lock (_gate)
        {
            _disposed = true; // spec #373: first — any ApplyLocked waiting on this gate (timer callback, map event) recomputes nothing once it gets it
            _graceTimer?.Dispose(); // spec #373: stop the deadline fires before the sets come down — the flag above makes any already-in-flight callback a no-op
            _graceTimer = null;

            foreach (var ip in _appliedTunnel.ToList())
            {
                _platform.RemoveTunnelRoute(ip); // best effort — a failure must not block teardown; cleanup-routing covers the rest
            }

            foreach (var cidr in _appliedTunnelPrefixes.ToList())
            {
                _platform.RemoveTunnelPrefixRoute(cidr); // issue #622: the prefix rules go with the /32 sets — cleanup-routing covers the rest
            }

            foreach (var ip in _appliedDirect.ToList())
            {
                _platform.RemoveDirectRoute(ip);
                _platform.RemoveCarveAllow(ip); // spec #373: the guard allow is session-scoped — it goes with its route (and with grace-retained entries too: they are kernel state)
            }

            _grace.Clear();
            _appliedTunnel = []; _appliedDirect = []; _appliedTunnelPrefixes = [];
        }
        DeleteStateFile(_statePath);
    }

    /// <summary>Crash recovery for <c>cleanup-routing</c> (a separate process with no live session): remove whatever a killed run left behind, per the state file. Never throws.</summary>
    public static void CleanupLeftovers(IClientPlatform platform, string? statePath = null)
    {
        var path = statePath ?? ConfigPaths.File("local-exit-routes.json"); // next to routing.json — one shared file: only one session runs at a time
        try
        {
            if (File.Exists(path))
            {
                State? loaded;
                try { loaded = JsonSerializer.Deserialize<State>(File.ReadAllText(path)); } catch { loaded = null; } // corrupt → treat as "nothing to clean"; the file is deleted below either way
                if (loaded is not null)
                {
                    foreach (var s in loaded.Tunnel)
                    {
                        if (Parse(s) is { } ip)
                        {
                            RemoveQuietly(() => platform.RemoveTunnelRoute(ip));
                        }
                    }
                }

                if (loaded is not null)
                {
                    foreach (var cidr in loaded.TunnelPrefixes ?? [])
                    {
                        RemoveQuietly(() => platform.RemoveTunnelPrefixRoute(cidr)); // issue #622: the prefix entries go with the /32 sets
                    }
                }

                if (loaded is not null)
                {
                    foreach (var s in loaded.Direct)
                    {
                        if (Parse(s) is { } ip)
                        {
                            RemoveQuietly(() => platform.RemoveDirectRoute(ip));
                            RemoveQuietly(() => platform.RemoveCarveAllow(ip)); // spec #373: the state file's Direct list is the carved set — its guard allows go with it
                        }
                    }
                }
            }
        }
        catch { /* crash recovery must never throw — a stale route dies at reboot; a broken cleanup would be worse */ }

        static void RemoveQuietly(Action remove) { try { remove(); } catch { /* best effort by contract */ } }
        static IPAddress? Parse(string s) { try { return IPAddress.Parse(s); } catch { return null; } } // an unparseable entry is skipped, not fatal — and its route (if any) dies at reboot

        DeleteStateFile(path);
    }

    private sealed record State(IReadOnlyList<string> Direct, IReadOnlyList<string> Tunnel, IReadOnlyList<string>? TunnelPrefixes = null); // strings: IPAddress has no stable default JSON shape across runtimes we must interoperate with on disk; TunnelPrefixes (issue #622) is absent in files a pre-#622 run wrote and reads as none

    /// <summary>The applied sets as JSON on disk (atomic temp+rename like the other stores) — crash recovery's only memory of what we installed.</summary>
    private void SaveState()
    {
        try
        {
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir); // ConfigPaths does not create it on purpose; first write owns it
            }

            var tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new State(
                [.. _appliedDirect.Select(ip => ip.ToString())],
                [.. _appliedTunnel.Select(ip => ip.ToString())],
                [.. _appliedTunnelPrefixes]))); // issue #622: the prefix entries ride the same mirror — crash recovery removes them too
            File.Move(tmp, _statePath, overwrite: true); // atomic on POSIX and Windows alike — a crash never leaves a half-written file
        }
        catch (Exception e) { _diag($"could not persist the local-exit route state: {e.Message}"); } // losing the mirror degrades only CRASH recovery; live teardown still works from memory
    }

    private static void DeleteStateFile(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch { /* best effort */ }
    }

    /// <summary>The gateway of the FIRST row matching this destination or any of these domains (file order), or null
    /// when no row matches — the intent read that decides which IPs are carved out of / into the tunnel (plan
    /// local-exit-node, table form by plan one-routing-table #283; issue #622 made it destination-aware: an ip row's
    /// CIDR matches the packet's destination exactly as the walk sees it, so the /32 sets follow the walk's real
    /// first match). Unlike the candidate list this never consults the default; a block row answers nothing here
    /// (refusals are the packet path's business, not the kernel route pass's).</summary>
    private static string? FirstRuleGateway(RoutePolicy? policy, IPAddress ip, IReadOnlyCollection<string>? domains)
    {
        if (policy is null)
        {
            return null;
        }

        foreach (var d in policy.Matches(RouteQuery.ForKernel(ip, domains)))
        {
            if (d.Kind == RouteActionKind.Gateway && d.NodeId is { } id)
            {
                return id;
            }

            if (d.Kind == RouteActionKind.Local)
            {
                return Gateway.Local;
            }
        }

        return null;
    }
}
