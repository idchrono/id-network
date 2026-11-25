using System.Globalization;
using System.Net;
using System.Net.Sockets;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Logging;
using IdNet.Core.Mesh;

namespace IdNet.Client.Diagnostics.Trace;

/// <summary>What a trace knew besides its own result — the report's routing table, gateways, system DNS servers and the
/// log lines of its window, captured when it ended so a later download describes the trace, not the present.</summary>
public sealed record RouteTraceSnapshot(TraceSessionFacts Facts, IReadOnlyList<TraceTableRow> Table, IReadOnlyList<TraceGateway> Gateways,
    IReadOnlyList<string> SystemDns, DateTime EndedUtc, IReadOnlyList<LogEntry> Logs);

/// <summary>The route trace (spec #300): resolves the URL's host through the session's real resolver path, predicts the
/// path with the packet path's own walk (<see cref="IRouteTraceHost.ExplainRoute"/>) plus the kernel layer, arms the
/// one-shot flow tap, requests the URL for real (<see cref="IRouteTraceProbe"/>), and compares what the engine did with
/// the probe's flow against the prediction (decision 5). Owned by <c>DesktopApp</c>; single flight like
/// <see cref="DiagRunner"/> (a concurrent run is refused, never queued); only the last trace is kept. The engine, the
/// probe, the clock and the log ring are seams — tests run it with no network at all.</summary>
public sealed class RouteTracer
{
    public const string ConnectFirst = "connect first";
    public const string ExitNodeSession = "this device is an exit node";
    public const string AlreadyRunning = "a trace is already running";
    public const string NoIpv4 = "no IPv4 address — the data plane is IPv4";
    public const string LocalCarveMissing = "local carve missing — the flow entered the tunnel";
    public const string TableChanged = "the routing table changed during the trace — re-run it";
    public const string DomainRowsInert = "domain rows inert in this mode — the OS resolver answers, idnet observes no names";

    /// <summary>Spec #312: the routing table asks per-domain routing but the session does not prove that ordinary lookups are
    /// observed — so a domain row cannot match real app traffic, whatever the resolver answered for this trace.</summary>
    public const string ObservationInert = "DNS observation is not running — a domain row cannot match ordinary traffic";

    /// <summary>Spec #312: a domain row decided the walk for a mapping the trace's own resolution created, so the match
    /// proves the row's mechanics, not that ordinary app traffic takes it.</summary>
    public const string MappingUnproven = "the trace's own lookup created this mapping — not proof that ordinary traffic takes the row";

    /// <summary>Spec #312: a domain row decided the walk while observation is not proven at all.</summary>
    public const string ObservationNotProven = "DNS observation is not proven — this row cannot match ordinary traffic";

    /// <summary>The probe's whole budget (decision 1: ~10 s); the tap lives a little longer so late answers still count.</summary>
    public static readonly TimeSpan ProbeBudget = TimeSpan.FromSeconds(10);

    /// <summary>The resolution's own cap — a hung OS resolver must not hold the trace forever.</summary>
    public static readonly TimeSpan DnsBudget = TimeSpan.FromSeconds(8);

    /// <summary>How far back the report's warn/error lines reach (decision 7).</summary>
    public static readonly TimeSpan LogLookback = TimeSpan.FromMinutes(15);

    private const string SkippedOffline = "skipped — node offline"; // the walk's outcome prefix for an offline row gateway (RouteWalkOutcome.SkippedOffline)

    private readonly IRouteTraceHost _host;
    private readonly IRouteTraceProbe _probe;
    private readonly TimeProvider _clock;
    private readonly Func<IReadOnlyList<LogEntry>> _logs;
    private readonly object _gate = new();
    private int _running;
    private RouteTrace? _last;
    private RouteTraceSnapshot? _lastSnapshot;

    public RouteTracer(IRouteTraceHost host, IRouteTraceProbe? probe = null, TimeProvider? clock = null, Func<IReadOnlyList<LogEntry>>? logs = null)
    {
        _host = host;
        _probe = probe ?? new HttpRouteTraceProbe();
        _clock = clock ?? TimeProvider.System;
        _logs = logs ?? AppLog.Entries;
    }

    /// <summary>The most recent completed trace, or null before the first one.</summary>
    public RouteTrace? Last { get { lock (_gate) { return _last; } } }

