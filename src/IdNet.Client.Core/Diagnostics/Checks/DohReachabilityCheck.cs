using System.Diagnostics;
using System.Net;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Core.Dns;
using IdNet.Client.Tunnel;

namespace IdNet.Client.Diagnostics.Checks;

/// <summary>DNS-layer probe for foreign-name egress (plan diagnostics-doctor-page check #4): in <c>dns-forwarding</c> mode the
/// machine's lookups ride the configured forwarder list — plan dns-forwarding #135 made it MIXED, so the doctor probes
/// every entry ON ITS OWN TRANSPORT: DoH presets/URLs get a plain GET through <see cref="DiagContext.ProbeHandler"/>,
/// plain IPv4[:port] entries a real UDP ping-query (any well-formed DNS answer counts) through
/// <see cref="DiagContext.PlainProbeHandler"/>. Both seams in production ride the very routing under diagnosis — and the
/// fan-out is concurrent WITHIN one run (#139), so a hanging provider can never eat the check budget before the others
/// are even dialled (the runner's single-flight invariant stands: probes still ride the connection they diagnose, one
/// run at a time).
/// Any HTTP response proves TLS+HTTP got through (a provider-side 4xx still means reachable); the verdict
/// PASSES when at least ONE provider answers — that is exactly the chain's own failover bar — and reaching it does NOT
/// wait for a straggler: once a Pass is reachable the outstanding probes are cancelled and the detail names EVERY entry's
/// outcome (answered / refused / timed out); NOTHING answering is the plan-table FM:
/// the provider blocked via the tunnel. Mode-gated like the engine itself: effective system DNS never touches DoH → Skip.
/// The one thing worth saying even without probing is degradation — dns-forwarding configured but the session running on system
/// DNS means the install failed at connect time, so it reports Warn from <see cref="DiagDnsEgress.DegradedToSystem"/>.</summary>
public sealed class DohReachabilityCheck : IDiagCheck
{
    public string Id => "doh-reachability";

    public DiagLayer Layer => DiagLayer.Dns;

    public string Title => "DNS forwarder reachable"; // id stays doh-reachability — doctor ids are a contract (#135 decision)

    public bool Gate => false; // foreign-name egress says nothing about peers/egress above it, and mesh DNS works without it

    /// <summary>Beat granted to stragglers to observe the verdict-time cancellation (#139) — the check never waits longer;
    /// slots still unresolved then simply compose as timed out.</summary>
    private static readonly TimeSpan SettleGrace = TimeSpan.FromMilliseconds(500);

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

        // Verdict slots, index == entry order: the label names the entry, detail is null until its probe settles. Every
        // probe task writes ONLY its own slot and never throws — joining the tasks publishes those writes. A probe that
        // ignores cancellation may write after the settle grace: a benign late write nobody reads, the runner's own
        // abandonment contract applied one level down.
        var labels = new string[entries.Count];
        var details = new string?[entries.Count];
        var answeredSlot = new bool[entries.Count];
        var firstAnswer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var probes = CancellationTokenSource.CreateLinkedTokenSource(ct); // cancelling it ends the stragglers at the verdict
        var token = probes.Token;
        var running = new List<Task>();

