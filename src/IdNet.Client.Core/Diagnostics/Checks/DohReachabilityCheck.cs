using System.Diagnostics;
using IdNet.Client.Storage;
using IdNet.Core.Dns;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DNS-layer probe for foreign-name egress (plan diagnostics-doctor-page check #4): in <c>direct-doh</c> mode the
/// machine's lookups ride an HTTPS connection to a pinned provider, so the doctor probes exactly that path — a plain GET of
/// <see cref="DohProviders.Resolve(string)"/> over the configured preset (falling back to <see cref="DohProviders.DefaultUrl"/>)
/// through <see cref="DiagContext.ProbeHandler"/>, which in production rides the very routing under diagnosis. Any HTTP
/// response proves TLS+HTTP got through (a provider-side 4xx still means reachable); nothing answering is the plan-table FM:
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
                ? new DiagDnsEgress(routing.DnsMode.ToWire(), routing.DnsMode.ToWire(), routing.DohProvider) // no live session to compare against — configured reads as effective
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

        var url = DohProviders.Resolve(egress.DohProvider) ?? DohProviders.DefaultUrl;
        using var http = ctx.ProbeHandler is { } handler ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/dns-json"));
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return Result(DiagStatus.Pass, $"{url} answered HTTP {(int)response.StatusCode} in {ms:F0} ms", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the runner attributes its own timeouts/cancellations — do not mask them as a verdict
        }
        catch (Exception e)
        {
            return Result(DiagStatus.Fail, $"DoH probe of {url} failed: {e.Message}",
                "the provider is unreachable through the current connection — a firewall or the tunnel path itself blocking HTTPS to it? Mesh DNS still works without DoH; foreign names fall back per mode");
        }
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
