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
        var redirectTail = redirect is null ? "redirect state not probeable on this platform" : redirect.Detail;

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
            return Result(DiagStatus.Pass,
                $"resolver answered {rcode} at {endpoint}; {redirectTail}", null); // macOS posture: honest unknown, never a silent Pass-as-healthy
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
        AppLog.Warn($"dns-path: {verdict} · mode {egress.ConfiguredMode}/{egress.EffectiveMode} · chain {egress.DnsProviders?.Count ?? 0} · pinned {frame?.DnsPinned?.Sum(p => p.Count) ?? 0}" +
            $" · queries fwd={frame?.ForwardedQueries ?? 0} fail={frame?.FailedForwards ?? 0} cache={frame?.CacheHits ?? 0} received-errors={frame?.ReceiveErrors?.ToString() ?? "?"}" +
            $" · last {frame?.DoH?.LastErrorMessage ?? "none"}");
        return Result(DiagStatus.Fail, detail, hint);
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