        for (var i = 0; i < entries.Count; i++)
        {
            var slot = i; // per-iteration capture: the shared for-loop variable is still Count by the time awaits resume
            var entry = entries[slot];
            var kind = DnsForwarderGrammar.TryParseEntry(entry, out var parsedKind, out var endpoint) ? parsedKind : (DnsEntryKind?)null;
            if (kind == DnsEntryKind.Plain)
            {
                labels[slot] = $"{endpoint!.Address}:{endpoint.Port}"; // the plain entry: dial it by number, a well-formed answer in any rcode is reachable
                running.Add(ProbeAsync(slot, async () =>
                {
                    var started = Stopwatch.GetTimestamp();
                    bool ok = ctx.PlainProbeHandler is { } probe
                        ? await probe(endpoint!, token).ConfigureAwait(false)
                        : await ProbePlainEntry(endpoint!, token).ConfigureAwait(false);
                    var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    return ok
                        ? (true, $"{labels[slot]} answered in {ms:F0} ms (udp)")
                        : (false, $"{labels[slot]}: no DNS answer");
                }));
                continue;
            }

            if (kind == DnsEntryKind.System)
            {
                // Plan system-dns #167: probe what the alias MEANS NOW — the machine's current servers, the same
                // platform detection connect-time expansion uses and the DNS page shows. One detected server answering
                // is the alias working (it expands to all of them at connect); none answering is a real failure.
                var detected = ctx.Platform is IClientPlatform platform ? platform.DetectSystemDns() : [];
                if (detected.Count == 0)
                {
                    labels[slot] = entry;
                    details[slot] = $"{entry}: this machine's system DNS could not be detected — nothing to probe for it";
                    continue;
                }

                // Spec #619 item 6: the detected entries carry their OWN port (the OpenWrt `system` expansion reads
                // the operator's dnsmasq upstreams — https-dns-proxy's 127.0.0.1#5053/#5054 pair included), so the
                // probe dials each endpoint on its own port exactly like the engine's expansion does, and the label
                // carries a port wherever the entry's is not the plain default.
                var servers = detected.Select(s => new IPEndPoint(IPAddress.Parse(s.Address), s.Port)).ToList();
                labels[slot] = $"system ({string.Join(", ", servers.Select(s => s.Port == DnsForwarderGrammar.DefaultPlainPort ? s.Address.ToString() : $"{s.Address}:{s.Port}"))})";
                running.Add(ProbeAsync(slot, async () =>
                {
                    var failures = new List<string>();
                    foreach (var server in servers)
                    {
                        var started = Stopwatch.GetTimestamp();
                        bool ok = ctx.PlainProbeHandler is { } probe
                            ? await probe(server, token).ConfigureAwait(false)
                            : await ProbePlainEntry(server, token).ConfigureAwait(false);
                        if (ok)
                        {
                            var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                            return (true, $"{server.Address}:{server.Port} answered in {ms:F0} ms (udp)");
                        }

                        failures.Add($"{server.Address}: no DNS answer");
                    }

                    return (false, string.Join("; ", failures));
                }));
                continue;
            }

            var url = kind is null ? null : DohProviders.Resolve(entry);
            if (url is null)
            {
                labels[slot] = entry;
                details[slot] = $"{entry}: not a usable forwarder entry — set it again"; // stored text the grammar no longer accepts
                continue;
            }

            labels[slot] = url;
            running.Add(ProbeAsync(slot, async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/dns-json"));
                var started = Stopwatch.GetTimestamp();
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                return (true, $"{labels[slot]} answered HTTP {(int)response.StatusCode} in {ms:F0} ms"); // any answer counts — 4xx still proves TLS+HTTP got through
            }));
        }

        // Fan-out (#139): every entry is dialled at once and the first answer is all the verdict bar needs. The runner's
        // budget arrives as ct — when it trips, the probes observe it and their slots stay unresolved, composing as
        // timeouts below instead of the runner's generic "timed out" masking who answered and who hung.
        var allSettled = Task.WhenAll(running);
        _ = await Task.WhenAny(firstAnswer.Task, allSettled).ConfigureAwait(false);
        probes.Cancel(); // a Pass is reachable or nothing will answer: end the stragglers, leak no probe task past the check
        await Task.WhenAny(allSettled, Task.Delay(SettleGrace)).ConfigureAwait(false); // a beat to observe it — never longer

        async Task ProbeAsync(int slot, Func<Task<(bool Ok, string Detail)>> dial)
        {
            try
            {
                var (ok, detail) = await dial().ConfigureAwait(false);
                answeredSlot[slot] = ok;
                details[slot] = detail;
                if (ok)
                {
                    firstAnswer.TrySetResult();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled — by the verdict-time cancellation or the check budget; the slot stays unresolved → "timed out"
            }
            catch (Exception e)
            {
                details[slot] = $"{labels[slot]}: {e.Message}";
            }
        }

        var answered = new List<string>();
        var failed = new List<string>();
        for (var i = 0; i < entries.Count; i++)
        {
            var detail = details[i];
            if (detail is null)
            {
                failed.Add($"{labels[i]}: timed out");
            }
            else if (answeredSlot[i])
            {
                answered.Add(detail);
            }
            else
            {
                failed.Add(detail);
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
