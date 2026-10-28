using System.Net;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.Platform;

namespace IdNet.Client.Tunnel;

/// <summary>The dynamic per-destination routes of the local exit node (plan local-exit-node): the kernel decides, PER DESTINATION IP, whether traffic leaves through this machine's own internet or enters the tunnel — driven by what the session's DNS observation has seen and where its policy says to send it.
/// <para/>
/// Two modes, chosen by the EFFECTIVE default (the runtime preferred gateway when set, else the persisted one):
/// <list type="bullet">
/// <item><b>TUN-default</b> — a global default-via-tunnel is installed; an IP gets a bypass route only while its first matching rule says <see cref="Gateway.Local"/>.</item>
/// <item><b>LOCAL-default</b> — no global tunnel rule at all (everything exits directly); an IP gets an into-tunnel route only while its first matching rule names a real node.</item>
/// </list>
/// A REAL preferred gateway only replaces the default (plan rules-override-gateway-pick): it keeps the TUN-default base, yet per-destination bypass routes for local rules stay installed — matched rules outrank the selection, which covers unmatched traffic only. "First matching rule" is file order across ALL of the IP's live domains — the same precedence <c>PickExitPeer</c> applies, so kernel state always mirrors what the mesh would do with a packet that reaches it (a CDN address claimed by both kinds of rules follows its earliest rule).
/// <para/>
/// Every change source (connect, preferred-gateway switch, policy hot-reload, map <see cref="IpDomainMap.Changed"/>, advertised-subnet directory changes) funnels into one marshalled <see cref="Apply"/> that recomputes the desired sets and applies only the delta — idempotent over failures: an IP whose route add failed stays out of "applied" and is retried on the next change. The applied sets are mirrored to a state file so crash recovery (<c>cleanup-routing</c>, another process) can remove what a killed run left behind.
/// <para/>
/// Advertised LAN subnets (plan exit-node-lan-access): in LOCAL-default mode every CIDR some gateway says it can reach gets an into-tunnel rule of its own — that is the only way such traffic enters the mesh without a catch-all; in TUN-default mode the set is empty because the catch-all already covers everything. A platform without CIDR routing (macOS/Windows v1) refuses once and keeps working with per-IP rules.</summary>
public sealed class LocalExitRouter : IDisposable
{
    private readonly IClientPlatform _platform;
    private readonly Func<ExitRoutingPolicy?> _policyProvider; // the shared policy, read live (hot reloads included)
    private readonly IpDomainMap? _map;                        // null = no observation this session — nothing to route per-destination
    private readonly Func<string?> _preferredProvider;         // the mesh node's current preferred gateway (null = auto-pick)
    private readonly Action<string> _diag;
    private readonly string _statePath;
    private readonly Func<IPAddress, bool>? _excluded;         // IPs another session-owned helper routes (plan client-dns-modes: pinned DoH provider addresses) — never ours to add or remove
    private readonly Func<IReadOnlyList<string>>? _advertisedSubnetsProvider; // plan exit-node-lan-access: the directory's currently advertised LAN CIDRs, read live
    private readonly string? _missingDefault;                  // plan route-mode-selector: what an unset policy default means; null = no default (auto — the engine passes null since plan full-tunnel-app-domain-rules)
    private readonly bool _noCarveOuts;                        // plan macos-app-groups: app mode — the effective default is tracked, but no route is ever installed or removed

    private readonly object _gate = new();
    private bool _isLocalMode;          // which base this session runs under — drives Install/RemoveGlobalTunnelDefault on a switch
    private HashSet<IPAddress> _appliedDirect = [];  // what the kernel currently has, per our last successful apply: diff source AND state-file content
    private HashSet<IPAddress> _appliedTunnel = [];
    private HashSet<string> _appliedSubnets = [];    // plan exit-node-lan-access: advertised CIDRs with an into-tunnel rule installed — same diff/state role as the IP sets
    private bool _subnetsUnsupported;   // set once when the platform refuses CIDR rules (macOS/Windows v1) — subnet application stops for this session, per-IP routing keeps working

