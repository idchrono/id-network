using System.Net;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Net;

namespace IdNet.Client.Tunnel;

// #641: the session pump's vocabulary — the per-session state it operates on and the typed connect-failure record it
// fires. They stay Engine-nested (the public records the tests reference as Engine.X are untouched); the aliases keep
// the moved bodies verbatim.
using Session = IdNet.Client.Tunnel.Engine.Session;
using ConnectFailureInfo = IdNet.Client.Tunnel.Engine.ConnectFailureInfo;

/// <summary>#641: the engine's SESSION PUMP, extracted verbatim from the <see cref="Engine"/> façade: the post-install
/// lifecycle task (<see cref="PumpAsync"/> — node start, the registration wait, the #415 install-lock steps: interface
/// address, exit-node NAT, the routing block, the DNS bring-up on the gate thread, the Connected publication, the
/// overlay-IP reassignment watch), the failure classification (the #339-adjacent fatal/transient split) and app mode's
/// direct-traffic sink. The façade keeps the public surface, the session build (ConnectCore) and the DNS-gate thread;
/// this collaborator references only the <see cref="EngineContext"/>, the platform, the DnsGate collaborator and the
/// seams it cannot own — the state-change signal, the gate-thread hop, the tunnel-death watch, the connect-failure
/// event, the teardown pair and the live read of the exit-routing policy — never the façade back. The #415 lock order
/// is unchanged: every setup step still runs under <c>Session.InstallLock</c> via <see cref="RunInstallStep"/>, and the
/// DNS bring-up still runs on the dedicated gate thread via the handed-in hop.</summary>
internal sealed class SessionPump
{
    private readonly EngineContext _ctx;
    private readonly IClientPlatform _platform;                 // the kernel steps: ConfigureInterface, SetupExitNodeNat, the routing bases, TeardownFullTunnel
    private readonly DnsGate _dnsGate;                          // the DNS plumbing collaborator — EnsureLocalDns at bring-up, the DoH re-pin loop
    private readonly Action _fireStateChanged;                  // the façade's FireStateChanged — the Connected frame and the reassignment refresh ride it
    private readonly Func<Session, Action, Task<bool>> _runDnsGateStep; // the façade's DNS-gate-thread hop — the blocking install/proof half runs there, awaited not blocked (#619 item 2)
    private readonly Action<Session, CancellationToken> _watchForTunnelDeath; // the ConnectionSupervisor's death watch — a pump exit that is not our own teardown re-establishes the session
    private readonly Action<ConnectFailureInfo> _fireConnectFailed;         // the façade's ConnectFailed event — the typed failure outcome
    private readonly Func<Session, string, bool, Task> _teardownAsync;      // the TeardownCoordinator's pair — the failure path and the pump's finally both ride it
    private readonly Func<RoutePolicy?> _getExitRouting;        // the LIVE exit-routing policy (hot reload) — app mode's target line reads it, same as the façade's EffectiveDefault did
    private readonly Func<bool> _socketMarkEscapes;             // the façade's seam: whether a Direct-route DoH socket escapes the full tunnel by itself (Linux SO_MARK)
    private readonly Func<string?> _dohProviderRoutesStatePath; // the façade's seam: where the DoH provider routes are mirrored for cleanup-routing
    private readonly Func<string?> _localExitStatePath;         // the façade's seam: where the local-exit router mirrors its routes

    internal SessionPump(
        EngineContext ctx,
        IClientPlatform platform,
        DnsGate dnsGate,
        Action fireStateChanged,
        Func<Session, Action, Task<bool>> runDnsGateStep,
        Action<Session, CancellationToken> watchForTunnelDeath,
        Action<ConnectFailureInfo> fireConnectFailed,
        Func<Session, string, bool, Task> teardownAsync,
        Func<RoutePolicy?> getExitRouting,
        Func<bool> socketMarkEscapes,
        Func<string?> dohProviderRoutesStatePath,
        Func<string?> localExitStatePath)
    {
        _ctx = ctx;
        _platform = platform;
        _dnsGate = dnsGate;
        _fireStateChanged = fireStateChanged;
        _runDnsGateStep = runDnsGateStep;
        _watchForTunnelDeath = watchForTunnelDeath;
        _fireConnectFailed = fireConnectFailed;
        _teardownAsync = teardownAsync;
        _getExitRouting = getExitRouting;
        _socketMarkEscapes = socketMarkEscapes;
        _dohProviderRoutesStatePath = dohProviderRoutesStatePath;
        _localExitStatePath = localExitStatePath;
    }

