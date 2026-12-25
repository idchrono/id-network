using System.Net;
using System.Text;
using System.Text.Json;
using IdNet.Client.App;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Trace;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core;
using IdNet.Core.Dns;

namespace IdNet.Client.Web.Api;

/// <summary>The diagnostics ("doctor") area (plan diagnostics-doctor-page step 3): runs the assembled layer suite inside the RUNNING
/// instance and hands back the full report. POST /api/diag/run builds a <see cref="DiagContext"/> projected from the live app, starts it
/// on the app's single-flight <see cref="DesktopApp.Diagnostics"/> runner and awaits completion — synchronously bounded by the runner's
/// global cap (~20 s), so no separate deadline is needed here; a second concurrent run gets 409 with the canonical tiny { error } body
/// while the first keeps going untouched. GET /api/diag/last answers the most recent completed report or { "never": true }. Progress
/// travels over the existing SSE channel: every terminal check status fires <c>app.ReportDiagProgress</c>, which EventStreams bridges as
/// a "diag-progress" frame ({ runId, checkId, status } — the run id is the report's, so the SPA can drop the late frames of a run whose
/// report it already rendered, issue #459) — best-effort, a vanished listener never disturbs the run. Auth is inherited from the
/// host adapter like every other registry route; Android dispatches the same entries through its in-process table.</summary>
internal static class DiagApi
{
    /// <summary>This area's routes in their original registration order (run first, then last).</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // POST /api/diag/run — one full layer-ordered walk of the live connection; 200 carries the complete DiagRunReport JSON
        // ({ runId, startedUtc, durationMs, layers: [...] }), 409 means another run owns the single flight right now.
        new("POST", "/api/diag/run", (_, app) => RunAsync(app.Diagnostics, () => BuildContext(app), app.ReportDiagProgress)),

        // GET /api/diag/last — the cached report of the most recent completed run, or {"never": true} before the first one finishes.
        new("GET", "/api/diag/last", (_, app) => Task.FromResult(
            app.Diagnostics.LastReport is { } report ? ApiResponse.Ok(report) : ApiResponse.Ok(new { never = true }))),

        // GET /api/diag/report — the one-file AI-ready diagnostic report (plan #171): a single Markdown attachment
        // (idnet-diag-<utcstamp>.md) a user can hand to any agent without the app. Rendered fresh per call from live
        // state/stats/doctor/platform-probes/log-ring — no run required, the doctor section just says "no run yet" then.
        new("GET", "/api/diag/report", (_, app) => Task.FromResult(BuildReport(app))),

        // POST /api/diag/trace — spec #300 route trace: {url} → 200 the RouteTrace JSON; 400 an unusable URL (not http(s),
        // user:pass@, IPv6 literal, unparsable body); 409 refused (not connected, exit-node session, a trace already running,
        // a host without the desktop diagnostics seam). Progress rides SSE "trace-progress" frames ({ step, status }).
        new("POST", "/api/diag/trace", (req, app) => TraceAsync(req, app.RouteTracer, app.ReportTraceProgress)) { ConsumesJson = true },

        // GET /api/diag/trace/report — the last trace as one Markdown attachment (idnet-trace-<stamp>.md); 404 before any trace.
        new("GET", "/api/diag/trace/report", (_, app) => Task.FromResult(
            app.RouteTracer.Last is { } t
                ? ApiResponse.Attachment(RouteTraceReportBuilder.FileName(t.StartedUtc), "text/markdown; charset=utf-8",
                    RouteTraceReportBuilder.Build(RouteTraceReportInput.From(app, t)))
                : ApiResponse.Err("no trace yet", ApiStatus.NotFound))),

