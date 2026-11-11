using System.Diagnostics;
using IdNet.Client.Storage;
using IdNet.Core.Dns;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DNS-layer probe for foreign-name egress (plan diagnostics-doctor-page check #4): in <c>dns-forwarding</c> mode the
/// machine's lookups ride the configured forwarder list — plan dns-forwarding #135 made it MIXED, so the doctor probes
/// each entry ON ITS OWN TRANSPORT: DoH presets/URLs get a plain GET through <see cref="DiagContext.ProbeHandler"/>,
/// plain IPv4[:port] entries a real UDP ping-query (any well-formed DNS answer counts) through
/// <see cref="DiagContext.PlainProbeHandler"/>. Both seams in production ride the very routing under diagnosis.
/// Any HTTP response proves TLS+HTTP got through (a provider-side 4xx still means reachable); the verdict
/// PASSES when at least ONE provider answers — that is exactly the chain's own failover bar — and names every provider
/// that failed; NOTHING answering is the plan-table FM:
/// the provider blocked via the tunnel. Mode-gated like the engine itself: effective system DNS never touches DoH → Skip.
/// The one thing worth saying even without probing is degradation — dns-forwarding configured but the session running on system
/// DNS means the install failed at connect time, so it reports Warn from <see cref="DiagDnsEgress.DegradedToSystem"/>.</summary>
public sealed class DohReachabilityCheck : IDiagCheck
{
    public string Id => "doh-reachability";

    public DiagLayer Layer => DiagLayer.Dns;

    public string Title => "DNS forwarder reachable"; // id stays doh-reachability — doctor ids are a contract (#135 decision)

    public bool Gate => false; // foreign-name egress says nothing about peers/egress above it, and mesh DNS works without it

    public async Task<DiagCheckResult> RunAsync(DiagContext ctx, CancellationToken ct)
    {
        var egress = ctx.DnsEgressProvider?.Invoke()
            ?? (ctx.Settings as RoutingSettings is { } routing
                ? new DiagDnsEgress(routing.DnsMode.ToWire(), routing.DnsMode.ToWire(), [.. routing.DnsProviders]) // no live session to compare against — configured reads as effective
                : null);
        if (egress is null)
        {
            return Result(DiagStatus.Skip, "DNS egress mode unknown", null);
        }

        if (egress.DegradedToSystem)
        {
            return Result(DiagStatus.Warn, "dns-forwarding configured but the session runs system DNS — the forwarder install degraded at connect",
                "the resolver bind or the provider pin/redirection failed when the session started (the engine logged why) — check /api/logs for a dns degrade line around the connect time");
        }

        if (egress.EffectiveMode != ClientDnsModes.DnsForwarding)
        {
            return Result(DiagStatus.Skip, "system DNS mode — foreign-name lookups never touch DoH", null);
        }

        var entries = (egress.DnsProviders is { Count: > 0 } list ? list : [DohProviders.DefaultPreset]).Distinct().ToList();
        using var http = ctx.ProbeHandler is { } handler ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        var answered = new List<string>();
        var failed = new List<string>();
        foreach (var entry in entries)
        {
            var kind = DnsForwarderGrammar.TryParseEntry(entry, out var parsedKind, out var endpoint) ? parsedKind : (DnsEntryKind?)null;
            string label;
            if (kind == DnsEntryKind.Plain)
            {
                label = $"{endpoint!.Address}:{endpoint.Port}"; // the plain entry: dial it by number, a well-formed answer in any rcode is reachable
                var started = Stopwatch.GetTimestamp();
                try
                {
                    bool ok = ctx.PlainProbeHandler is { } probe
                        ? await probe(endpoint!, ct).ConfigureAwait(false)
                        : await ProbePlainEntry(endpoint!, ct).ConfigureAwait(false);
                    var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (ok)
                    {
                        answered.Add($"{label} answered in {ms:F0} ms (udp)");
                    }
                    else
                    {
                        failed.Add($"{label}: no DNS answer");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // the runner attributes its own timeouts/cancellations — do not mask them as a verdict
                }
                catch (Exception e)
                {
                    failed.Add($"{label}: {e.Message}");
                }

                continue;
            }

            var url = kind is null ? null : DohProviders.Resolve(entry);
            if (url is null)
            {
                failed.Add($"{entry}: not a usable forwarder entry — set it again"); // stored text the grammar no longer accepts
                continue;
            }

            label = url;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/dns-json"));
            var startedHttp = Stopwatch.GetTimestamp();
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                var ms = Stopwatch.GetElapsedTime(startedHttp).TotalMilliseconds;
                answered.Add($"{label} answered HTTP {(int)response.StatusCode} in {ms:F0} ms");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                failed.Add($"{label}: {e.Message}");
            }
        }

        // ≥1 answering IS the chain working (failover covers the rest) — Pass names the failures so they can be fixed
        // before they matter; nothing answering is the FM (the whole egress path is dead for foreign-name DNS).
        if (answered.Count > 0)
        {
            return failed.Count == 0
                ? Result(DiagStatus.Pass, answered[0], null)
                : Result(DiagStatus.Pass, $"{answered[0]} — but {failed.Count} of {entries.Count} configured forwarders failed: {string.Join("; ", failed)}",
                    "failover still works, but a dead forwarder in the chain eats the failover delay of every query until it recovers — check it before the survivors go the same way");
        }

        return Result(DiagStatus.Fail, $"no configured DNS forwarder answered: {string.Join("; ", failed)}",
            "the forwarders are unreachable through the current connection — a firewall or the tunnel path itself blocking HTTPS (DoH) or UDP/TCP DNS (plain entries) to them? Mesh DNS still works without them; foreign names fall back per mode");
    }

    /// <summary>The production plain probe: one A-query for a throwaway name on the entry's own UDP port — a well-formed
    /// DNS response in ANY rcode means the forwarder is reachable (an authoritative NXDOMAIN is a working server).</summary>
    private static async Task<bool> ProbePlainEntry(System.Net.IPEndPoint endpoint, CancellationToken ct)
    {
        using var client = new PlainDnsClient(endpoint, TimeSpan.FromSeconds(3), retries: 0, useSocketMark: false, diag: null);
        var query = DnsWire.BuildQuery((ushort)Random.Shared.Next(1, ushort.MaxValue), "idnet-doctor-probe.invalid", DnsWire.TypeA);
        return await client.ResolveAsync(query, ct).ConfigureAwait(false) is not null;
    }

    private DiagCheckResult Result(DiagStatus status, string detail, string? hint)
        => new(Id, Layer, Title, status, detail, hint, 0); // the runner stamps DurationMs, not the checks
}
