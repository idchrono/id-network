using System.Net;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Client.Tunnel;

// #641: the DNS plumbing collaborator's vocabulary — the per-session state it operates on and the two value types
// that ride it. They stay Engine-nested (the public records the tests reference as Engine.X are untouched); the
// aliases keep the moved bodies verbatim.
using Session = IdNet.Client.Tunnel.Engine.Session;
using ResolverKind = IdNet.Client.Tunnel.Engine.ResolverKind;
using DohProviderState = IdNet.Client.Tunnel.Engine.DohProviderState;

/// <summary>#641: the engine's local DNS PLUMBING, extracted verbatim from the <see cref="Engine"/> façade — the
/// session's loopback resolver build/hot-swap matrix, the system-DNS redirection install + behavioural proof +
/// #619-item-3 hysteresis + the loopback/system/direct probes, the DoH provider re-pin loop and the teardown's
/// DNS-removal half. The façade keeps the public surface, the test seams (forwarded to the properties below), the
/// session lifecycle AND the dedicated DNS-gate thread that runs this work off the pool (#619 item 2 — the thread's
/// queue/started/stop state stays on the façade because ClientDnsModesTests reflects <c>_dnsGateThreadStarted</c> by
/// name, the #294 PlaneField rule). This collaborator references only the platform, the two façade seams it cannot
/// own (the live exit-routing policy and the state-change signal) and the <see cref="Session"/> it is handed — never
/// the façade back. The #415 lock order (<c>InstallLock</c> → <c>_dnsGate</c> → <c>_gate</c>) is unchanged: the gate
/// thread never takes <c>InstallLock</c>, and every method here runs ON that thread (the façade enqueues them).</summary>
internal sealed class DnsGate
{
    private readonly IClientPlatform _platform;
    private readonly Func<RoutePolicy?> _getExitRouting; // the LIVE exit-routing policy (hot reload) — the façade's ExitRouting, read per apply
    private readonly Action _fireStateChanged;           // the façade's FireStateChanged — the resolver port/status ride the state frame
    private readonly int _resolverBindPort;

    internal DnsGate(IClientPlatform platform, Func<RoutePolicy?> getExitRouting, Action fireStateChanged, int resolverBindPort)
    {
        _platform = platform;
        _getExitRouting = getExitRouting;
        _fireStateChanged = fireStateChanged;
        _resolverBindPort = resolverBindPort;
    }

    // The resolver/redirection serialization lock (#415: InstallLock → _dnsGate → _gate). Every method below runs on
    // the façade's DNS-gate thread and takes this itself; the gate thread never takes InstallLock, so a pump awaiting
    // a gate item cannot deadlock with teardown.
    private readonly object _dnsGate = new(); // serializes local-resolver (re)builds: pump thread vs OnExitRoutingChanged re-applies

    // ---- test seams (moved verbatim from Engine #641; the façade forwards to these — see Engine's seam properties) --

    /// <summary>The requested loopback port this engine's local resolver binds (plan server-controlled-dns), fixed at
    /// construction. Production keeps <see cref="Engine.LocalDnsPort"/> (15353); tests request 0 so the OS assigns an ephemeral
    /// port, and read the actual bound port through <see cref="Engine.LocalResolverPort"/> / <see cref="Engine.DnsStatus"/>.</summary>
    internal int ResolverBindPort => _resolverBindPort;

    /// <summary>Test hook: replaces the Windows :53 bind-fallback selection (null in production, where
    /// <see cref="WinResolverBind.Select"/> runs when the adapter-DNS override goes live). An injected fake forces the
    /// same wiring — the chosen address as the resolver's <c>bind:</c> and <see cref="IClientPlatform.SetupDnsRedirect"/>'s
    /// <c>serverAddress</c> — at <see cref="ResolverBindPort"/>, so CI never touches netsh or port 53 and a scripted throw
    /// exercises the selection-failure degrade path.</summary>
    internal Func<int, WinResolverBind.Selection>? ResolverBindSelector { get; set; }

    /// <summary>Test seam for the loopback redirect self-test (spec #312): the sender that puts one fresh query on the OS
    /// stub's path — production keeps it null and sends a real datagram from an ephemeral port to
    /// <c>127.0.0.53:53</c>. Its presence also arms the proof on any host, so the suite never depends on the machine's
    /// mDNSResponder: a scripted sender aimed at the session resolver proves the wiring, one that drops the query is the
    /// inert case. See <see cref="ProveLoopbackRedirect"/>.</summary>
    internal Func<IPEndPoint, string, CancellationToken, Task>? LoopbackProbeSender { get; set; }

    /// <summary>Test seam for the SYSTEM-resolver proof (spec #322, Approach §3 — the macOS form of the self-test): the
    /// sender that resolves one fresh probe name through the OS's own resolver. Production keeps it null and calls
    /// <see cref="System.Net.Dns.GetHostAddressesAsync(string, CancellationToken)"/> (mDNSResponder on macOS); a scripted sender aimed at the session
    /// resolver proves the wiring, one that drops the name is the inert case — the same posture as
    /// <see cref="LoopbackProbeSender"/>. Only consulted on a platform whose redirect IS a system-resolver override
    /// (<see cref="IClientPlatform.DnsRedirectUsesSystemResolver"/>). See <see cref="ProveSystemDnsRedirect"/>.</summary>
    internal Func<string, CancellationToken, Task>? SystemDnsProbeSender { get; set; }

    /// <summary>Test seam for the per-attempt cancellation timer of the system-resolver proof (spec #495): null in
    /// production arms <see cref="CancellationTokenSource.CancelAfter(TimeSpan)"/> with the attempt window; a test may
    /// suppress the timer so the explicit <c>Cancel()</c> of an abandoned lookup is isolated from the timer race. See
    /// <see cref="ProveSystemDnsRedirect"/>.</summary>
    internal Action<CancellationTokenSource, TimeSpan>? SystemDnsProbeAttemptTimer { get; set; }

    /// <summary>Builds the session's DoH client (url, pinned addresses, diag). Null = the production client.</summary>
    internal Func<string, IReadOnlyList<IPAddress>, Action<string>?, DohClient>? DohClientFactory { get; set; }

