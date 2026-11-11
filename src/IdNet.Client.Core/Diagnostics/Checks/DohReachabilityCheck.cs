using System.Diagnostics;
using IdNet.Client.Storage;
using IdNet.Core.Dns;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DNS-layer probe for foreign-name egress (plan diagnostics-doctor-page check #4): in <c>direct-doh</c> mode the
/// machine's lookups ride an HTTPS connection to the pinned providers, so the doctor probes exactly that path — a plain
/// GET of EVERY configured provider URL (plan dns-doh-failover-cache: the whole ordered chain; never-configured = the
/// default preset) through <see cref="DiagContext.ProbeHandler"/>, which in production rides the very routing under
/// diagnosis. Any HTTP response proves TLS+HTTP got through (a provider-side 4xx still means reachable); the verdict
/// PASSES when at least ONE provider answers — that is exactly the chain's own failover bar — and names every provider
/// that failed; NOTHING answering is the plan-table FM:
/// the provider blocked via the tunnel. Mode-gated like the engine itself: effective system DNS never touches DoH → Skip.
/// The one thing worth saying even without probing is degradation — direct-doh configured but the session running on system
/// DNS means the install failed at connect time, so it reports Warn from <see cref="DiagDnsEgress.DegradedToSystem"/>.</summary>
public sealed class DohReachabilityCheck : IDiagCheck
{
    public string Id => "doh-reachability";

    public DiagLayer Layer => DiagLayer.Dns;

    public string Title => "DoH provider reachable";

    public bool Gate => false; // foreign-name egress says nothing about peers/egress above it, and mesh DNS works without it

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var egress = ctx.DnsEgressProvider?.Invoke()
            ?? (ctx.Settings as RoutingSettings is { } routing
                ? new DiagDnsEgress(routing.DnsMode.ToWire(), routing.DnsMode.ToWire(), [.. routing.DohProviders]) // no live session to compare against — configured reads as effective
                : null);
        if (egress is null)
        {
            return Result(DiagStatus.Skip, "DNS egress mode unknown", null);
        }

        if (egress.DegradedToSystem)
        {
            return Result(DiagStatus.Warn, "direct-doh configured but the session runs system DNS — DoH install degraded at connect",
                "the resolver bind or the provider pin/redirection failed when the session started (the engine logged why) — check /api/logs for a dns degrade line around the connect time");
        }

        if (egress.EffectiveMode != ClientDnsModes.DirectDoh)
        {
            return Result(DiagStatus.Skip, "system DNS mode — foreign-name lookups never touch DoH", null);
        }

        var chain = (egress.DohProviders is { Count: > 0 } list ? list : [DohProviders.DefaultPreset])
            .Select(DohProviders.Resolve).Where(u => u is not null).Distinct().ToList();
        using var http = ctx.ProbeHandler is { } handler ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        var answered = new List<string>();
        var failed = new List<string>();
        foreach (var url in chain)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/dns-json"));
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                answered.Add($"{url} answered HTTP {(int)response.StatusCode} in {ms:F0} ms");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // the runner attributes its own timeouts/cancellations — do not mask them as a verdict
            }
            catch (Exception e)
            {
                failed.Add($"{url}: {e.Message}");
            }
        }

        // ≥1 answering IS the chain working (failover covers the rest) — Pass names the failures so they can be fixed
        // before they matter; nothing answering is the FM (the whole egress path is dead for foreign-name DNS).
        if (answered.Count > 0)
        {
            return failed.Count == 0
                ? Result(DiagStatus.Pass, answered[0], null)
                : Result(DiagStatus.Pass, $"{answered[0]} — but {failed.Count} of {chain.Count} configured providers failed: {string.Join("; ", failed)}",
                    "failover still works, but a dead provider in the chain eats the failover delay of every query until it recovers — check it before the survivors go the same way");
        }

        return Result(DiagStatus.Fail, $"no configured DoH provider answered: {string.Join("; ", failed)}",
            "the providers are unreachable through the current connection — a firewall or the tunnel path itself blocking HTTPS to them? Mesh DNS still works without DoH; foreign names fall back per mode");
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