    /// <param name="initialLocalMode">Whether the session's base install was already done in local-default mode (the engine chose it at connect time).</param>
    /// <param name="excluded">Destinations owned by another route owner (the DoH provider routes, plan client-dns-modes) — skipped when computing the per-IP sets, so the two owners never add/remove the same route. Null = none.</param>
    /// <param name="advertisedSubnetsProvider">Plan exit-node-lan-access: live source of the LAN CIDRs gateways currently advertise reaching (the mesh directory's snapshot) — installed as into-tunnel rules in LOCAL-default mode only. Null/empty = nothing to install; a change is picked up on the next <see cref="Apply"/> (the engine re-applies from the node's subnet-routes event).</param>
    /// <param name="missingDefault">Plan route-mode-selector: the default to assume while neither a preferred gateway nor the policy names one. Null = no default (TUN-default), what the engine passes since plan full-tunnel-app-domain-rules (a missing default is auto).</param>
    /// <param name="noCarveOuts">Plan macos-app-groups: the macOS app mode — the session keeps the TUN base whatever the default and every
    /// direct verdict is made per flow in the mesh node (reflected), so this router only tracks the effective default
    /// (<see cref="IsLocalDefault"/>, what the API reports as the active gateway): it never calls <c>Install/RemoveGlobalTunnelDefault</c>,
    /// <c>AddDirectRoute</c>, <c>AddTunnelRoute</c> or <c>AddTunnelSubnet</c>. <paramref name="initialLocalMode"/> is then the effective
    /// default at connect, not the base. False = the routing router above, unchanged.</param>
    public LocalExitRouter(IClientPlatform platform, Func<ExitRoutingPolicy?> policyProvider, IpDomainMap? map, Func<string?> preferredProvider, Action<string> diag, string statePath, bool initialLocalMode,
        Func<IPAddress, bool>? excluded = null, Func<IReadOnlyList<string>>? advertisedSubnetsProvider = null, string? missingDefault = null, bool noCarveOuts = false)
    {
        _noCarveOuts = noCarveOuts;
        _missingDefault = missingDefault;
        _excluded = excluded;
        _advertisedSubnetsProvider = advertisedSubnetsProvider;
        _platform = platform;
        _policyProvider = policyProvider;
        _map = map;
        _preferredProvider = preferredProvider;
        _diag = diag;
        _statePath = statePath;
        _isLocalMode = initialLocalMode;
        if (_map is { } m)
        {
            m.Changed += OnMapChanged; // fires outside the map's locks (see IpDomainMap.Record/Sweep), so re-entering it from Apply() cannot deadlock — and Dispose unsubscribes, so a torn-down session never leaks its handler onto a fresh map
        }
    }

    private void OnMapChanged() => Apply();

    /// <summary>Raised after an <see cref="Apply"/> pass actually switched the base mode (argument: now local-default) — other
    /// session route owners whose needs depend on the base (the DoH provider routes, plan client-dns-modes) re-apply on it.
    /// Fires on the applying thread while this router's lock is held: handlers must not call back into this router.</summary>
    public event Action<bool>? ModeChanged; // marshalled through _gate; a no-op diff is cheap (Record fires on every answer even when only an expiry moved)

    /// <summary>Whether the session currently runs in local-default mode (everything direct unless carved into the tunnel).</summary>
    public bool IsLocalDefault { get { lock (_gate) { return _isLocalMode; } } private set => _isLocalMode = value; }

    /// <summary>(Re-)compute the desired routing from live policy + observation and apply only the delta. Called on connect, after a preferred-gateway switch, on policy hot-reload, and from the map's Changed event — all marshalled through one lock.</summary>
    public void Apply()
    {
        lock (_gate)
        {
            ApplyLocked();
        }
    }