        // POST /api/diag/reset-network — spec #337: the manual network-settings reset (the CLI cleanup-routing remedy, one
        // shared NetworkReset.Run sequence). 200 { ok, leftovers, detail } carries the verified verdict (ok:false + leftovers:true
        // names the administrator-rights remedy); 409 { error } is a refusal — the tunnel is up or a connect desire stands, or
        // this host cannot reset at all (its NetworkResetUnavailableReason verbatim, e.g. Android).
        new("POST", "/api/diag/reset-network", (_, app) => Task.FromResult(ResetNetwork(app))),
    ];

    private sealed record TraceRequestDto(string? Url);

    /// <summary>Spec #337: the reset action split out for tests — a refusal maps to 409 with its sentence, a run to 200 with
    /// the verified verdict ({ ok, leftovers, detail }). The app refuses the unsafe states itself (see
    /// <see cref="DesktopApp.ResetNetworkSettings"/>), so this is only the wire mapping.</summary>
    internal static ApiResponse ResetNetwork(DesktopApp app)
    {
        var (result, refused) = app.ResetNetworkSettings();
        return refused is not null
            ? ApiResponse.Err(refused, ApiStatus.Conflict)
            : ApiResponse.Ok(new { ok = result!.Ok, leftovers = result.Leftovers, detail = result.Detail });
    }

    /// <summary>The trace pipeline split out for tests: parse → run on the single-flight tracer → 200 / 400 / 409.</summary>
    internal static async Task<ApiResponse> TraceAsync(ApiRequest req, RouteTracer tracer, Action<string, string>? progress)
    {
        string? url;
        try
        {
            url = req.Bind<TraceRequestDto>()?.Url;
        }
        catch (JsonException)
        {
            url = null; // garbage or empty body: the same "enter an http(s) URL" answer as a missing url
        }

        if (!RouteTraceTarget.TryParse(url, out var target, out var error))
        {
            return ApiResponse.Err(error, ApiStatus.BadRequest);
        }

        var outcome = await tracer.RunAsync(target, progress);
        return outcome.Trace is { } trace
            ? ApiResponse.Ok(trace)
            : ApiResponse.Err(outcome.Refused ?? "the trace did not run", ApiStatus.Conflict);
    }

    /// <summary>Projects the whole live app into the report builder's typed input and streams the rendered document. The
    /// platform probes run per call (same read-only captures the doctor itself makes); a throwing probe stays null and the
    /// section honestly says "not probeable" — a diagnostic report must never be un-downloadable because one capture
    /// failed. Secret invariant lives in <see cref="DiagReportInput"/>: only whitelisted typed fields exist to render.</summary>
    internal static ApiResponse BuildReport(DesktopApp app)
    {
        var now = DateTime.UtcNow;
        var engine = app.Engine;
        var stats = app.Stats.Snapshot();
        var guard = app.LeakGuardIntent();
        DnsRedirectObserved? redirect = null;
        string? guardDetail = null;
        if (engine.Platform is IClientDiagnostics probes)
        {
            try
            {
                redirect = probes.DnsRedirectProbe(stats.Dns?.BindAddress ?? "127.0.0.1", engine.LocalResolverPort ?? Engine.LocalDnsPort);
            }
            catch
            {
                // unknown — the platform section will say so
            }

            try
            {
                guardDetail = probes.LeakGuardProbe(guard?.Expected)?.Detail;
            }
            catch
            {
                // unknown, as above
            }
        }

        var body = Encoding.UTF8.GetBytes(DiagReportBuilder.Build(new DiagReportInput(
            AppVersion.Current,
            System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            engine.ProfileLabel,
            app.ActiveProfile?.Host,
            engine.State.ToString().ToLowerInvariant(),
            engine.Status,
            engine.OverlayIp?.ToString(),
            engine.Subnet,
            engine.NodeIdHex.Length > 0 ? engine.NodeIdHex : null,
            guard?.Armed ?? false,
            engine.ExitNode,
            engine.ActiveTransport,
            app.Routing.DnsMode.ToWire(),
            [.. app.Routing.DnsProviders],
            stats,
            app.Diagnostics.LastReport,
            redirect,
            guardDetail,
            AppLog.Entries(),
            now)));
        return ApiResponse.Stream(
            (stream, ct) => stream.WriteAsync(body, ct).AsTask(),
            "text/markdown; charset=utf-8", ApiStatus.Ok,
            $"attachment; filename=\"{DiagReportBuilder.FileName(now)}\"");
    }

    /// <summary>The run pipeline split out for tests: single-flight start → await to completion → report body; a rejected concurrent
    /// start maps to HTTP 409 exactly as the plan pins. Exceptions from the runner itself (engine bugs only — checks never fault it,
    /// their failures become Fail results) propagate so the host answers 500 rather than masking a broken suite.</summary>
    internal static async Task<ApiResponse> RunAsync(DiagRunner runner, Func<DiagContext> buildContext, Action<DiagProgress>? onProgress)
    {
        var task = runner.TryStart(buildContext(), onProgress);
        if (task is null)
        {
            return ApiResponse.Err("a diagnostics run is already in progress", ApiStatus.Conflict);
        }

        return ApiResponse.Ok(await task);
    }

    /// <summary>Projects the live app into the check-facing context (plan step 1's provider seams): every slot reads the engine/stores
    /// lazily at probe time, and slots without a live session answer null or an empty projection so the owning check Skips instead of
    /// guessing. No ProbeHandler override: locally originated HTTPS probes ride whatever routing exists — that IS the path under
    /// diagnosis. TcpProbe stays null too → the real dual-mode socket connect inside ServerTcpCheck.</summary>
    internal static DiagContext BuildContext(DesktopApp app)
    {
        var engine = app.Engine;
        return new DiagContext
        {
            StateSnapshotProvider = () => app.GetState(),
            StatsSnapshotProvider = () => app.Stats.Snapshot(),
            Settings = app.Routing,
            // the platform adapter behind IClientDiagnostics probes (plan leak-guard-desktop made this slot load-bearing for
            // the leak-guard check; NoClientPlatform implements no diagnostics seam, so non-desktop hosts keep Skipping)
            Platform = app.Engine.Platform,
            ServerEndpoint = ResolveServerEndpoint(app),
            ControlStatusProvider = () =>
            {
                // The engine only holds Connected while the sealed control link lives AND the directory accepted the registration
                // (Engine sets Connected after register + routing apply); any link death flips it to Connecting/Idle. The last heartbeat
                // pong is the freshest proof of inbound control frames we keep.
                var connected = engine.State == TunnelState.Connected;
                var rtt = engine.ControlRtt;
                return new DiagControlStatus(
                    Connected: connected,
                    StatusText: engine.Status,
                    ControlLinkUp: connected,
                    LastControlRxUtc: rtt?.AtUtc,
                    RegistrationAcknowledged: connected,
                    FullTunnelActive: connected,
                    ControlRttMs: rtt?.LastMs,
                    GatewayClaimed: engine.ExitNode,           // plan #213: the doctor's gateway-approval check reads claim + verdict
                    GatewayApproved: engine.GatewayApproved);
            },
            MeshDirectoryProvider = () =>
            {
                if (engine.RegisteredName is not { Length: > 0 } name || engine.NetworkId is not { Length: > 0 } net)
                {
                    return null; // idle — no registered identity, nothing to resolve
                }

                var label = DnsServer.NormalizeName(name);
                if (label.Length == 0)
                {
                    return null;
                }

                return new DiagMeshDirectory(
                    $"{label}.{net.ToLowerInvariant()}.idnet",
                    engine.OverlayIp?.ToString(),
                    [.. engine.Peers.Select(p => new DiagMeshPeer(p.DnsName ?? "", p.OverlayIp, p.Online))]);
            },
            MeshResolverEndpointProvider = () => engine.LocalResolverPort is { } port ? new IPEndPoint(IPAddress.Loopback, port) : null,
            DnsEgressProvider = () =>
            {
                // Configured reads routing.json; effective reads the LIVE session's resolver state — they differ exactly when a
                // dns-forwarding install degraded to system at connect (the signature doh-reachability warns about). No live resolver →
                // nothing could have degraded, configured stands as effective.
                var configured = app.Routing.DnsMode.ToWire();
                return new DiagDnsEgress(configured, engine.DnsStatus?.DnsMode ?? configured, [.. app.Routing.DnsProviders]);
            },
            PeerPathsProvider = () => [.. engine.Peers.Select(p => new DiagPeerPath(p.NodeIdHex, p.Name, p.Online, p.LastSeenUtc, p.SameSubnet, p.DirectActive))],
            GatewayProvider = () =>
            {
                var active = engine.ActiveGatewayNodeId; // null while idle; the "local" sentinel when this machine is its own exit
                var name = active is { Length: > 0 }
                    ? engine.AvailableGateways.FirstOrDefault(g => g.NodeIdHex == active)?.Name
                    : null;
                return new DiagGatewaySelection(active, name);
            },
            // plan leak-guard-desktop: the lifecycle truth + the exact policy last handed to the platform (drift = stale);
            // null on guard-less hosts (Android, the CI fake) so the check Skips instead of guessing. Probe EXEMPTNESS note:
            // the suite's own probes deliberately ride the DEFAULT handler/TcpProbe paths — locally originated traffic of
            // THIS process is what the guard exempts by socket mark (Linux) / program (Windows) / pinned addresses (macOS),
            // so a standing guard cannot blind the doctor; there is nothing to override.
            LeakGuardProvider = () => app.LeakGuardIntent(),
            // plan internet-filter #161: the configured block (routing.json, read fresh), whether a rule-applying session runs
            // (connected full tunnel — exit-node sessions forward and never apply it), the live domain-inert reason the engine
            // already computed, and the cumulative refusal counter. The filter exists on every platform (Android CIDR-only),
            // so unlike the guard seam this one is never null on a wired desktop.
            BlockRulesProvider = () =>
            {
                // Plan one-routing-table #283: the doctor's refusal section reads the table's block rows (domain-kind
                // blocks want observation like the old domain list did, every other block row is an immediate one).
                var blocks = app.Routing.Rules.Where(r => r.IsEnabled && r.Action == "block").ToList();
                return new DiagBlockRulesState(
                    Applying: engine.State == TunnelState.Connected && !engine.ExitNode,
                    blocks.Count,
                    blocks.Count(r => r.Kind == "domain"),
                    engine.DnsStatus?.ObservationInertReason,
                    app.Stats.Snapshot().Session?.Drops.RefusedFilter ?? 0);
            },
            // plan exit-node-role honesty #181: the INTENT is the process role (the same truth /api/state.exitNode reports —
            // idle included, an exit process that has not dialed yet still promises NAT); the REALITY is the platform probe
            // the check pulls off the Platform slot below.
            ExitNatProvider = () => new DiagExitNatIntent(app.ExitNode),
        };
    }

    /// <summary>The profile's server control endpoint for the Server-layer gate. Scheme http on purpose: the control channel is raw
    /// TCP with its own sealed framing (no TLS layer to handshake), so the probe must plain-connect rather than expect a TLS listener.</summary>
    private static Uri? ResolveServerEndpoint(DesktopApp app)
    {
        if (app.ActiveProfile is not { } profile || string.IsNullOrWhiteSpace(profile.Host))
        {
            return null;
        }

        return new UriBuilder(Uri.UriSchemeHttp, profile.Host.Trim(), profile.TcpPort).Uri;
    }
}