    /// <summary>How often a DoH-mode session refreshes its provider pin (over DoH, through the current pin — decision 2).</summary>
    internal TimeSpan DohRepinInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>#641: the teardown's DNS-removal half, extracted verbatim from <see cref="Engine"/>'s teardown gate
    /// step so it runs ON the DNS-gate thread (the façade enqueues it) and under <c>_dnsGate</c> exactly as before —
    /// dispose the resolver, remove the redirection, drop the session's route owners. An in-flight re-apply must not
    /// rebuild or reinstall after this; the session's cancellation is what makes a racing <see cref="EnsureLocalDns"/>
    /// bail out.</summary>
    internal void RemoveSessionDns(Session s)
    {
        lock (_dnsGate)
        {
            if (s.Dns is { } dns) { try { dns.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; }
            s.Forwarder = null; // disposed with its DnsServer above
            if (s.DnsRedirectInstalled)
            {
                try { _platform.TeardownDnsRedirect(); AppLog.Info("dns: system DNS redirection removed"); }
                catch { /* best effort — cleanup-routing retries on the next start */ }
                s.DnsRedirectInstalled = false;
                s.DnsRedirectProven = false;
                s.DnsBindAddress = null;
                s.DnsBindReuse = false;
            }
            if (s.DirectRoutes is { } dr2) { s.DirectRoutes = null; try { dr2.Dispose(); } catch { /* best effort — cleanup-routing reads its state file */ } } // plan lan-direct #178: direct escape routes go with the session
            if (s.ProviderRoutes is { } pr) { s.ProviderRoutes = null; try { pr.Dispose(); } catch { /* best effort — cleanup-routing reads its state file */ } } // plan client-dns-modes: provider routes go with the resolver, before the global routing flush
        }
    }
    /// <summary>(Re)builds the session's local DNS resolver and its system-DNS redirection — desired state, not steps. The
    /// matrix (plan dns-two-mode-unification):
    /// <list type="bullet">
    /// <item><b>dns-forwarding</b> (full-tunnel sessions with a pinned provider): a <see cref="DnsServer.ForwardMode.Doh"/>
    /// resolver with NO plain upstreams — a provider failure is SERVFAIL, never a plaintext fallback — and the platform
    /// redirection installed unconditionally, so :53 never enters the TUN. When the exit-routing policy wishes observation,
    /// its answers also feed <c>s.Domains</c> (decision 4).</item>
    /// <item><b>system</b> (plan client-dns-system-mode): zone-only, never redirected, observation forced off — system DNS
    /// stays byte-identical to disconnected and the MeshNode never steers :53; ≥1 exit rule is reported inert. Also the
    /// effective mode of an exit-node session.</item>
    /// </list>
    /// A doh-mode resolver that cannot bind, or whose redirection cannot be installed after retries, degrades THIS session to
    /// system with a log line instead of leaving system DNS pointed at nothing. Best effort throughout: any failure logs
    /// and continues, never taking the tunnel down. A FAILED redirection install is not converged state — every later call
    /// retries it (in place with a short backoff first, then on each later apply) without rebuilding an already-healthy
    /// resolver, so one transient kernel fault at session start cannot leave system DNS unredirected for the whole session.
    /// An apply that leaves ≥1 exit rule unable to match anything says so plainly — once per apply — and stashes the reason
    /// on <see cref="Engine.DnsStatus"/> (plan windows-exit-rules-dns-observation): "the rules do nothing" is never the whole story.
    /// Called from the pump thread at session start and from <see cref="Engine"/>'s <c>OnExitRoutingChanged</c>; <c>_dnsGate</c> serializes them.</summary>
    internal void EnsureLocalDns(Session s)
    {
        lock (_dnsGate)
        {
            s.DnsInertLogged = false; // the "routing rules inert" line is once per APPLY: a degrade re-runs the matrix below, and a redirection install retries in place
            for (var pass = 0; pass < 2; pass++) // a degrade-to-system re-runs the matrix once with the session's new mode
            {
                if (!EnsureLocalDnsLocked(s))
                {
                    break;
                }
            }

            _fireStateChanged(); // the UI surfaces the resolver port + status
        }
    }

    /// <summary>One pass of <see cref="EnsureLocalDns"/> (caller holds <c>_dnsGate</c>). True when it degraded the session to
    /// system mode and the matrix must be re-applied.</summary>
    private bool EnsureLocalDnsLocked(Session s)
    {
        if (s.Cts.IsCancellationRequested)
        {
            return false;
        }

        // An exit-node forwards other members' traffic out its physical NIC — it never full-tunnels itself, so domain
        // routing does not apply to its local flows and the resolver stays zone-only: stored rules, observation wishes
        // and the DNS mode are ALL ignored — observe/useDoh stay off, the resolver is forced zone-only and
        // wantRedirect follows from the kind. Observation follows the routing wish (#353 retired the observe-only
        // flag): an enabled domain row is the wish — empty candidates = byte-identical pick path. The doh
        // kind waits for DnsRoutingReady: nothing is redirected before routing exists.
        // Plan client-dns-system-mode: a 'system' session touches no DNS at all — observation is forced off (zone-only,
        // nothing redirected), while the routing wish still feeds the inert diagnosis below.
        // Observation (and with it the inert diagnosis) belongs to rule-applying
        // sessions only — plan full-tunnel-app-domain-rules: every full-tunnel session; RulesApply excludes the exit-node one.
        var wished = s.Params.RulesApply && _getExitRouting() is { ObservesDns: true }; // decision 11: an enabled domain row (#353 retired the flag)
        var systemMode = s.DnsMode == ClientDnsMode.System;
        var observe = wished && !systemMode;
        var useDoh = s.Params.RulesApply && s.DnsMode.IsForwarding() && s.DohProviders is { Count: > 0 } && s.DnsRoutingReady;
        var kind = useDoh ? ResolverKind.Doh : ResolverKind.ZoneOnly;
        var wantRedirect = kind != ResolverKind.ZoneOnly;
        // Plan windows-exit-rules-dns-observation (step 5): rules that can never match must not be silent. "Inert" = the
        // policy WISHES observation for ≥1 rule, yet this apply ends without a resolver that observes anything — zone-only
        // ('system', or a session whose doh resolver could not be built), a resolver that could not bind, or a redirecting
        // resolver nothing was redirected to.
        // Gated on DnsRoutingReady exactly like the doh kind above: until routing is up the resolver's shape is
        // provisional, and a provisional shape must not cry "inert" — the apply right after routing exists (still within
        // the same connect) is the one that decides.
        var rulesInert = wished && s.DnsRoutingReady && (_getExitRouting()?.Plan().HasDomainRows ?? false); // plan one-routing-table #283: domain rows are what DNS observation steers
        // Zone-only while rules want observation means either the user chose 'system' (nothing is forwarded by design), the
        // doh session degraded (the bind and install failures are discovered further down) or a redirection the install-time
        // self-test never saw was given up on — then the session carries that proof's own layer word (spec #312), so the
        // frame names the layer that failed instead of the bare mode.
        var inertReason = !rulesInert ? null
            : systemMode ? (s.DnsRedirectFailure is { } failed ? $"the system DNS redirection is not proven: {failed}" : SystemModeInertReason)
            : null;

        var resolverMatches = s.Dns is not null && s.DnsKind == kind;
        var redirectProven = s.DnsRedirectInstalled && s.DnsRedirectProven;
        if (resolverMatches && !(wantRedirect && !redirectProven))
        {
            // The steady state counts as an apply too: a rule that keeps not matching keeps being explained, once per apply.
            NoteObservationInert(s, rulesInert, inertReason);
            return false; // nothing to do — except a redirection that still needs installing or retrying after an earlier failure
        }

        // A system-DNS override — an interface/service DNS list has no per-server port: apps always ask <server>:53 — puts
        // the redirecting resolver on loopback:53. Windows does it through its adapters (plan
        // windows-exit-rules-dns-observation), macOS through the ACTIVE network service (spec #322); a busy :53 moves the
        // resolver down the platform's alias ladder, and an exhausted ladder fails the build below (a doh session then
        // degrades to system). Every other platform keeps Engine.LocalDnsPort. A test-requested ResolverBindPort wins so the
        // suite never binds :53 (0 means the OS assigns an ephemeral port).
        var systemResolverOverride = wantRedirect && _platform.DnsRedirectUsesSystemResolver; // #322: the platform points the OS resolver at us
        var overridePort = wantRedirect && ResolverBindPort == Engine.LocalDnsPort && (OperatingSystem.IsWindows() || systemResolverOverride);
        var dnsPort = overridePort
            ? (OperatingSystem.IsWindows() ? WinDnsOverride.OverridePort : MacDnsOverride.OverridePort)
            : ResolverBindPort;
        // Loopback :53 is commonly squatted (ICS svchost on 0.0.0.0:53, Win11's dnscache stub on 127.0.0.53:53, and on
        // macOS mDNSResponder owns 127.0.0.53) — plan windows-exit-rules-dns-observation + spec #322: a fallback chain
        // picks the address the resolver CAN actually hold, the resolver binds exactly that, and the override below points
        // the system at the same address instead of assuming 127.0.0.1. A test-injected selector exercises the identical
        // wiring at ResolverBindPort, so CI never touches netsh, port 53 or a real network service.
        var needBindSelect = wantRedirect && (ResolverBindSelector is not null || overridePort || systemResolverOverride);

        try
        {
            // The resolver is rebuilt only when it does not already match the desired shape — a pending redirection retry must
            // NOT tear down and rebind an otherwise-healthy resolver just to ask iptables again.
            if (!resolverMatches)
            {
                if (s.Dns is { } old) { try { old.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ } s.Dns = null; s.Forwarder = null; }
                if (needBindSelect && s.DnsBindAddress is null)
                {
                    // Runs AFTER the old resolver is disposed (its socket must not falsify the probes) and INSIDE the try:
                    // a selection failure throws into the existing failure path below — doh ⇒ degrade to system. The
                    // selection survives on the Session: rebuilt resolvers reuse it (the alias, once added, is this
                    // session's address until teardown). macOS walks its own ladder (#322: no alias is created — 127/8 all
                    // reaches lo0 — so the pick is plain loopback or 127.0.0.2..9).
                    Func<int, WinResolverBind.Selection> selectBind = ResolverBindSelector
                        ?? (systemResolverOverride ? MacResolverBind.Select : WinResolverBind.Select);
                    var selection = selectBind(dnsPort);
                    s.DnsBindAddress = selection.Address;
                    s.DnsBindReuse = selection.ReuseAddress;
                    if (selection.IsMarkerAlias)
                    {
                        AppLog.Info($"dns: loopback :{dnsPort} is held by another service — the resolver took the marker alias {selection.Address}:{dnsPort} (system DNS will point at it; teardown removes the alias)");
                    }
                    else if (!selection.Address.Equals(IPAddress.Loopback))
                    {
                        AppLog.Info($"dns: loopback :{dnsPort} is held by another service — the resolver took {selection.Address}:{dnsPort} (the system DNS override will point at it)");
                    }
                }

                // The redirecting kind binds the chain's pick; zone-only never redirects and keeps plain loopback.
                var dnsBind = kind == ResolverKind.ZoneOnly ? IPAddress.Loopback : s.DnsBindAddress ?? IPAddress.Loopback;
                // plan resolver-self-name-nxdomain: the zone also answers THIS node's own name (the peer list never contains self) — read LIVE from the session, so an overlay-IP reassignment is reflected without a rebuild and there is no answer to lie about before registration. The lambda captures only s. Spec #639: the self seam also carries the node's /128 overlay IPv6 (the AAAA half of its own name).
                var directory = new MeshDeviceDirectory(() => s.Node.GetPeers(), () => (s.Node.RegisteredName, s.Node.OverlayIp, s.Node.OverlayIpv6));
                DnsServer dns;
                DnsForwarder? forwarder = null;
                if (kind == ResolverKind.Doh)
                {
                    // Plan dns-two-mode-unification + dns-doh-failover-cache: foreign names through the shared
                    // forwarder (cache + breaker; one provider this task, an ordered list from 05) — dns-forwarding escapes the
                    // full tunnel (Linux: SO_MARK; macOS/Windows: the provider host routes installed at routing setup).
                    // ForwardQueryAsync has nothing to fall back to: a whole-list failure is SERVFAIL, never plaintext :53 on the WAN.
                    Action<string> dohDiag = m => AppLog.Debug($"[dns] {m}");
                    forwarder = new DnsForwarder(
                        s.DohProviders!.Select(ps => new DnsForwarder.Provider(ps.Url, ps.Pins, ps.PlainEndpoint)).ToList(), dohDiag,
                        DohClientFactory is { } f ? (p, d) => p.Endpoint is { } ep
                            ? new PlainDnsClient(ep, TimeSpan.FromSeconds(5), retries: 1, useSocketMark: OperatingSystem.IsLinux(), d) // plain slot (plan dns-forwarding #135) — task 08 builds these states
                            : f(p.Entry, p.Pins ?? [], d)
                            : null);
                    try
                    {
                        dns = new DnsServer(directory, dnsPort, m => AppLog.Debug($"[dns] {m}"), DnsServer.ForwardMode.Doh, forwarder: forwarder, bind: dnsBind,
                            onForwardedAnswer: (name, ips, ttl) => { if (s.Params.RulesApply && _getExitRouting() is { ObservesDns: true }) { s.Domains?.Record(name, ips, ttl); } }, reuseAddress: s.DnsBindReuse); // decision 4: observation reads the live wish — no rebuild when it flips. Plan internet-filter #161 follow-up (#160 task 03): the wish is the COMBINED one — the resolver is armed for the filter's domain list too, and its answers must be recorded even with zero exit rules
                    }
                    catch { forwarder.Dispose(); throw; } // a failed bind must not leak the forwarder (the server owns it only once constructed)
                }
                else
                {
                    dns = new DnsServer(directory, dnsPort, m => AppLog.Debug($"[dns] {m}"), bind: IPAddress.Loopback);
                }

                dns.Start();
                s.Dns = dns;
                s.Forwarder = forwarder;
                s.DnsKind = kind;
                AppLog.Info(kind switch
                {
                    ResolverKind.Doh => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh, foreign names via DoH through {string.Join(", ", (s.DohProviders ?? []).Select(ps => ps.Host))} in order (straight out this machine's own connection; no plain-UDP fallback)" + (observe ? " · answers feed per-domain exit routing" : ""),
                    _ when systemMode => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh only, nothing points at it; system DNS untouched (mode system)",
                    _ => $"local dns: udp {dnsBind}:{dns.Port} — *.idnet from the mesh only (foreign names REFUSED, system DNS unchanged)",
                });
            }
        }
        catch (Exception ex)
        {
            try { if (s.Dns is { } d) { d.DisposeAsync().AsTask().GetAwaiter().GetResult(); } } catch { /* best effort */ }
            s.Dns = null; s.Forwarder = null;
            if (kind == ResolverKind.Doh)
            {
                RemoveRedirect(s, "dns: system DNS redirection removed (the DoH resolver is gone)");
                return DegradeToSystem(s, $"the DoH resolver could not bind {s.DnsBindAddress ?? IPAddress.Loopback}:{dnsPort} ({ex.Message})"); // always re-runs the matrix — the second pass reports the inert verdict for the state that actually ended up live
            }

            // The Windows bind-fallback chain itself threw on a session that is not a doh session: no resolver observes anything now.
            // The chain's own message names every candidate it tried, so quoting it is the whole diagnosis.
            inertReason = rulesInert ? $"the local resolver could not bind: {ex.Message}" : null;
            AppLog.Error($"local dns: could not apply the local DNS plumbing: {ex.Message} — continuing without it (the tunnel stays up)");
        }

        // The redirection follows the resolver's actual state, in reverse on teardown. Only installed while a live
        // DoH resolver exists to receive into; removed again when it goes away or the session ends. A failed install is
        // NOT converged: retry it here (bounded backoff — this method runs off the control path) and again on every later call, so
        // one transient kernel fault cannot leave system DNS unredirected for the whole session.
        if (wantRedirect && s.Dns is { } liveDns && !redirectProven)
        {
            const int maxAttempts = 3; // a kernel not ready yet (nft at boot) heals within seconds — cover that in place…
            Exception? lastError = null;
            var systemProofMissed = false; // #322: the system resolver did not reach us — a verdict, not a transient fault
            var redirectBrokenConfirmed = false; // #619 item 3: the miss count is at the threshold AND the direct probe confirmed dnsmasq does not forward — the only miss verdict that tears down
            for (var attempt = 1; attempt <= maxAttempts && !(s.DnsRedirectInstalled && s.DnsRedirectProven) && !s.Cts.IsCancellationRequested; attempt++)
            {
                try
                {
                    if (!s.DnsRedirectInstalled)
                    {
                        // #619 item 3: a proof miss retries the PROOF, not the install — reinstalling restarts dnsmasq
                        // (the destructive part the hysteresis exists to bound), so an already-installed redirection is
                        // only re-proved on the next attempt.
                        if (s.DohProviders?.Any(ps => ps.IsPlain) == true)
                        {
                            _platform.SetupDnsRedirectWithPlainEscape(liveDns.Port, s.DnsBindAddress); // mixed list (plan dns-forwarding #135): the plain-forwarder source-port escape (a pf rdr concern); macOS has no rdr left (#322) and takes the same service override
                        }
                        else
                        {
                            _platform.SetupDnsRedirect(liveDns.Port, s.DnsBindAddress);
                        }

                        s.DnsRedirectInstalled = true; // the platform took the change — whether anything REACHES the resolver is what the proof below decides (spec #312 / #322)
                    }

                    ProveRedirect(s, liveDns); // throws with the failing layer's own word when the resolver never counts a fresh query
                    ResetProofMisses(s); // #619 item 3: the resolver counted the probe — the consecutive-miss run ends
                    AppLog.Info(attempt > 1 ? $"dns: system DNS redirection installed on retry (attempt {attempt}) — an earlier attempt failed" : $"dns: system DNS redirected through the local DoH resolver ({s.DnsMode.ToWire()})");
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    systemProofMissed = s.DnsRedirectInstalled && _platform.DnsRedirectUsesSystemResolver; // installed, yet the OS resolver answered elsewhere
                }

                if ((s.DnsRedirectInstalled && s.DnsRedirectProven) || s.Cts.IsCancellationRequested)
                {
                    break; // installed and proven, or the session is going away
                }

                if (systemProofMissed)
                {
                    // #619 item 3 — proof hysteresis: the resolver may simply be stalled (the pool-starvation case
                    // this spec hardens against), and tearing the redirection down in that state buys 1–3 s of dead
                    // LAN DNS (the dnsmasq restart) plus an amplifying re-install/re-prove loop. The destructive
                    // teardown needs BOTH: the consecutive-miss count at/above the threshold AND the
                    // direct-to-resolver signature showing dnsmasq does not forward. Anything else retries the proof
                    // non-destructively (the next attempt re-proves without reinstalling); when the attempts run out
                    // the redirection stays up — the tail below must not degrade on a mere miss.
                    var misses = NoteProofMiss(s);
                    if (misses >= ProofMissDestructiveCount && RedirectBrokenSignature(s, liveDns))
                    {
                        redirectBrokenConfirmed = true;
                        break; // a confirmed-broken redirection — the destructive path below takes it from here
                    }
                }

                if (attempt < maxAttempts)
                {
                    AppLog.Warn($"dns: could not install system-DNS redirection (attempt {attempt} of {maxAttempts}): {lastError!.Message} — retrying in 2 s");
                    try { Task.Delay(TimeSpan.FromSeconds(2), s.Cts.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { break; } // session torn down mid-retry — teardown owns the rest
                }
            }

            if (!(s.DnsRedirectInstalled && s.DnsRedirectProven) && !s.Cts.IsCancellationRequested)
            {
                if (kind == ResolverKind.Doh)
                {
                    if (redirectBrokenConfirmed)
                    {
                        // Spec #322, Approach §3 + #619 item 3: N consecutive misses AND the direct-to-resolver probe
                        // shows dnsmasq is not forwarding — the redirection is genuinely broken, so hand the service
                        // its previous servers back AT ONCE (the install's own reverse) and degrade the session with
                        // the layer word, exactly like a kernel redirection that was never translated.
                        var detail = lastError?.Message ?? "the system resolver did not reach the bound resolver";
                        RemoveRedirect(s, "dns: system DNS redirection removed (system DNS does not reach the session resolver)");
                        s.DnsRedirectFailure = $"{SystemDnsProofLayerWord} ({detail})"; // survives into the degraded frame's inert reason
                        return DegradeToSystem(s, $"{SystemDnsProofLayerWord} ({detail})");
                    }

                    if (systemProofMissed)
                    {
                        // #619 item 3: the hysteresis is not satisfied — the redirection stays up (LAN DNS keeps
                        // flowing through the resolver), the session keeps its mode, and the proof retries on the
                        // next apply (reconnect / routing change). The resolver-stalled case belongs to the hang
                        // watchdog, not to a teardown.
                        AppLog.Warn($"dns: system DNS proof still missing after {maxAttempts} attempts ({lastError?.Message}) — keeping the redirection installed and retrying the proof on the next apply (a miss alone is not a verdict; no teardown)");
                        return false;
                    }

                    s.DnsRedirectFailure = lastError!.Message; // the failing layer's own word survives into the degraded frame (spec #312 AC2) — a rule that was not proven is not observation
                    return DegradeToSystem(s, $"system DNS could not be redirected through the local resolver after {maxAttempts} attempts ({lastError.Message})"); // nothing points at the DoH resolver — system DNS is the working path; reconnect retries
                }
            }
        }
        else if (!wantRedirect)
        {
            RemoveRedirect(s, "dns: system DNS redirection removed (dns-forwarding is not active)");
        }

        NoteObservationInert(s, rulesInert, inertReason);
        return false;
    }

    /// <summary>The inert reason for a session in <see cref="ClientDnsMode.System"/> (plan client-dns-system-mode): the user
    /// chose to leave system DNS alone, so no answer is ever observed and per-domain rules cannot match.</summary>
    private const string SystemModeInertReason = "DNS mode 'system' — this machine's lookups are not forwarded or observed";

    /// <summary>Records one apply's observation-inert verdict (plan windows-exit-rules-dns-observation, step 5): stashes the
    /// reason for <see cref="Engine.DnsStatus"/> and says it plainly in the log — at most once per apply, so a three-attempt
    /// redirection retry or a degrade-and-re-run matrix never turns one fault into a wall of identical lines. A null reason
    /// (observation live, or no rule asked for it) clears the stash. Caller holds <c>_dnsGate</c>.</summary>
    private static void NoteObservationInert(Session s, bool rulesWantObservation, string? reason)
    {
        s.DnsInertReason = rulesWantObservation ? reason : null;
        if (s.DnsInertReason is not { } why || s.DnsInertLogged)
        {
            return;
        }

        s.DnsInertLogged = true;
        AppLog.Warn($"routing rules inert: DNS observation not running ({why}) — per-domain rows cannot match");
    }

    /// <summary>Removes the session's system-DNS redirection when installed (caller holds <c>_dnsGate</c>; best effort).
    /// Also clears the Windows bind-fallback selection so a later rebuild re-runs the chain against the port's current
    /// owner (a killed run may have left the alias assigned; the next install either reuses it or picks another).</summary>
    private void RemoveRedirect(Session s, string logLine)
    {
        if (!s.DnsRedirectInstalled)
        {
            return;
        }

        try { _platform.TeardownDnsRedirect(); AppLog.Info(logLine); }
        catch (Exception ex) { AppLog.Warn($"dns: could not remove system-DNS redirection: {ex.Message} — cleanup-routing will retry"); }
        s.DnsRedirectInstalled = false;
        s.DnsRedirectProven = false;
        s.DnsBindAddress = null;
        s.DnsBindReuse = false;
        ResetProofMisses(s); // #619 item 3: the redirection is gone — the consecutive-miss run ends with it
    }

    /// <summary>The loopback stub macOS points ordinary lookups at (spec #312): the pf <c>rdr</c> must TRANSLATE a query
    /// arriving here into the session resolver — a rule that is merely loaded proves nothing, which is the whole issue.</summary>
    private static readonly IPEndPoint LoopbackStubEndpoint = new(IPAddress.Parse("127.0.0.53"), 53);

    /// <summary>How long the self-test waits for the session resolver to COUNT the fresh query (spec #312, Approach §1.4:
    /// ~1 s).</summary>
    private static readonly TimeSpan LoopbackProbeBudget = TimeSpan.FromSeconds(1);

    /// <summary>Whether this install must be proved by a live loopback query (spec #312). Only macOS redirects through the
    /// loopback pf anchor, and only its real adapter is a <see cref="IClientDiagnostics"/> host that still cannot read its
    /// own redirect mapping (<see cref="IClientDiagnostics.DnsRedirectProbe"/> answers null there — pf's maps are not
    /// readable), so the behavioural proof is the only evidence macOS can have. Windows reads its adapter lists, Linux its
    /// nft chain and Android answers on the tunnel fd — those keep their own proofs (the install itself). The sender seam
    /// arms the proof on any host, so no test double has to pass for macOS and the suite never dials the host's stub.
    /// <para/>Spec #322: the real macOS host no longer takes this path at all — its redirect is a system-resolver override
    /// (<see cref="ProveSystemDnsRedirect"/>), and <see cref="IClientPlatform.DnsRedirectUsesSystemResolver"/> decides first.</summary>
    private bool ProvesLoopbackRedirect => LoopbackProbeSender is not null || (OperatingSystem.IsMacOS() && _platform is IClientDiagnostics && !_platform.DnsRedirectUsesSystemResolver);

    /// <summary>The layer word a failed system-path proof is recorded with (spec #322, Approach §3): quoted verbatim on the
    /// degraded frame and in the log, so the reader knows it is the OS→resolver hop that is missing — not the install.</summary>
    private const string SystemDnsProofLayerWord = "system DNS does not reach the session resolver";

    // ---- #619 item 3: system-path proof hysteresis ----------------------------------------------------------

    /// <summary>Consecutive system-path proof misses that, together with the direct-to-resolver signature, authorize
    /// the destructive RemoveRedirect + dnsmasq restart. Below this a miss retries the proof non-destructively — the
    /// amplifying loop (miss → tear down → dnsmasq restart → dead LAN DNS → re-prove → miss) is what this bounds.</summary>
    internal const int ProofMissDestructiveCount = 3;

    /// <summary>The window consecutive proof misses accumulate in: a miss more than this far from the window's first
    /// miss starts a new one (the count resets to 1).</summary>
    internal static readonly TimeSpan ProofMissWindow = TimeSpan.FromSeconds(60);

    /// <summary>Records one system-path proof miss — consecutive misses accumulate inside <see cref="ProofMissWindow"/>
    /// (a wider gap resets the count to 1) — and returns the count after this miss. Only the DNS-gate thread touches
    /// the session's miss state (every write rides <c>_dnsGate</c>).</summary>
    private static int NoteProofMiss(Session s)
    {
        var now = DateTime.UtcNow;
        if (s.DnsProofMissWindowStartUtc is not { } start || now - start > ProofMissWindow)
        {
            s.DnsProofMissWindowStartUtc = now;
            s.DnsProofMissCount = 1;
        }
        else
        {
            s.DnsProofMissCount++;
        }

        return s.DnsProofMissCount;
    }

    /// <summary>Clears the miss hysteresis — a proof that reached the resolver, or a redirection that went away, ends
    /// the consecutive-miss run. Caller holds <c>_dnsGate</c>.</summary>
    private static void ResetProofMisses(Session s)
    {
        s.DnsProofMissCount = 0;
        s.DnsProofMissWindowStartUtc = null;
    }

    /// <summary>How long the signature probe waits for the resolver to count the fresh query (#619 item 3: short —
    /// the query goes straight to the resolver's own bind, with no OS resolver and no dnsmasq in the path).</summary>
    private static readonly TimeSpan DirectProbeBudget = TimeSpan.FromSeconds(1);

    /// <summary>Test seam for the hysteresis signature probe (#619 item 3): the sender that puts one fresh query
    /// STRAIGHT on the session resolver's own bind — production keeps it null and sends a real datagram (the same
    /// posture as <see cref="LoopbackProbeSender"/>); a scripted sender that counts nothing is the "resolver
    /// stalled" case the signature must read as false. See <see cref="RedirectBrokenSignature"/>.</summary>
    internal Func<IPEndPoint, string, CancellationToken, Task>? DirectProbeSender { get; set; }

    /// <summary>#619 item 3's failure signature: is dnsmasq (the OS path) failing to forward WHILE the resolver
    /// itself is fine? One fresh <c>idnet-probe-&lt;16 hex&gt;.idnet</c> query goes STRAIGHT to the session resolver's
    /// own bind — bypassing dnsmasq and the OS resolver entirely; when the resolver counts it within
    /// <see cref="DirectProbeBudget"/>, the resolver is alive and the proof miss is the redirection's fault — the
    /// destructive RemoveRedirect + dnsmasq restart is authorized (once the miss count is at/above
    /// <see cref="ProofMissDestructiveCount"/>). When the resolver does not count it either, the resolver ITSELF is
    /// stalled — tearing the redirection down would not help (the hang watchdog owns that case), so the signature is
    /// false and the proof retries non-destructively. Caller holds <c>_dnsGate</c> — the DNS-gate thread, where the
    /// blocking poll below is the intended posture (it never runs on a pool thread).</summary>
    private bool RedirectBrokenSignature(Session s, DnsServer liveDns)
    {
        var before = liveDns.Counters.Queries;
        var name = $"idnet-probe-{Guid.NewGuid().ToString("N")[..16]}.idnet";
        try
        {
            var endpoint = new IPEndPoint(s.DnsBindAddress ?? IPAddress.Loopback, liveDns.Port);
            (DirectProbeSender ?? SendDirectProbeAsync)(endpoint, name, s.Cts.Token).GetAwaiter().GetResult(); // the DNS-gate thread — blocking here is the point
            var deadline = DateTime.UtcNow + DirectProbeBudget;
            while (liveDns.Counters.Queries == before)
            {
                s.Cts.Token.ThrowIfCancellationRequested();
                if (DateTime.UtcNow >= deadline)
                {
                    return false; // the resolver did not count it either — its own stall, not the redirection's fault
                }

                Thread.Sleep(25); // the DNS-gate thread, not the pool — the same posture as the system proof's poll
            }

            return true; // the resolver answered the direct probe: dnsmasq (or the OS path) is what is not forwarding
        }
        catch (Exception e)
        {
            AppLog.Debug($"dns: proof-hysteresis signature probe failed ({e.Message}) — reading it as the resolver's own stall (no teardown)");
            return false;
        }
    }

    /// <summary>The production sender of <see cref="RedirectBrokenSignature"/>: one A-query datagram from a fresh
    /// ephemeral UDP port straight to the resolver's own bind. Nothing is awaited — the resolver's counter is the
    /// evidence, and the resolver may answer this socket or stay silent.</summary>
    private static async Task SendDirectProbeAsync(IPEndPoint resolver, string name, CancellationToken ct)
    {
        using var udp = new System.Net.Sockets.UdpClient(resolver.AddressFamily);
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), resolver, ct).ConfigureAwait(false);
    }

    /// <summary>How long the system-path self-test waits for the session resolver to COUNT the fresh query (spec #322,
    /// Approach §3: bounded and short — the query has to leave the OS cache and reach us, which takes milliseconds).</summary>
    private static readonly TimeSpan SystemDnsProbeBudget = TimeSpan.FromSeconds(2);

    /// <summary>How long one fresh probe query gets before the next one is issued (spec #495: a transient restart window
    /// after the platform re-applies its resolver list must not fail the whole proof).</summary>
    private static readonly TimeSpan SystemDnsProbeAttemptWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>Proves the install the way THIS platform's redirect actually works: a system-resolver override is proven by
    /// a query through the OS's own resolver (spec #322), every kernel redirection by #312's loopback-stub dial (or by the
    /// install itself where the platform can read its own state back). Caller holds <c>_dnsGate</c>.</summary>
    private void ProveRedirect(Session s, DnsServer liveDns)
    {
        if (_platform.DnsRedirectUsesSystemResolver)
        {
            ProveSystemDnsRedirect(s, liveDns);
            return;
        }

        ProveLoopbackRedirect(s, liveDns);
    }

    /// <summary>Proves a system-resolver override THROUGH the system resolver (spec #322, Approach §3 — the macOS form,
    /// replacing #312's loopback dial there): fresh <c>idnet-probe-&lt;16 hex&gt;.idnet</c> queries (spec #495: inside the
    /// resolver's own zone, which every forwarding resolver must forward, rather than <c>.invalid</c>, which OpenWrt's
    /// stock dnsmasq answers locally without forwarding) resolved by the OS's own resolver (<see cref="System.Net.Dns"/>,
    /// never this process's socket) must raise <see cref="DnsServer.Counters.Queries"/> within
    /// <see cref="SystemDnsProbeBudget"/>. Each fresh name gets a <see cref="SystemDnsProbeAttemptWindow"/> before the next
    /// one is issued, so a transient restart window cannot fail the proof. A counter, not a successful answer: NXDOMAIN,
    /// REFUSED and a forwarded answer all count. A miss throws with <see cref="SystemDnsProofLayerWord"/>, which the
    /// caller restores the previous servers and degrades on. Sets <see cref="Session.DnsRedirectProven"/> on success.
    /// Caller holds <c>_dnsGate</c>.</summary>
    private void ProveSystemDnsRedirect(Session s, DnsServer liveDns)
    {
        var before = liveDns.Counters.Queries;
        var deadline = DateTime.UtcNow + SystemDnsProbeBudget;
        var name = "";
        try
        {
            while (true)
            {
                s.Cts.Token.ThrowIfCancellationRequested(); // the session is going away — do not hold the gate for the rest of the budget
                var now = DateTime.UtcNow;
                if (now > deadline)
                {
                    throw new TimeoutException($"the session resolver never counted the query within {SystemDnsProbeBudget.TotalSeconds:0.#} s");
                }

                name = $"idnet-probe-{Guid.NewGuid().ToString("N")[..16]}.idnet"; // fresh every attempt: no cache may answer for us
                var attemptWindow = deadline - now < SystemDnsProbeAttemptWindow ? deadline - now : SystemDnsProbeAttemptWindow;
                var attemptDeadline = now + attemptWindow;
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(s.Cts.Token);
                if (SystemDnsProbeAttemptTimer is { } armAttemptTimer)
                {
                    armAttemptTimer(attemptCts, attemptWindow);
                }
                else
                {
                    attemptCts.CancelAfter(attemptWindow);
                }
                // Bounded twice: the OS lookup itself (a wedged resolver must not park the gate past the attempt window)
                // and the counter poll below. A failing lookup is not a failure of the proof — the resolver's counter is the evidence.
                Task? lookup = null;
                try { lookup = (SystemDnsProbeSender ?? SendSystemProbeAsync)(name, attemptCts.Token); }
                catch (OperationCanceledException) when (s.Cts.IsCancellationRequested) { throw; }
                catch { /* the counter decides; the next fresh name covers a transient failure */ }
                if (lookup is not null)
                {
                    // A lookup the attempt window abandons must not surface an unobserved fault later.
                    _ = lookup.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    var completed = false;
                    try { completed = lookup.Wait(attemptWindow); }
                    catch (AggregateException) { completed = true; /* NXDOMAIN / refused / no resolver — the counter decides */ }
                    catch (OperationCanceledException) { completed = true; /* the per-attempt or session window closed */ }
                    if (!completed)
                    {
                        attemptCts.Cancel(); // disposal alone removes the timer without signalling the abandoned lookup
                    }
                }

                while (liveDns.Counters.Queries == before)
                {
                    s.Cts.Token.ThrowIfCancellationRequested();
                    if (DateTime.UtcNow >= attemptDeadline)
                    {
                        break; // this fresh name was not counted — try another one within the budget
                    }

                    Thread.Sleep(25); // the DNS gate's thread, not the control plane — the install already blocks here
                }

                if (liveDns.Counters.Queries != before)
                {
                    break; // the session resolver counted the probe
                }
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{SystemDnsProofLayerWord} — a fresh {name} resolved through the system resolver did not reach {liveDns.Port}'s resolver ({ex.Message})", ex);
        }

        s.DnsRedirectProven = true;
    }

    /// <summary>The production sender of <see cref="ProveSystemDnsRedirect"/>: the OS resolver, not this process's socket —
    /// <see cref="System.Net.Dns.GetHostAddressesAsync(string, CancellationToken)"/> is what mDNSResponder answers on macOS. Any answer or failure is
    /// irrelevant: a REFUSED/NXDOMAIN reply still proves the query arrived, and the resolver's counter is the proof.</summary>
    private static async Task SendSystemProbeAsync(string name, CancellationToken ct)
    {
        try { await System.Net.Dns.GetHostAddressesAsync(name, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; } // the per-attempt window or the session closing cancelled the lookup — the caller re-issues a fresh probe and its guard owns the session token
        catch { /* the counter decides; a resolution failure is not a wiring failure */ }
    }

    /// <summary>Proves the installed redirection behaviourally (spec #312, Approach §1.4): one UDP query for a fresh
    /// <c>idnet-probe-&lt;16 hex&gt;.invalid</c> name leaves an ephemeral source port for the OS stub
    /// (<c>127.0.0.53:53</c>) and the session resolver must COUNT it within <see cref="LoopbackProbeBudget"/> — a counter,
    /// not a successful forward (an NXDOMAIN answer or a forwarded one both count). A miss throws with the
    /// <c>loopback redirect inert (self-test not seen)</c> word, which the caller degrades on exactly like a failed install.
    /// Sets <see cref="Session.DnsRedirectProven"/> on success; platforms that prove their redirect another way get it
    /// immediately. Caller holds <c>_dnsGate</c>.</summary>
    private void ProveLoopbackRedirect(Session s, DnsServer liveDns)
    {
        if (!ProvesLoopbackRedirect)
        {
            s.DnsRedirectProven = true; // an install this platform can read back itself (Linux nft / Windows adapters) is its own proof
            return;
        }

        var before = liveDns.Counters.Queries;
        var name = $"idnet-probe-{Guid.NewGuid().ToString("N")[..16]}.invalid"; // fresh per attempt: a cached answer must not answer for us
        try
        {
            (LoopbackProbeSender ?? SendLoopbackProbeAsync)(LoopbackStubEndpoint, name, s.Cts.Token).GetAwaiter().GetResult();
            var deadline = DateTime.UtcNow + LoopbackProbeBudget;
            while (liveDns.Counters.Queries == before)
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"the session resolver never counted the query within {LoopbackProbeBudget.TotalSeconds:0.#} s");
                }

                Thread.Sleep(25); // the DNS gate's thread, not the control plane — the install retries already block here
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"loopback redirect inert (self-test not seen) — a fresh query to {LoopbackStubEndpoint} did not reach the session resolver ({ex.Message})", ex);
        }

        s.DnsRedirectProven = true;
    }

    /// <summary>The production sender of <see cref="ProveLoopbackRedirect"/>: one A-query datagram from a fresh ephemeral UDP
    /// port (a sticky source port can be answered from a cache). Nothing is awaited — the proof is the resolver's counter,
    /// and the stub may answer this socket or stay silent.</summary>
    private static async Task SendLoopbackProbeAsync(IPEndPoint stub, string name, CancellationToken ct)
    {
        using var udp = new System.Net.Sockets.UdpClient(stub.AddressFamily);
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), stub, ct).ConfigureAwait(false);
    }

    /// <summary>Flips THIS session to system DNS (plan dns-two-mode-unification): logs why, drops the provider routes (handing
    /// their IPs back to the local-exit router) and asks the caller to re-run the matrix. Caller holds <c>_dnsGate</c>.</summary>
    private bool DegradeToSystem(Session s, string why)
    {
        if (!s.DnsMode.IsForwarding())
        {
            return false; // system: nothing to degrade from
        }

        AppLog.Warn($"dns: {s.DnsMode.ToWire()} unavailable — {why}; this session falls back to system DNS (names resolve as ordinary tunnel traffic, nothing is redirected). Reconnect to retry.");
        s.DnsMode = ClientDnsMode.System;
        if (s.ProviderRoutes is { } r)
        {
            s.ProviderRoutes = null;
            try { r.Dispose(); } catch { /* best effort */ }
            try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Warn($"local-exit: re-apply after the DNS degrade failed: {e.Message}"); }
        }
        return true;
    }

    /// <summary>Provider pin refresh for a doh-mode session (plan client-dns-modes, decision 2): every
    /// <see cref="DohRepinInterval"/>, re-resolve the provider's own hostname OVER DoH through the current pin — platform-neutral,
    /// no escaping UDP socket, never through system DNS (which points at us). A failure keeps the last good pin.</summary>
    internal async Task RepinLoopAsync(Session s, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(DohRepinInterval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            if (!s.DnsMode.IsForwarding())
            {
                return; // degraded — nothing pinned any more
            }

            if (s.DohProviders is not { Count: > 0 } providers || s.Forwarder is not { } fwd)
            {
                continue;              // resolver between rebuilds — try again next round
            }

            // Re-pin every provider INDEPENDENTLY (plan dns-doh-failover-cache): a provider whose host is dead keeps
            // its last good pins while the others move on. Each host is re-resolved OVER DoH — first through its own
            // provider (never through system DNS, which points at us), and only when that dial is dead through
            // another provider's working one.
            foreach (var ps in providers.ToArray())
            {
                if (ps.IsPlain)
                {
                    continue; // plan dns-forwarding #135: a plain entry's pin IS its endpoint — there is no host to re-resolve and nothing to re-dial
                }

                IReadOnlyList<IPAddress>? fresh = null;
                var own = fwd.ProviderClient(ps.Url);
                if (own is not null)
                {
                    try { fresh = await own.ResolveAddressesAsync(ps.Host, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception e) { AppLog.Warn($"dns: DoH provider {ps.Host} re-pin through itself failed ({e.Message}) — trying the other providers"); }
                }

                if (fresh is null)
                {
                    foreach (var other in providers)
                    {
                        if (other == ps || fwd.ProviderClient(other.Url) is not { } client)
                        {
                            continue;
                        }

                        try { fresh = await client.ResolveAddressesAsync(ps.Host, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }
                        catch (Exception) { fresh = null; }
                        if (fresh is not null)
                        {
                            AppLog.Info($"dns: re-pinned {ps.Host} through provider {other.Host} (its own dial was dead)");
                            break;
                        }
                    }
                }

                if (fresh is null) { AppLog.Warn($"dns: DoH provider re-pin got no answer for {ps.Host} — keeping {string.Join(", ", ps.Pins)}"); continue; }
                ApplyDohPins(s, ps, fresh);
            }
        }
    }

    /// <summary>Installs a new pin for ONE provider: routes first (old ones out, the local-exit router releases any
    /// route of its own for the new IPs, then ours in), then the provider's client — so no new connection ever goes to
    /// an unrouted address. The route set is the union over all providers (07 moves to per-provider owners).</summary>
    private void ApplyDohPins(Session s, DohProviderState ps, IReadOnlyList<IPAddress> pins)
    {
        lock (_dnsGate)
        {
            if (s.Cts.IsCancellationRequested || !s.DnsMode.IsForwarding() || pins.Count == 0)
            {
                return;
            }

            var cur = ps.Pins;
            if (cur.Length == pins.Count && cur.All(pins.Contains))
            {
                return; // unchanged — keep the warm pool
            }

            ps.Pins = [.. pins];
            if (s.ProviderRoutes is { } r)
            {
                r.SetPins([.. (s.DohProviders ?? []).Select(p2 => (p2.Url, (IReadOnlyList<IPAddress>)p2.Pins))]);
                try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Warn($"local-exit: re-apply after the DoH re-pin failed: {e.Message}"); }
                r.Apply();
            }
            s.Forwarder?.UpdatePinnedAddresses(ps.Url, ps.Pins);
            AppLog.Info($"dns: DoH provider {ps.Host} re-pinned to {string.Join(", ", ps.Pins)}");
            _fireStateChanged();
        }
    }
}