    /// <summary>What the most recent trace captured besides its result (null before the first one).</summary>
    public RouteTraceSnapshot? LastSnapshot { get { lock (_gate) { return _lastSnapshot; } } }

    /// <summary>Whether this host can trace at all (null) or why not.</summary>
    public string? Unsupported => _host.Unsupported;

    /// <summary>Runs one trace. Refused (never queued) on a host that cannot trace, while another trace runs, without a
    /// connected session, and on an exit-node session; otherwise the trace — every failure of the traced path is IN it as a
    /// problem. <paramref name="progress"/> gets (step, status) per step: steps <c>dns</c>, <c>route</c>, <c>probe</c>,
    /// <c>verdict</c>; statuses <c>running</c> then <c>pass</c> | <c>warn</c> | <c>fail</c> | <c>skip</c>. A throwing listener
    /// never disturbs the trace.</summary>
    public async Task<RouteTraceOutcome> RunAsync(RouteTraceTarget target, Action<string, string>? progress = null, CancellationToken ct = default)
    {
        if (_host.Unsupported is { } why)
        {
            return new RouteTraceOutcome(null, why);
        }

        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return new RouteTraceOutcome(null, AlreadyRunning);
        }

        try
        {
            var facts = _host.Session();
            if (facts is null)
            {
                return new RouteTraceOutcome(null, ConnectFirst);
            }

            if (facts.ExitNode)
            {
                return new RouteTraceOutcome(null, ExitNodeSession);
            }

            var (trace, snapshot) = await TraceAsync(target, facts, progress, ct).ConfigureAwait(false);
            lock (_gate)
            {
                _last = trace;
                _lastSnapshot = snapshot;
            }

            return new RouteTraceOutcome(trace, null);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task<(RouteTrace, RouteTraceSnapshot)> TraceAsync(RouteTraceTarget target, TraceSessionFacts facts, Action<string, string>? progress, CancellationToken ct)
    {
        var startedUtc = _clock.GetUtcNow().UtcDateTime;
        var t0 = _clock.GetTimestamp();
        var fpBefore = _host.PolicyFingerprint();
        var table = _host.Table();
        var gateways = _host.Gateways();
        var systemDns = _host.SystemDnsServers();
        var problems = new List<string>();
        AppLog.Info($"route trace: {target.Display} — started");

        // ---- DNS (decision 2) ----
        Report(progress, "dns", "running");
        var (dns, probed) = await ResolveAsync(target, facts, systemDns, startedUtc, ct).ConfigureAwait(false);
        if (dns.Error is { } dnsError)
        {
            problems.Add($"DNS failure: {dnsError}");
        }
        else if (probed is null)
        {
            problems.Add(NoIpv4);
        }

        Report(progress, "dns", probed is null ? "fail" : "pass");

        TracePrediction predicted;
        TraceObservation observed;
        TraceProbe probe;
        // Spec #312: an enabled domain row can match only through live observation — when the session does not prove it
        // (macOS's inert pf anchor was the reported case), the trace must not answer `ok` about the row.
        var observationInert = false;
        if (probed is null)
        {
            predicted = new TracePrediction("none", RouteExplanation.ActionNone, RouteExplanation.SourceNone, null, null, null,
                [new TraceStep(null, "destination", "no IPv4 address to route — nothing was sent")]);
            observed = new TraceObservation(false, null, null, 0, 0);
            probe = TraceProbe.NotRun("not attempted — no IPv4 address to probe");
            Report(progress, "route", "skip");
            Report(progress, "probe", "skip");
        }
        else
        {
            // ---- prediction (decision 3) ----
            Report(progress, "route", "running");
            observationInert = table.Any(r => r.Enabled && r.Kind == "domain") && !facts.ObservationActive;
            predicted = Predict(target, facts, dns, probed, table, gateways, problems, observationInert);
            Report(progress, "route", observationInert ? "fail"
                : predicted.Steps.Any(s => s.Outcome.StartsWith(SkippedOffline, StringComparison.Ordinal)) ? "warn" : "pass");

            // ---- observation (decision 4) + probe (decision 1) ----
            Report(progress, "probe", "running");
            (observed, probe) = await ObserveAsync(target, probed, gateways, problems, ct).ConfigureAwait(false);
            Report(progress, "probe", probe.HttpStatus is not null ? "pass" : "fail");
        }

        var fpAfter = _host.PolicyFingerprint();
        var expectedRefusal = predicted.Action == RouteExplanation.ActionBlock && observed.Verdict == FlowTapResult.VerdictRefused;
        if (probed is not null)
        {
            if (Mismatch(predicted, observed, facts, table, gateways) is { } mismatch)
            {
                problems.Add(mismatch);
            }

            if (probe.HttpStatus is null && !expectedRefusal)
            {
                problems.Add($"no answer: {probe.Error ?? "the destination did not answer"}");
            }
        }

        if (fpBefore != fpAfter)
        {
            problems.Add(TableChanged);
        }

        var verdict = new TraceVerdict(problems.Count > 0 ? TraceVerdict.Problem : expectedRefusal ? TraceVerdict.Blocked : TraceVerdict.Ok, problems);
        // Spec #312: a domain row that decided the walk only through a mapping the trace itself created (or while observation
        // is not proven at all) must not read as a clean `pass` — a truthfulness signal, not a hard failure.
        var decidedByDomainRow = predicted.Source == RouteExplanation.SourceRow && predicted.RowIndex is { } decidedRow
            && table.Any(r => r.Index == decidedRow && r.Kind == "domain");
        var hops = BuildHops(target, facts, dns, predicted, observed, probe, verdict, expectedRefusal,
            observationUnproven: decidedByDomainRow && !facts.ObservationActive,
            mappingUnproven: decidedByDomainRow && !dns.MappedBefore);
        var durationMs = (int)_clock.GetElapsedTime(t0).TotalMilliseconds;
        var trace = new RouteTrace(Guid.NewGuid().ToString("N"), startedUtc, durationMs, target,
            new TraceSession(facts.DnsMode, facts.Transport, facts.PreferredGateway, facts.Default, fpBefore, fpAfter),
            dns, predicted, observed, probe, hops, verdict);
        AppLog.Info($"route trace: {target.Display} — {verdict.Status}" + (problems.Count > 0 ? $" ({string.Join("; ", problems)})" : ""));
        Report(progress, "verdict", verdict.Status switch { TraceVerdict.Ok => "pass", TraceVerdict.Blocked => "warn", _ => "fail" });

        var endedUtc = _clock.GetUtcNow().UtcDateTime;
        return (trace, new RouteTraceSnapshot(facts, table, gateways, systemDns, endedUtc, CaptureLogs(startedUtc, endedUtc)));
    }

    // ---- DNS ----------------------------------------------------------------------------------------------------------

    private async Task<(TraceDns Dns, IPAddress? Probed)> ResolveAsync(RouteTraceTarget target, TraceSessionFacts facts, IReadOnlyList<string> systemDns,
        DateTime startedUtc, CancellationToken ct)
    {
        var d0 = _clock.GetTimestamp();
        int Ms() => (int)_clock.GetElapsedTime(d0).TotalMilliseconds;

        if (IPAddress.TryParse(target.Host, out var literal))
        {
            return Finish(TraceDns.ResolverLiteral, null, false, [literal], null);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DnsBudget);
        var viaSession = target.IsMeshName || facts.DnsMode == ClientDnsModes.DnsForwarding;
        if (viaSession)
        {
            DnsResolution? r;
            try
            {
                r = await _host.ResolveSessionAsync(target.Host, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                r = new DnsResolution(target.IsMeshName ? DnsResolution.MeshDirectory : DnsResolution.Forwarder, null, false, [],
                    $"the session resolver did not answer within {DnsBudget.TotalSeconds:0} s");
            }

            if (target.IsMeshName)
            {
                return r is null
                    ? Finish(TraceDns.ResolverMeshDirectory, null, false, [], "no session resolver runs — a mesh name cannot be resolved")
                    : Finish(TraceDns.ResolverMeshDirectory, null, false, r.Addresses, r.Error);
            }

            if (r is not null && r.Resolver != DnsResolution.None)
            {
                return Finish(TraceDns.ResolverForwarder, r.AnsweredBy, r.FromCache, r.Addresses, r.Error);
            }

            // zone-only (or no) session resolver: the name resolves through the OS, exactly as an app's lookup would
        }

        var answeredBy = systemDns.Count > 0 ? $"system DNS {string.Join(", ", systemDns)}" : "system DNS (servers not detected)";
        try
        {
            var addresses = await _host.ResolveSystemAsync(target.Host, cts.Token).ConfigureAwait(false);
            return Finish(TraceDns.ResolverOs, answeredBy, false, addresses, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Finish(TraceDns.ResolverOs, answeredBy, false, [], $"the OS resolver did not answer within {DnsBudget.TotalSeconds:0} s");
        }
        catch (SocketException e)
        {
            return Finish(TraceDns.ResolverOs, answeredBy, false, [], $"the OS resolver failed: {e.Message}");
        }

        (TraceDns, IPAddress?) Finish(string resolver, string? by, bool cache, IReadOnlyList<IPAddress> addresses, string? error)
        {
            var probed = error is null ? addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) : null;
            var observedDomains = probed is null ? [] : _host.ObservedDomains(probed);
            // Spec #312: decided against the ring captured when the trace STARTED, so the trace's own answer (fed to the same
            // map by ResolveSessionAsync just above) can never count as prior observation.
            var mappedBefore = probed is not null && WasMappedBefore(facts.ObservationBefore, probed, observedDomains, startedUtc);
            return (new TraceDns(resolver, by, cache, Ms(), [.. addresses.Select(a => a.ToString())], probed?.ToString(), observedDomains,
                mappedBefore, error), probed);
        }
    }

    /// <summary>Whether <paramref name="probed"/> already had a live observed name before the trace's resolution ran (spec
    /// #312): an entry of the pre-trace observation ring names that very address and its name is still live for it. The age
    /// bound is the map's own TTL cap — an observation older than that cannot still be steering, so it is not evidence.
    /// A mapping missing from the ring (only the latest <see cref="IpDomainMap.RecentLimit"/> observations ride it) reads
    /// false: the trace then under-claims instead of earning an `ok` from its own lookup.</summary>
    private static bool WasMappedBefore(IReadOnlyList<IpDomainMap.Observation>? before, IPAddress probed, IReadOnlyList<string> liveNames, DateTime startedUtc)
    {
        if (before is not { Count: > 0 } || liveNames.Count == 0)
        {
            return false;
        }

        var stillPossible = startedUtc - TimeSpan.FromSeconds(IpDomainMap.DefaultMaxTtlSeconds);
        return before.Any(o => o.AtUtc >= stillPossible && o.AtUtc < startedUtc
            && IPAddress.TryParse(o.FirstIp, out var ip) && ip.Equals(probed)
            && liveNames.Contains(o.Domain, StringComparer.OrdinalIgnoreCase));
    }

    // ---- prediction ---------------------------------------------------------------------------------------------------

    private TracePrediction Predict(RouteTraceTarget target, TraceSessionFacts facts, TraceDns dns, IPAddress probed,
        IReadOnlyList<TraceTableRow> table, IReadOnlyList<TraceGateway> gateways, List<string> problems, bool observationInert)
    {
        var steps = new List<TraceStep>();
        if (dns.Resolver == TraceDns.ResolverOs)
        {
            steps.Add(new TraceStep(null, $"dns mode {facts.DnsMode}", DomainRowsInert));
        }

        if (observationInert) // spec #312: before the walk that the row would win — say whether the row can work for real traffic
        {
            problems.Add(facts.ObservationInertReason is { Length: > 0 } why ? $"{ObservationInert} ({why})" : ObservationInert);
        }

        if (table.Any(r => r.Enabled && r.Kind == "app"))
        {
            steps.Add(new TraceStep(null, "app rows", "not evaluated — the probe carries no app identity"));
        }

        var explained = _host.ExplainRoute(probed);
        if (explained is null)
        {
            problems.Add("the session ended during the trace");
            return new TracePrediction(TracePrediction.LayerTunnel, RouteExplanation.ActionNone, RouteExplanation.SourceNone, null, null, null, steps);
        }

        steps.AddRange(explained.Steps.Select(s => new TraceStep(s.Row, s.What, s.Outcome)));
        string layer;
        if (explained.Action == RouteExplanation.ActionMesh)
        {
            layer = TracePrediction.LayerMesh;
        }
        else if (_host.KernelLocal(probed) is { } carve)
        {
            layer = TracePrediction.LayerKernelLocal;
            steps.Add(new TraceStep(null, "kernel", $"out this device — {carve}"));
        }
        else
        {
            layer = TracePrediction.LayerTunnel;
        }

        return new TracePrediction(layer, explained.Action, explained.Source, explained.RowIndex, explained.NodeId,
            NameOf(explained.NodeId, gateways), steps);
    }

    // ---- observation + probe ------------------------------------------------------------------------------------------

    private async Task<(TraceObservation, TraceProbe)> ObserveAsync(RouteTraceTarget target, IPAddress probed, IReadOnlyList<TraceGateway> gateways,
        List<string> problems, CancellationToken ct)
    {
        IFlowTap? tap = null;
        try
        {
            tap = _host.ArmFlowTap(probed, (ushort)target.Port, ProbeBudget + TimeSpan.FromSeconds(5));
            if (tap is null)
            {
                problems.Add("the session ended during the trace");
            }
        }
        catch (InvalidOperationException e)
        {
            problems.Add($"the flow tap could not be armed: {e.Message}");
        }

        TraceProbe probe;
        FlowTapResult? seen;
        try
        {
            probe = await _probe.RunAsync(target, probed, port => tap?.BindSourcePort(port), ProbeBudget, ct).ConfigureAwait(false);
        }
        finally
        {
            seen = tap?.Result;
            tap?.Dispose();
        }

        var observed = seen is null
            ? new TraceObservation(false, null, null, 0, 0)
            : new TraceObservation(true, seen.Verdict, seen.NodeId, seen.PacketsOut, seen.PacketsIn) { NodeName = NameOf(seen.NodeId, gateways) };
        return (observed, probe);
    }

    // ---- verdict (decision 5) -----------------------------------------------------------------------------------------

    /// <summary>The "observed ≠ predicted" problem naming both sides and their sources, or null when they agree.</summary>
    private static string? Mismatch(TracePrediction p, TraceObservation o, TraceSessionFacts facts, IReadOnlyList<TraceTableRow> table, IReadOnlyList<TraceGateway> gateways)
    {
        if (p.Layer == TracePrediction.LayerKernelLocal)
        {
            return o.SeenByEngine ? $"{LocalCarveMissing} (engine: {ObservedWords(o)})" : null;
        }

        if (!o.SeenByEngine)
        {
            return $"predicted {PredictedWords(p)} ({PredictedSource(p)}), but the engine never saw the flow — it did not enter the tunnel";
        }

        var agrees = p.Action switch
        {
            RouteExplanation.ActionGateway or RouteExplanation.ActionMesh when p.NodeId is not null =>
                o.Verdict == FlowTapResult.VerdictPeer && o.NodeId == p.NodeId,
            RouteExplanation.ActionMesh => o.Verdict == FlowTapResult.VerdictNoRoute,
            RouteExplanation.ActionBlock => o.Verdict == FlowTapResult.VerdictRefused,
            RouteExplanation.ActionLocal => o.Verdict == FlowTapResult.VerdictReflected,
            _ => o.Verdict == FlowTapResult.VerdictNoRoute,
        };
        return agrees ? null
            : $"predicted {PredictedWords(p)} ({PredictedSource(p)}), engine {ObservedWords(o)} ({ObservedSource(o, facts, table, gateways)})";
    }

    private static string PredictedWords(TracePrediction p) => p.Action switch
    {
        RouteExplanation.ActionGateway or RouteExplanation.ActionMesh when p.NodeId is not null => p.NodeName ?? p.NodeId,
        RouteExplanation.ActionMesh => "no mesh member — dropped",
        RouteExplanation.ActionBlock => "block",
        RouteExplanation.ActionLocal => "this device",
        _ => "no route",
    };

    private static string PredictedSource(TracePrediction p) => p.Source switch
    {
        RouteExplanation.SourceRow when p.RowIndex is { } i => $"row #{(i + 1).ToString(CultureInfo.InvariantCulture)}",
        RouteExplanation.SourcePreferred => "tail: preferred",
        RouteExplanation.SourceDefault => "tail: default",
        RouteExplanation.SourceAnchor => "tail: anchor",
        RouteExplanation.SourceFirstAvailable => "tail: first available",
        RouteExplanation.SourceOverlay => "mesh member",
        _ => "no source",
    };

    private static string ObservedWords(TraceObservation o) => o.Verdict switch
    {
        FlowTapResult.VerdictPeer => $"sent via {o.NodeName ?? o.NodeId}",
        FlowTapResult.VerdictRefused => "refused it",
        FlowTapResult.VerdictReflected => "reflected it out this device",
        FlowTapResult.VerdictNoRoute => "dropped it (no route)",
        _ => "never saw it",
    };

    /// <summary>Where the engine's node most likely came from — the tap records the node, not the walk, so this is inferred
    /// from the session's facts: the runtime preference, the default, a row naming it, else the anchor / first available.</summary>
    private static string ObservedSource(TraceObservation o, TraceSessionFacts facts, IReadOnlyList<TraceTableRow> table, IReadOnlyList<TraceGateway> gateways)
    {
        if (o.Verdict != FlowTapResult.VerdictPeer || o.NodeId is not { } node)
        {
            return o.Verdict == FlowTapResult.VerdictRefused ? "a block row or default, or a member's access rules" : "the engine's walk";
        }

        if (node == facts.PreferredGateway)
        {
            return "tail: preferred";
        }

        if (node == facts.Default)
        {
            return "tail: default";
        }

        if (table.FirstOrDefault(r => r.Enabled && r.NodeId == node) is { } row)
        {
            return $"row #{(row.Index + 1).ToString(CultureInfo.InvariantCulture)}'s gateway";
        }

        return gateways.Any(g => g.NodeId == node) ? "tail: anchor or first available" : "a mesh member";
    }

    // ---- hops ---------------------------------------------------------------------------------------------------------

    private static IReadOnlyList<TraceHop> BuildHops(RouteTraceTarget target, TraceSessionFacts facts, TraceDns dns, TracePrediction p,
        TraceObservation o, TraceProbe probe, TraceVerdict verdict, bool expectedRefusal, bool observationUnproven, bool mappingUnproven)
    {
        var hops = new List<TraceHop>
        {
            new("device", "this device", "pass", $"{facts.Transport} transport · dns {facts.DnsMode}"),
        };

        var dnsLabel = dns.Resolver switch
        {
            TraceDns.ResolverMeshDirectory => "mesh directory",
            TraceDns.ResolverForwarder => dns.AnsweredBy is { } by ? $"forwarder {by}" : "forwarder",
            TraceDns.ResolverOs => "OS resolver",
            _ => "IP literal",
        };
        var dnsDetail = dns.ProbedAddress is { } addr
            ? $"{target.Host} → {addr}" + (dns.Addresses.Count > 1 ? $" (first of {dns.Addresses.Count.ToString(CultureInfo.InvariantCulture)})" : "") + (dns.FromCache ? " · from cache" : "")
            : dns.Error ?? NoIpv4;
        hops.Add(new TraceHop("dns", dnsLabel, dns.ProbedAddress is null ? "fail" : "pass", dnsDetail));
        if (dns.ProbedAddress is null)
        {
            hops.Add(new TraceHop("destination", $"{target.Host}:{target.Port.ToString(CultureInfo.InvariantCulture)}", "skip", probe.Error));
            return hops;
        }

        var carved = p.Layer == TracePrediction.LayerKernelLocal;
        var layerOk = carved ? !o.SeenByEngine : o.SeenByEngine;
        var flow = o.SeenByEngine ? $"engine saw {o.PacketsOut.ToString(CultureInfo.InvariantCulture)} out / {o.PacketsIn.ToString(CultureInfo.InvariantCulture)} in" : "the engine never saw the flow";
        var layerLabel = p.Layer switch
        {
            TracePrediction.LayerKernelLocal => "kernel: out this device",
            TracePrediction.LayerMesh => "mesh",
            _ => "tunnel",
        };
        hops.Add(new TraceHop("layer", layerLabel, layerOk ? "pass" : "fail",
            carved ? (p.Steps.LastOrDefault(s => s.What == "kernel")?.Outcome ?? "carved out by the OS") + " · " + flow : flow));

        var mismatch = verdict.Problems.Any(x => x.StartsWith("predicted ", StringComparison.Ordinal) || x.StartsWith(LocalCarveMissing, StringComparison.Ordinal));
        var fellThrough = p.Steps.FirstOrDefault(s => s.RowIndex is not null && s.Outcome.StartsWith(SkippedOffline, StringComparison.Ordinal));
        // Spec #312: the rule/exit hops say WHY a matched domain row is not proof (observation not proven, or the trace's own
        // lookup created the mapping) instead of showing a clean pass the row cannot earn for ordinary traffic.
        var ruleStatus = observationUnproven || mappingUnproven || fellThrough is not null ? "warn" : "pass";
        string? ruleDetail = observationUnproven ? ObservationNotProven
            : fellThrough is { } f ? $"row #{(f.RowIndex!.Value + 1).ToString(CultureInfo.InvariantCulture)} {f.What} {f.Outcome}"
            : mappingUnproven ? MappingUnproven
            : null;
        if (p.Layer != TracePrediction.LayerMesh)
        {
            hops.Add(new TraceHop("rule", $"{PredictedSource(p)} → {PredictedWords(p)}", ruleStatus, ruleDetail)); // the rule hop is the prediction; a mismatch fails the layer/exit hop that diverged

            if (p.Action == RouteExplanation.ActionGateway)
            {
                var name = o.Verdict == FlowTapResult.VerdictPeer ? o.NodeName ?? o.NodeId : p.NodeName ?? p.NodeId;
                hops.Add(new TraceHop("exit", name ?? "?", mismatch ? "fail" : ruleStatus,
                    mismatch ? $"predicted {PredictedWords(p)}, engine {ObservedWords(o)}"
                    : observationUnproven ? $"{name} ({PredictedSource(p)}) — DNS observation is not proven"
                    : fellThrough is not null ? $"fallback {name} ({PredictedSource(p)}) — the row's gateway is offline"
                    : mappingUnproven ? $"{name} ({PredictedSource(p)}) — {MappingUnproven}"
                    : $"{name} ({PredictedSource(p)})"));
            }
            else if (p.Action == RouteExplanation.ActionLocal)
            {
                var localDetail = carved ? "direct, below the tunnel" : "reflected out this device";
                // a domain→local row decides through the same observation, so a warning detail names which gap applies
                var why = observationUnproven ? ObservationNotProven : mappingUnproven ? MappingUnproven : null;
                hops.Add(new TraceHop("exit", "this device", mismatch ? "fail" : why is not null ? "warn" : "pass",
                    why is null ? localDetail : $"{localDetail} — {why}"));
            }
            else if (p.Action == RouteExplanation.ActionNone)
            {
                hops.Add(new TraceHop("exit", "no exit node", "fail", "no gateway available — dropped"));
            }
        }

        var dest = $"{target.Host}:{target.Port.ToString(CultureInfo.InvariantCulture)}";
        if (probe.HttpStatus is { } status)
        {
            hops.Add(new TraceHop("destination", dest, "pass",
                $"HTTP {status.ToString(CultureInfo.InvariantCulture)}" + (probe.Location is { } loc ? $" → {RouteTraceReportBuilder.ElideUrl(loc)} (not followed)" : "")
                + $" in {probe.TotalMs.ToString(CultureInfo.InvariantCulture)} ms"));
        }
        else
        {
            hops.Add(new TraceHop("destination", dest, expectedRefusal ? "skip" : "fail",
                expectedRefusal ? $"refused by the block (expected) — {probe.Error}" : probe.Error));
        }

        return hops;
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static string? NameOf(string? nodeId, IReadOnlyList<TraceGateway> gateways) =>
        nodeId is null ? null : gateways.FirstOrDefault(g => g.NodeId == nodeId) is { Name.Length: > 0 } g ? g.Name : null;

    /// <summary>Every log line of the trace window plus warn/error lines of the last <see cref="LogLookback"/>, oldest first.</summary>
    private IReadOnlyList<LogEntry> CaptureLogs(DateTime startedUtc, DateTime endedUtc)
    {
        try
        {
            var since = endedUtc - LogLookback;
            return [.. _logs().Where(e => (e.TimestampUtc >= startedUtc && e.TimestampUtc <= endedUtc)
                || ((e.Level == LogLevel.Warn || e.Level == LogLevel.Error) && e.TimestampUtc >= since && e.TimestampUtc <= endedUtc))
                .OrderBy(e => e.TimestampUtc)];
        }
        catch
        {
            return []; // the log ring is best effort — a report without logs beats no report
        }
    }

    private static void Report(Action<string, string>? progress, string step, string status)
    {
        try { progress?.Invoke(step, status); }
        catch { /* a vanished listener never disturbs the trace */ }
    }
}