    /// <summary>The session log's transport token (plan tcp-data-transport), read once registered: nothing for plain udp,
    /// <c> · tcp</c> when the data-link transport is in effect, and the fallback note when tcp was asked for but the
    /// server advertised no data-link (the node then runs on udp).</summary>
    internal static string TransportToken(DataTransport requested, DataTransport active) =>
        requested != DataTransport.Tcp ? "" : active == DataTransport.Tcp ? " · tcp" : " · tcp→udp (server lacks data-link)";

    /// <summary>The effective exit default (plan local-exit-node): a runtime preferred gateway when set, else the persisted policy's. "local" means this machine's own internet.
    /// Plan full-tunnel-app-domain-rules: one rule for every routed session — a missing default means auto (the first available node).
    /// #347: read at CONNECT only — the answer is frozen into <see cref="Session.ConnectTarget"/> for the session's lifetime.</summary>
    private string? EffectiveDefault(string? preferred) => preferred ?? _getExitRouting()?.Default;

    /// <summary>#415: runs ONE pump setup step under the session's <see cref="Session.InstallLock"/> — the same lock
    /// the teardown pair's single-flight entry takes. The step runs only while the session is not torn down
    /// and not cancelled: a teardown that lands mid-setup waits for the step in progress (it holds the lock), and every
    /// later step sees the flip here and is skipped — so nothing installs after the removals and the Connected frame
    /// can never follow the Idle one. False = the session was torn down before this step could run: the pump ends with
    /// <c>return</c> and its finally rides the owner's teardown.</summary>
    private static bool RunInstallStep(Session s, Action step)
    {
        lock (s.InstallLock)
        {
            if (s.TornDown || s.Cts.IsCancellationRequested)
            {
                return false;
            }

            step();
            return true;
        }
    }

