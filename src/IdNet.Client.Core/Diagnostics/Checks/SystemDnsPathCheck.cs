using System.Net;
using System.Net.Sockets;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DNS-layer verdict for the field complaint "DNS went silent mid-session, only a restart fixed it" (plan #171).
/// Two probes, one verdict: <b>liveness</b> — a foreign-name A-query (<c>idnet-path-probe.invalid</c>) at the session's own
/// resolver answers within 3 s at all (timeout = the receive loop died or nothing listens; SERVFAIL = the forwarder chain
/// is dead — both were previously indistinguishable from "the internet is down"), and <b>redirection reality</b> — does the
/// OS actually still send system DNS to that resolver (Linux chain/jump/guard via <see cref="IClientDiagnostics.DnsRedirectProbe"/>,
/// Windows adapter lists): an absent or stale redirect means apps silently use the machine's DNS again — lookups "work" but
/// bypass the tunnel, and a guard without its loopback ACCEPT twin eats the redirected packets (the pre-#147 shape).
/// A platform with no in-process capture of its redirect (macOS) is judged by the session's own BEHAVIOURAL proof instead
/// (spec #312, mechanism replaced by #322): the stats frame carries the address:port the resolver is bound to and whether a
/// fresh name resolved through the SYSTEM resolver reached it at install (<see cref="Engine.DnsObservationStatus.ObservationActive"/>),
/// with the failing layer's own word when it did not — a frame that never saw one fails naming that layer rather than passing
/// as an honest unknown. A frame with observation off and no failing layer is deliberate (an exit-node session applies no
/// routing rules to its own traffic): it skips, never fails.
/// Non-gate by design: a dead local DNS does not make the data-plane checks meaningless — the peer paths ride TCP, not DNS.
/// Every Fail/Warn also lands in <c>AppLog</c> as ONE <c>dns-path:</c> evidence line so the saved diagnostic report carries
/// the counters (receivedErrors, cache hits, last forwarder error) even when the doctor is closed again.</summary>
public sealed class SystemDnsPathCheck : IDiagCheck
{
    /// <summary>The probe name carries no zone, can never resolve for real, and is distinguishable in any upstream log.</summary>
    private const string ProbeName = "idnet-path-probe.invalid";

    public string Id => "system-dns-path";

    public DiagLayer Layer => DiagLayer.Dns;

    public string Title => "System DNS reaches the internet through the session resolver";

    public bool Gate => false; // a dead local resolver is THE finding — it never invalidates the layers above

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        // 1. Mode gate — in system mode idnet deliberately never touches the system resolver: nothing here is broken,
        //    it simply does not exist. Same egress read as doh-reachability (its DegradedToSystem Warn covers the
        //    configured-forwarding/running-system split; reaching here with effective=system means plain system mode).
        //    An exit-node session also lands here by construction: the engine forces its effective mode to system, because
        //    the routing rules do not apply to a session that forwards other members' traffic (spec #322).
        var egress = ctx.DnsEgressProvider?.Invoke()
            ?? (ctx.Settings as RoutingSettings is { } routing
                ? new DiagDnsEgress(routing.DnsMode.ToWire(), routing.DnsMode.ToWire(), [.. routing.DnsProviders])
                : null);
        if (egress is null)
        {
            return Result(DiagStatus.Skip, "DNS egress mode unknown", null);
        }

        if (egress.EffectiveMode != ClientDnsModes.DnsForwarding)
        {
            return Result(DiagStatus.Skip, $"system DNS mode — the system resolver is deliberately left alone (mode {egress.EffectiveMode})", null);
        }

        var endpoint = ctx.MeshResolverEndpointProvider?.Invoke() ?? new IPEndPoint(IPAddress.Loopback, Engine.LocalDnsPort);
        var frame = ctx.StatsSnapshotProvider?.Invoke() is StatsSnapshot snap ? snap.Dns : null;

        // 2. Liveness probe — 3 s of the runner's 5 s budget, the rest is for the platform capture below.
        var (alive, rcode, silentDetail) = await ProbeResolverAsync(endpoint, ct).ConfigureAwait(false);
        var expectedAddress = frame?.BindAddress ?? endpoint.Address.ToString();
        var redirect = (ctx.Platform as IClientDiagnostics)?.DnsRedirectProbe(expectedAddress, endpoint.Port);
        var redirectTail = redirect?.Detail ?? "system DNS on this platform is proven by a fresh name resolved through the system resolver";

        if (alive is null)
        {
            return Fail($"the session resolver at {endpoint} is not answering — {silentDetail}; {redirectTail}",
                $"reconnect the session (stop/start rebuilds the resolver); receiveErrors={frame?.ReceiveErrors?.ToString() ?? "?"} in the stats frame tells a dead receive loop from an unbound port",
                egress, frame, "resolver silent");
        }

        if (alive == false)
        {
            // The loop answers — the forwarder chain behind it does not. The forwarder swallows every provider failure
            // into SERVFAIL; the frame's DoH tail is the only witness of WHY.
            var doh = frame?.DoH;
            return Fail($"the session resolver answers SERVFAIL for foreign names — the forwarder chain is dead ({string.Join(", ", egress.DnsProviders ?? [DohProviders.DefaultPreset])}); {redirectTail}",
                $"doh-reachability names the provider; doH last error: {doh?.LastErrorMessage ?? "not recorded"}" +
                (doh?.LastErrorAtUtc is { } at ? $" at {at:O}" : string.Empty),
                egress, frame, "forwarder chain dead");
        }

        // 3. Redirection reality — only meaningful while the resolver itself answers.
        if (redirect is null)
        {
            // This platform offers no in-process capture of its redirect (macOS: DnsRedirectProbe answers null). Spec #322:
            // there the redirect IS the system resolver — the active network service's DNS points at the address this
            // session's resolver is bound to on loopback:53 — and the install-time proof is a fresh name resolved THROUGH
            // the system resolver, counted by our resolver. The frame carries both the bound address:port and the verdict
            // plus the failing layer's own word; the check quotes them instead of guessing a layer.
            var path = frame is null ? $"{expectedAddress}:{endpoint.Port}" : $"{frame.BindAddress ?? expectedAddress}:{frame.Port}";

            if (frame is null)
            {
                return Warn($"the session resolver answered {rcode} at {endpoint} — but no live stats frame carries the system-path proof, so a system resolver that reaches us cannot be told from one that answers elsewhere",
                    "reconnect, then re-run the doctor: the install-time proof through the system resolver is what this platform has",
                    egress, null, "system-path proof unproven");
            }

            if (!frame.ObservationActive && frame.ObservationInertReason is null)
            {
                // ObservationActive also requires the session to APPLY the routing rules (spec #322): an exit-node session
                // never does — its own traffic goes straight out — so the engine forces system DNS egress and records no
                // inert reason when no rule asked for observation. False-without-a-reason is therefore a deliberate shape,
                // not a fault: nothing here is inert and there is nothing for a domain row to steer.
                return Result(DiagStatus.Skip, $"resolver answered {rcode} at {endpoint}; DNS observation is off for this session and the engine named no failing layer — the routing rules do not apply in an exit-node session, so there is nothing for the system-path proof to steer", null);
            }

            if (!frame.ObservationActive)
            {
                return Fail($"the system-path proof missed — a fresh name resolved through the system resolver never reached the resolver bound at {path}; the engine's own word: {LayerWord(frame)}",
                    "reconnect to retry the install; a miss means the OS resolver answered somewhere else (the service override did not take, or another resolver owns the name) — the named layer is the proof that failed",
                    egress, frame, "system DNS does not reach the resolver");
            }

            return Result(DiagStatus.Pass, $"resolver answered {rcode} at {endpoint}; system DNS reaches the session resolver — the system resolver's DNS points at {path} and a fresh name resolved through it was counted by this resolver at install", null);
        }

        if (!redirect.ChainPresent)
        {
            return Fail($"system DNS redirection is gone — {redirect.Detail}",
                "reconnect (the redirection reinstalls with the session); until then apps use the machine's own DNS — lookups succeed but bypass the tunnel and its observation",
                egress, frame, "redirection absent");
        }

        if (!redirect.PointsAtResolver)
        {
            return Fail($"system DNS does not point at this session's resolver ({expectedAddress}:{endpoint.Port}) — {redirect.Detail}",
                "reconnect (the override/chain re-points at the live bind); a half-applied set means an adapter came or went mid-session",
                egress, frame, "redirection stale");
        }

        if (!redirect.GuardAllowsRedirected)
        {
            return Fail($"the leak guard is dropping the redirected DNS packets — {redirect.Detail}",
                "the pre-#147 silence: reinstall the guard (its rule set carries the loopback ACCEPT twin now) — until then every redirected :53 packet is DROPped without a trace",
                egress, frame, "guard eats redirect");
        }

        return Result(DiagStatus.Pass, $"resolver answered {rcode} at {endpoint}; {redirect.Detail}", null);
    }

    /// <summary>One A-query round trip at the session resolver. Returns alive + the rcode name, or alive=null with the
    /// silence detail (timeout / refused / unparseable — the last one reported as silent too: a foreign responder on
    /// our port is a fault of the same family, named in the detail).</summary>
    private static async Task<(bool? Alive, string? Rcode, string Detail)> ProbeResolverAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        using var udp = new UdpClient(endpoint.AddressFamily);
        try
        {
            udp.Connect(endpoint); // connected like MeshDnsCheck: stray datagrams can never answer
        }
        catch (SocketException e)
        {
            return (null, null, $"no socket toward it ({e.Message})");
        }

        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        byte[] reply;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(3)); // the runner's own 5 s must never be the one that fires first
        try
        {
            await udp.SendAsync(DnsWire.BuildQuery(id, ProbeName, DnsWire.TypeA), probe.Token).ConfigureAwait(false);
            reply = (await udp.ReceiveAsync(probe.Token).ConfigureAwait(false)).Buffer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the runner attributes its own cancellation — never mask it as a verdict
        }
        catch (OperationCanceledException)
        {
            return (null, null, "answered nothing within 3 s — silence is exactly what a dead receive loop looks like from outside");
        }
        catch (SocketException e)
        {
            return (null, null, $"refused ({e.Message}) — nothing is bound to that port");
        }

        if (!DnsWire.TryParseResponse(reply, out var rid, out var rcode, out _, out _) || rid != id)
        {
            return (null, null, "answered something this DNS codec cannot read — something else owns that port");
        }

        var name = rcode switch
        {
            DnsWire.RcodeNoError => "NOERROR",
            DnsWire.RcodeNxDomain => "NXDOMAIN",
            DnsWire.RcodeServFail => "SERVFAIL",
            DnsWire.RcodeRefused => "REFUSED",
            _ => $"rcode {rcode}",
        };
        return (rcode == DnsWire.RcodeServFail ? false : true, name, name);
    }

    /// <summary>Every Fail/Warn appends the one-line machine evidence (version-free — the report header carries that) to
    /// the app log before the result leaves this method, so a saved diagnostic report explains the verdict even after
    /// the doctor page closed. Nulls print as ? — the line stays greppable when no session frame exists.</summary>
    private DiagCheckResult Fail(string detail, string hint, DiagDnsEgress egress, Engine.DnsObservationStatus? frame, string verdict)
    {
        Evidence(egress, frame, verdict);
        return Result(DiagStatus.Fail, detail, hint);
    }

    /// <summary>A <c>Warn</c> verdict with the same one-line evidence as <see cref="Fail"/>: the check has no contradictory
    /// fact (a live frame, or one that named a failing layer), only the absence of the proof.</summary>
    private DiagCheckResult Warn(string detail, string hint, DiagDnsEgress egress, Engine.DnsObservationStatus? frame, string verdict)
    {
        Evidence(egress, frame, verdict);
        return Result(DiagStatus.Warn, detail, hint);
    }

    private static void Evidence(DiagDnsEgress egress, Engine.DnsObservationStatus? frame, string verdict) =>
        AppLog.Warn($"dns-path: {verdict} · mode {egress.ConfiguredMode}/{egress.EffectiveMode} · chain {egress.DnsProviders?.Count ?? 0} · pinned {frame?.DnsPinned?.Sum(p => p.Count) ?? 0}" +
            $" · queries fwd={frame?.ForwardedQueries ?? 0} fail={frame?.FailedForwards ?? 0} cache={frame?.CacheHits ?? 0} received-errors={frame?.ReceiveErrors?.ToString() ?? "?"}" +
            $" · last {frame?.DoH?.LastErrorMessage ?? "none"}");

    /// <summary>The failing layer word the engine's own proof left on the frame (spec #312 / #322) — quoted verbatim, never
    /// guessed; a frame that carries no reason still says which shape it is, so "inert" is never a bare word.</summary>
    private static string LayerWord(Engine.DnsObservationStatus frame) =>
        frame.ObservationInertReason ?? $"the session recorded no failing layer (mode {frame.Mode}, redirect installed={(frame.RedirectInstalled ? "yes" : "no")})";

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