    private void ApplyLocked()
    {
        var policy = _policyProvider();
        var preferred = _preferredProvider();

        // A real (non-local) pick forces the TUN-default base (it replaces the policy default); per-IP rule routes below still apply.
        var globalPickActive = preferred is not null && preferred != Gateway.Local;
        var wantLocalMode = !globalPickActive && (preferred ?? policy?.Default ?? _missingDefault) == Gateway.Local;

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

                var firstRule = policy?.FirstRuleMatch(map.DomainsFor(ip)); // file order across all of the IP's live domains — PickExitPeer's precedence
                if (firstRule is null)
                {
                    continue; // no rule opinion → follows the mode default: tunnel in TUN-mode, direct in LOCAL-mode. Nothing to install either way.
                }

                if (_isLocalMode)
                {
                    if (firstRule != Gateway.Local)
                    {
                        wantTunnel.Add(ip);
                    }
                }   // LOCAL-default: a real-node rule carves it INTO the mesh; local = already direct
                else if (firstRule == Gateway.Local)
                {
                    wantDirect.Add(ip);                     // TUN-default: only an explicit local rule carves it OUT
                }
            }
        }

        ApplySet(ref _appliedTunnel, wantTunnel, _platform.AddTunnelRoute, _platform.RemoveTunnelRoute, "tunnel");
        ApplySet(ref _appliedDirect, wantDirect, _platform.AddDirectRoute, _platform.RemoveDirectRoute, "direct");

        // Advertised LAN subnets (plan exit-node-lan-access): LOCAL-default only — without the catch-all these rules are what puts that traffic in the mesh; TUN-default wants none. The user's own localSubnets bypass rules sit at a lower priority and still win over them (see plan Risks).
        var wantSubnets = new HashSet<string>(StringComparer.Ordinal);
        if (_isLocalMode && _advertisedSubnetsProvider is { } provider)
        {
            foreach (var cidr in provider())
            {
                if (!string.IsNullOrWhiteSpace(cidr))
                {
                    wantSubnets.Add(cidr.Trim());
                }
            }
        }

        // A platform without CIDR routing refuses by name — once per session, then subnets are skipped entirely so the refusal never floods the log on every map change.
        if (!_subnetsUnsupported)
        {
            ApplySet(ref _appliedSubnets, wantSubnets, AddTunnelSubnetOnce, _platform.RemoveTunnelSubnet, "subnet");
        }

        SaveState();
        if (switched)
        {
            try { ModeChanged?.Invoke(wantLocalMode); } catch (Exception e) { _diag($"a mode-change listener failed: {e.Message}"); } // after our own sets converged — the listener's routes never race ours
        }
    }

    private void ApplySet<T>(ref HashSet<T> applied, HashSet<T> wanted, Action<T> add, Action<T> remove, string what) where T : notnull // IPAddress sets and the advertised-CIDR set (plan exit-node-lan-access) share one diff loop
    {
        foreach (var item in applied.Except(wanted).ToList()) { remove(item); applied.Remove(item); } // removes are best-effort by platform contract — drop either way; a stale route dies with cleanup-routing
        foreach (var item in wanted.Except(applied))
        {
            try { add(item); applied.Add(item); }   // throws on failure → stays out of "applied" and is retried on the next change
            catch (Exception e) { _diag($"could not install a {what} route for {item}: {e.Message}"); }
        }
    }

    /// <summary>Plan exit-node-lan-access: an add that remembers a platform-level refusal. A transient kernel failure rethrows like any other apply error (retried on the next change); a PlatformNotSupportedException is permanent for this session — flagged once, logged once.</summary>
    private void AddTunnelSubnetOnce(string cidr)
    {
        try { _platform.AddTunnelSubnet(cidr); }
        catch (PlatformNotSupportedException e)
        {
            if (!_subnetsUnsupported) { _subnetsUnsupported = true; _diag($"advertised-LAN subnet routing is not supported on this platform ({e.Message}) — per-IP rules still apply"); }
            throw; // stays out of "applied" for this pass; the flag makes every later pass skip subnets entirely
        }
    }

    /// <summary>Session end: remove everything we installed (best effort, never throws), stop listening for map changes and clear the state file. The global rule itself is removed by TeardownFullTunnel.</summary>
    public void Dispose()
    {
        if (_map is { } m)
        {
            try { m.Changed -= OnMapChanged; } catch { /* already gone */ } // unsubscribe BEFORE removing routes: a racing Record must not re-apply after teardown owns the session
        }

        lock (_gate)
        {
            foreach (var ip in _appliedTunnel.ToList())
            {
                _platform.RemoveTunnelRoute(ip); // best effort — a failure must not block teardown; cleanup-routing covers the rest
            }

            foreach (var ip in _appliedDirect.ToList())
            {
                _platform.RemoveDirectRoute(ip);
            }

            foreach (var cidr in _appliedSubnets.ToList())
            {
                RemoveQuietly(() => _platform.RemoveTunnelSubnet(cidr)); // plan exit-node-lan-access: same best-effort contract — an unsupported platform's stub is a no-op anyway
            }

            _appliedTunnel = []; _appliedDirect = []; _appliedSubnets = [];
        }
        DeleteStateFile(_statePath);

        static void RemoveQuietly(Action remove) { try { remove(); } catch { /* best effort by contract */ } }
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
                    foreach (var s in loaded.Direct)
                    {
                        if (Parse(s) is { } ip)
                        {
                            RemoveQuietly(() => platform.RemoveDirectRoute(ip));
                        }
                    }
                }

                if (loaded?.Subnets is { } subnets) // plan exit-node-lan-access: advertised-LAN rules a killed run left behind; pre-feature files have no key → nothing to clean
                {
                    foreach (var cidr in subnets)
                    {
                        RemoveQuietly(() => platform.RemoveTunnelSubnet(cidr));
                    }
                }
            }
        }
        catch { /* crash recovery must never throw — a stale route dies at reboot; a broken cleanup would be worse */ }

        static void RemoveQuietly(Action remove) { try { remove(); } catch { /* best effort by contract */ } }
        static IPAddress? Parse(string s) { try { return IPAddress.Parse(s); } catch { return null; } } // an unparseable entry is skipped, not fatal — and its route (if any) dies at reboot

        DeleteStateFile(path);
    }

    private sealed record State(IReadOnlyList<string> Direct, IReadOnlyList<string> Tunnel, IReadOnlyList<string>? Subnets = null); // strings: IPAddress has no stable default JSON shape across runtimes we must interoperate with on disk; Subnets (plan exit-node-lan-access) is nullable so pre-feature files still parse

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
                [.. _appliedSubnets]))); // plan exit-node-lan-access: advertised-LAN rules join the mirror so cleanup-routing removes them too
            File.Move(tmp, _statePath, overwrite: true); // atomic on POSIX and Windows alike — a crash never leaves a half-written file
        }
        catch (Exception e) { _diag($"could not persist the local-exit route state: {e.Message}"); } // losing the mirror degrades only CRASH recovery; live teardown still works from memory
    }

    private static void DeleteStateFile(string path)
    {
        try { if (File.Exists(path)) { File.Delete(path); } } catch { /* best effort */ }
    }
}