    internal async Task PumpAsync(Session s)
    {
        var ct = s.Cts.Token;
        try
        {
            var startTask = Task.Run(() => s.Node.StartAsync(ct), ct);
            _watchForTunnelDeath(s, ct); // plan auto-reconnect: a pump exit that is not our own teardown re-establishes the session

            // Registration can fail for many reasons (dropped handshake, server silence, socket error): surface the REAL one —
            // previously this task's fault went unobserved and every failure looked like a generic overlay-IP timeout.
            var ipWait = NetConfig.WaitForOverlayIpAsync(() => s.Node.OverlayIp, TimeSpan.FromSeconds(15));
            if (await Task.WhenAny(startTask, ipWait) == startTask && !ct.IsCancellationRequested && startTask.IsFaulted)
            {
                var reason = FailureReason(startTask); // null when the fault was our own cancellation — a graceful stop, not an error
                if (reason is not null) { await FailConnectAsync(s, RootCause(startTask), reason); return; }
            }

            var ip = ct.IsCancellationRequested ? null : await ipWait;
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (ip is null)
            {
                // Registration still hanging at the deadline — same family as register silence: no exception exists to classify, so it is transient by definition.
                await FailConnectAsync(s, null, "timed out waiting for an overlay IP from the server (check the client against the server's web ui — revoked or unknown clients are refused)");
                return;
            }

            // #415: every step below runs under the session's install lock (see RunInstallStep) — a teardown that
            // lands mid-setup waits for the step in progress, and every later step sees the torn-down session and
            // skips: nothing installs after the removals, and Connected is published as one of the steps.
            if (!RunInstallStep(s, () =>
            {
                _platform.ConfigureInterface(s.Tun.Name, ip, s.Node.OverlaySubnet, s.Node.OverlayIpv6, s.Node.OverlaySubnetIpv6); // spec #639: the v6 address + /48 route ride the same step (null against an old server)
                s.ConfiguredIp = ip;
                s.ConfiguredIpv6 = s.Node.OverlayIpv6;
            }))
            {
                return;
            }

            AppLog.Info($"mesh up: {s.Tun.Name} = {ip}/{NetConfig.Prefix(s.Node.OverlaySubnet)} (server v{s.Node.ServerVersion ?? "?"})" + TransportToken(s.Params.Transport, s.Node.ActiveTransport));

            if (!RunInstallStep(s, () =>
            {
                if (s.Params.ExitNode)
                {
                    try
                    {
                        _platform.SetupExitNodeNat();
                        _ctx.ExitNat = new ExitNatOutcome(true, null); // #181: /api/state exitNat — the NAT truth beside the role, not log-only
                        AppLog.Info($"exit-node ON: this device advertises internet exit; forwarding + NAT for {IdNet.Core.Net.ExitNode.OverlaySpace} enabled");
                    }
                    catch (Exception ex)
                    {
                        _ctx.ExitNat = new ExitNatOutcome(false, ex.Message); // #181: degraded NAT stays visible (banner/doctor) while the session keeps its role
                        AppLog.Error($"exit-node: NAT/forwarding setup failed: {ex.Message} (needs root/CAP_NET_ADMIN — exit egress will not work until fixed)");
                    }
                }
            }))
            {
                return;
            }

            var peers = s.Node.GetPeers();
            AppLog.Info(peers.Count == 0 ? "connected devices: none yet" : $"connected devices ({peers.Count}): " +
                string.Join(", ", peers.Select(x => $"{(string.IsNullOrEmpty(x.Name) ? x.NodeIdHex[..Math.Min(8, x.NodeIdHex.Length)] : x.Name)} {x.OverlayIp}")));

            if (!RunInstallStep(s, () =>
            {
                if (!s.Params.ExitNode) // an exit-node forwards other members' packets out its physical NIC; a default route via this TUN would capture those forwarded packets and loop them back into the mesh (its own PickExitPeer) instead of letting NAT send them out
                {
                    // Plan local-exit-node: effective default "local" → everything exits directly unless carved per-destination into the tunnel.
                    // Plan full-tunnel-app-domain-rules: every full-tunnel session may run LOCAL-default — only when the unmatched target
                    // is explicitly this device (a missing default is auto = TUN-default).
                    // #347: read off the FROZEN target the session was created with (the same snapshot the node's tail and the router
                    // replay) — never the live policy default, which a save landing in the connect-establishment window could move.
                    var wantLocalBase = s.Params.RulesApply && s.ConnectTarget == Gateway.Local;
                    var localTarget = wantLocalBase; // plan macos-app-groups: the effective default at connect, for app mode's router
                    if (s.AppMode)
                    {
                        wantLocalBase = false; // plan macos-app-groups: app mode always runs the TUN base — direct verdicts are reflected per flow
                    }
                    else if (wantLocalBase && _platform.LocalExitUnsupported is { } noLe)
                    {
                        // Never dead-end this host's internet because the OS lacks per-destination routing: the full-tunnel base stays.
                        // A per-app tunnel session (Android) honours "this device" by restricting the tunnel to the selected apps instead.
                        if (s.Params.AppsOnlyVpn)
                        {
                            AppLog.Info("local exit: unmatched traffic of non-selected apps goes direct (per-app tunnel)");
                        }
                        else
                        {
                            AppLog.Warn($"local exit node not supported on {_platform.Name}: {noLe} — falling back to full tunnel");
                        }

                        wantLocalBase = false;
                    }

                    try
                    {
                        if (wantLocalBase)
                        {
                            _platform.SetupLocalExitBase(s.Routing);
                        }
                        else
                        {
                            _platform.SetupFullTunnel(s.Routing);
                        }

                        AppLog.Info(s.AppMode
                            ? "full-tunnel ON (app mode): default route via the tunnel — direct verdicts leave through this device per flow"
                            : wantLocalBase
                            ? "local exit node ON: default route stays on the physical interface — only domains routed to a mesh node enter the tunnel"
                            : s.Node.HasGateway
                                ? "full-tunnel ON: default route via exit gateway"
                                : "full-tunnel armed, but no exit node advertised yet — internet stays down until one joins");
                        if (s.Params.LocalSubnets is { Count: > 0 } ls)
                        {
                            AppLog.Info($"local subnet bypass: {string.Join(", ", ls)}");
                        }

                        // Issue #662: the LOCAL base on a platform without app mode — the apps' OWN connections never
                        // reach the tunnel (per-app pinning fires only inside the mesh walk, and nothing routes an app's
                        // flows into this base), so an enabled `app → gateway` row steers nothing of the app's traffic.
                        // ONE Warn naming the posture at the session start — the same sentence GET /api/routing answers
                        // as `appRowsInertReason`. No line under any other posture: app mode, a node target, the
                        // unsupported fallback above or no enabled app rows at all.
                        if (wantLocalBase && _platform.AppLocalUnsupported is not null && Engine.HasEnabledAppGatewayRow(_getExitRouting()))
                        {
                            AppLog.Warn(Engine.AppRowsInertSentence(_platform.Name));
                        }

                        // Plan dns-two-mode-unification (decision 7): the DoH provider routes — created BEFORE the local-exit
                        // router so its exclusion set is live from its first apply. Dns-forwarding needs host routes only where the
                        // socket cannot escape by itself (macOS/Windows); Linux needs none (SO_MARK). Installed here — after
                        // routing setup, before the resolver goes live.
                        if (s.DnsMode == ClientDnsMode.DnsForwarding && s.DohProviders is { Count: > 0 } provs && !_socketMarkEscapes())
                        {
                            // One route owner covering EVERY provider host for now (07 turns this into per-provider
                            // instances; the leak-guard union already sees the same set).
                            s.ProviderRoutes = new DohProviderRoutes(_platform,
                                _dohProviderRoutesStatePath() ?? ConfigPaths.File(DohProviderRoutes.StateFileName), m => AppLog.Debug($"dns: {m}"));
                            s.ProviderRoutes.SetPins([.. provs.Select(ps => (ps.Url, (IReadOnlyList<IPAddress>)ps.Pins))]);
                        }

                        // Plan local-exit-node: the per-destination router takes over from here. It re-applies itself on every map change and policy hot-reload (the rows stay hot; the default slot is frozen at connect — #347); created only where the platform can do it (the fallback above already ruled out unsupported ones).
                        // Plan route-mode-selector: and only for a rule-applying session (plan full-tunnel-app-domain-rules: every full-tunnel one).
                        if (s.Params.RulesApply && _platform.LocalExitUnsupported is null)
                        {
                            s.LocalExit = new LocalExitRouter(_platform, _getExitRouting, s.Domains!, () => s.Node.PreferredGatewayNodeId, m => AppLog.Debug($"local-exit: {m}"), _localExitStatePath() ?? ConfigPaths.File("local-exit-routes.json"), s.AppMode ? localTarget : wantLocalBase,
                                excluded: ip => s.ProviderRoutes?.Owns(ip) == true, // plan client-dns-modes: pinned provider IPs belong to the provider routes — never both owners on one route
                                missingDefault: null, // plan full-tunnel-app-domain-rules: a missing default is auto (TUN-default) — the same reading wantLocalBase used above
                                noCarveOuts: s.AppMode, // plan macos-app-groups: app mode tracks the effective default only — the node decides per flow
                                connectDefault: s.ConnectTarget); // #347: the frozen default slot — a hot reload moves the rows, never this
                        }

                        if (s.AppMode)
                        {
                            InstallAppDirect(s);
                        }

                        try { s.LocalExit?.Apply(); } catch (Exception e) { AppLog.Warn($"local-exit: initial apply failed: {e.Message} — the next observation change retries"); } // idempotent; a failure here must not kill an otherwise-good connect
                        s.ProviderRoutes?.Apply(); // never throws — a failed add is logged and retried on the next re-pin / base switch
                        s.DirectRoutes?.Apply(); // plan lan-direct #178: the tunnel route exists now — retry adds that were refused before setup (never throws)
                    }
                    catch (Exception ex)
                    {
                        _platform.TeardownFullTunnel(s.Routing); // converges both bases: removes the global rule and flushes table 200 / the /1s
                        // Plan service-start-cleanup-drain #148: this is the guard-armed / no-tunnel-default posture (the leak guard was
                        // armed at the connect press and stands by design) — the line must name the actionable remedy, not just the fact.
                        AppLog.Error($"could not enable {(wantLocalBase ? "local exit node" : "full-tunnel")} routing: {ex.Message} (the tunnel stays up without it — only mesh traffic is routed; routing debris a killed run left may be why — drain it with the client's cleanup-routing command and reconnect)");
                    }
                }
            }))
            {
                return;
            }

            // #415 (d) as #619 item 2 reshaped it: the DNS bring-up is still one gated step, but it no longer takes
            // _dnsGate inside the install lock — the step runs on the dedicated DNS-gate thread, where EnsureLocalDns
            // takes _dnsGate itself (the work manages its own acquisition exactly as before) and the pump's give-up
            // test is the gate hop's post-run check that the session is neither torn down nor cancelled.
            // #619 item 2: the blocking install/proof half runs on the dedicated DNS-gate thread (the hop awaits it)
            // — the pump holds no lock and occupies no pool thread while it runs.
            if (!RunInstallStep(s, () => { s.DnsRoutingReady = true; })) // plan client-dns-modes: routing + provider routes exist — the doh resolver and its redirection may go live now
            {
                return;
            }

            if (!await _runDnsGateStep(s, () =>
            {
                _dnsGate.EnsureLocalDns(s);
                if (s.DnsMode.IsForwarding()) // an exit-node session's effective mode is ALWAYS system (no provider pin exists), so the re-pin loop below can never start for it
                {
                    _ = Task.Run(() => _dnsGate.RepinLoopAsync(s, ct)); // decision 2: periodic provider re-pin over DoH (ends with the session or a degrade)
                }
            }))
            {
                return;
            }

            // #415 (e): the Connected publication is one of the gated steps — a torn-down session never publishes
            // Connected; the frame itself fires AFTER the lock is released, so its handlers never run under the
            // install lock and the Connected frame can never follow the teardown's Idle one.
            if (!RunInstallStep(s, () =>
            {
                _ctx.ReconAttempts = 0; // plan auto-reconnect: only a session that reached Connected resets the re-establishment budget — sessions that die before this cannot mint fresh windows
                _ctx.State = TunnelState.Connected;
                _ctx.Status = $"connected — {ip}";
            }))
            {
                return;
            }

            _fireStateChanged();

            // A server restart resets its IP allocation counter: on (re)register the node may get a NEW overlay IP
            // while the kernel interface still holds the old one. Watch for reassignment and reconfigure. Spec #639:
            // the /128 overlay IPv6 is watched beside it — a restart re-sequences both, and the interface must follow.
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
                var cur = s.Node.OverlayIp;
                var cur6 = s.Node.OverlayIpv6;
                if (cur is null || (cur.Equals(s.ConfiguredIp) && Equals(cur6, s.ConfiguredIpv6)))
                {
                    continue;
                }

                try
                {
                    // #415 (f): the reconfigure is one of the gated steps — a teardown that lands here waits for the
                    // step in progress, and a step that finds the session torn down ends the pump (its finally then
                    // rides the owner's teardown).
                    if (!RunInstallStep(s, () =>
                    {
                        _platform.ConfigureInterface(s.Tun.Name, cur, s.Node.OverlaySubnet, cur6, s.Node.OverlaySubnetIpv6);
                        s.ConfiguredIp = cur;
                        s.ConfiguredIpv6 = cur6;
                        if (s.AppDirectInstalled && _platform is IAppLocalEgress ale)
                        {
                            try { ale.InstallAppDirect(s.Routing); } // plan macos-app-groups: the reflection block matches the overlay source — follow the new one
                            catch (Exception e)
                            {
                                s.Node.LocalEgress = null;
                                s.AppDirectInstalled = false;
                                ale.RemoveAppDirect();
                                AppLog.Error($"app mode: could not re-install the direct-traffic reflection for {cur}: {e.Message} — direct verdicts now go through the tunnel");
                            }
                        }
                    }))
                    {
                        return;
                    }

                    AppLog.Info($"overlay IP reassigned: {s.Tun.Name} = {cur}/{NetConfig.Prefix(s.Node.OverlaySubnet)}");

                    if (_ctx.State == TunnelState.Connected) { _ctx.Status = $"connected — {cur}"; _fireStateChanged(); }
                }
                catch (Exception e) { AppLog.Warn($"could not apply new overlay IP {cur}: {e.Message}"); }
            }

            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException) { /* graceful disconnect/shutdown */ }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                AppLog.Error($"{ex}");
                await FailConnectAsync(s, ex, ex.Message); // same classification as the registration-fault path — no silent failure route left in the engine
                return;
            }
        }
        finally
        {
            if (ct.IsCancellationRequested)
            {
                await _teardownAsync(s, "disconnected", false);
            }
        }
    }

    /// <summary>The real registration/connect failure from a faulted StartAsync task — its root exception's message, so the
    /// status line says WHY (rejection reason, server silence, socket error) instead of a generic timeout. Null when every inner
    /// exception was our own cancellation.</summary>
    private static string? FailureReason(Task startTask) =>
        startTask.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException)?.Message;

    /// <summary>The root exception of a faulted StartAsync task — the first inner that is not our own cancellation, mirroring
    /// <see cref="FailureReason"/> which keeps only its message. Null when every inner was a cancellation.</summary>
    private static Exception? RootCause(Task startTask) =>
        startTask.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException);

    /// <summary>Fires the typed connect-failure outcome and then runs today's failure path unchanged — status line wording stays
    /// byte-identical; classification rides along as additive metadata only.</summary>
    private async Task FailConnectAsync(Session s, Exception? rootCause, string reasonText)
    {
        _fireConnectFailed(new ConnectFailureInfo(reasonText, IsFatalConnectFailure(rootCause)));
        await FailAsync(s, reasonText);
    }

    /// <summary>The one fatal class: the server refused our handshake (<see cref="HandshakeRejectedException"/> — it closed right
    /// after m1: unknown/revoked client or an outdated server key in the config). Nothing about the network can change that until the
    /// config is replaced. Everything else is a transient blip worth retrying while desire stands: register silence (TimeoutException),
    /// socket/DNS errors around dial/write/read (SocketException / IOException / resolve failures) and any other unexpected fault.</summary>
    private static bool IsFatalConnectFailure(Exception? e) => e is HandshakeRejectedException;

    /// <summary>Registration/connect failure: tear everything down and surface the error in the status line.</summary>
    private async Task FailAsync(Session s, string message)
    {
        AppLog.Error($"connect failed: {message}");
        s.Cts.Cancel();
        await _teardownAsync(s, $"error: {message}", true);
    }

    /// <summary>App mode's direct-traffic sink (plan macos-app-groups, re-designed by issue #19): once the TUN base is up, the
    /// platform starts its userspace termination machinery (macOS: the <c>MacLocalRelay</c> over its raw-BPF WAN egress — no pf
    /// rule is installed any more — and its flow resolver starts answering <c>local</c>) and only then is
    /// <see cref="IAppLocalEgress.Reflect"/> wired as the node's <see cref="MeshNode.LocalEgress"/>, because a direct verdict
    /// handed to a session without the running relay has no egress and is dropped. A failure never takes the session down: it is
    /// logged, the half-installed plumbing is removed, and the sink stays unwired, so local verdicts fall through to the
    /// tunnel's pick.</summary>
    private void InstallAppDirect(Session s)
    {
        var egress = (IAppLocalEgress)_platform; // AppModeFor checked it
        try
        {
            egress.InstallAppDirect(s.Routing);
        }
        catch (Exception ex)
        {
            egress.RemoveAppDirect(); // best effort by contract: switch the resolver back, drop any half-installed block
            AppLog.Error($"app mode: could not install the direct-traffic reflection: {ex.Message} (the session stays up — direct verdicts go through the tunnel until the next connect)");
            return;
        }

        s.Node.LocalEgress = egress.Reflect;
        s.AppDirectInstalled = true;
        var target = EffectiveDefault(s.Node.PreferredGatewayNodeId) switch
        {
            null => "auto",
            Gateway.Local => "this device",
            _ => "node",
        };
        AppLog.Info($"app mode: direct traffic is reflected through pf (target {target})");
    }
}
