using System.Net;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>The shared forwarder (plan dns-doh-failover-cache task 02): single-flight join, ordered sequential
/// failover, per-provider cooldown breaker with half-open probe and doubling backoff, aggregated error only after
/// the whole list is exhausted. Providers are fake <see cref="HttpMessageHandler"/>s wired through the
/// <c>clientFactory</c> seam; time runs on an injected clock — no test waits for a real cooldown.</summary>
public class DnsForwarderTests
{
    private sealed class FakeProvider : HttpMessageHandler
    {
        public readonly record struct Question(ushort Id, string Name, ushort Qtype, bool Rd);

        public volatile Func<Question, CancellationToken, Task<HttpResponseMessage>>? Act;
        public int Requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            if (!DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out var rd))
            {
                throw new InvalidOperationException("FakeProvider got a garbage query");
            }

            return await (Act?.Invoke(new Question(id, name, qtype, rd), ct)
                ?? Task.FromException<HttpResponseMessage>(new InvalidOperationException("FakeProvider has no Act")));
        }

        public static HttpResponseMessage Ok(string ip, Question q, int ttl = 60) => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(DnsWire.BuildResponse(q.Id, q.Name, q.Qtype, DnsWire.RcodeNoError, q.Rd, ttl, IPAddress.Parse(ip))),
        };
    }

    private static void Answer(FakeProvider p, string ip) => p.Act = (q, _) => Task.FromResult(FakeProvider.Ok(ip, q));

    private static void Dead(FakeProvider p, string message = "provider down") =>
        p.Act = (_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException(message));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Breaker_Open_Words_One_Log_Line_And_Skipping_Adds_Nothing()
    {
        var clock = new FakeClock();
        var lines = new List<string>();
        var (fwd, providers) = Make(2, clock, d => { lock (lines) { lines.Add(d); } });
        Dead(providers[0]);
        Answer(providers[1], "192.0.2.1");
        Assert.NotNull(await fwd.ForwardAsync(Query(1, "d1.test"))); // failure 1 — breaker still closed, no line
        Assert.NotNull(await fwd.ForwardAsync(Query(2, "d2.test"))); // failure 2 — breaker opens: one cooling-down line
        lock (lines) { Assert.Equal(1, lines.Count(l => l.Contains("p0.test") && l.Contains("cooling down"))); }

        Assert.NotNull(await fwd.ForwardAsync(Query(3, "d3.test"))); // breaker open: the provider is SKIPPED, never dialed
        Assert.NotNull(await fwd.ForwardAsync(Query(4, "d4.test"))); // ...and skipping writes no new line
        lock (lines) { Assert.Equal(1, lines.Count(l => l.Contains("p0.test") && l.Contains("cooling down"))); }
        Assert.Equal(2, providers[0].Requests); // dialed exactly the two failures that opened the breaker

        // The recovered probe closes the breaker with its own single line.
        clock.Advance(TimeSpan.FromSeconds(31));
        Answer(providers[0], "192.0.2.2");
        Assert.NotNull(await fwd.ForwardAsync(Query(5, "d5.test")));
        lock (lines) { Assert.Equal(1, lines.Count(l => l.Contains("p0.test") && l.Contains("recovered"))); }
    }

    private sealed class FakeClock
    {
        public DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        public DateTime Get() => Now;
        public void Advance(TimeSpan by) => Now += by;
    }

    // Issue #628: dohTimeout/queryDeadline let a test decouple the per-attempt and whole-walk deadlines when it holds a
    // provider walk open across a test-controlled gate (the single-flight family). The defaults (120 ms / 5 s) stay for
    // the tests that PIN those deadlines — the per-attempt-timeout and aggregate-error tests below rely on them firing.
    // Under a full-suite storm the test's gate-release continuation can be pool-starved past the 120 ms per-attempt cap,
    // DohClient cuts the walk and the gated query answers null; the same hazard MakeMixed documents for its queryDeadline
    // (it decouples to a minute). Those tests opt into a generous bound instead — their subject is unchanged.
    private static (DnsForwarder Fwd, FakeProvider[] Providers) Make(int providers, FakeClock clock, Action<string>? diag = null, int? lruCapacity = null, TimeSpan? dohTimeout = null, TimeSpan? queryDeadline = null)
    {
        var fakes = Enumerable.Range(0, providers).Select(_ => new FakeProvider()).ToArray();
        var urls = Enumerable.Range(0, providers).Select(i => $"https://p{i}.test/dns-query").ToList();
        var byUrl = urls.Zip(fakes).ToDictionary(x => x.First, x => x.Second);
        var fwd = new DnsForwarder(
            urls.Select(u => new DnsForwarder.Provider(u)).ToList(), diag,
            (p, d) => new DohClient(p.Entry, dohTimeout ?? TimeSpan.FromMilliseconds(120), retries: 0, useSocketMark: false, d, handler: byUrl[p.Entry]),
            clock.Get, lruCapacity: lruCapacity, queryDeadline: queryDeadline);
        return (fwd, fakes);
    }

    // ---- mixed plain + DoH lists (plan dns-forwarding #135) ------------------------------------------------

    // plainTimeout decouples the plain slot's per-attempt window when the test's subject is not that window (#702):
    // the 250 ms default stays for the tests that let the timeout fire as their subject; a test whose upstream must
    // ANSWER inside the window under load passes a budget wider than the storm's delivery-latency class instead —
    // a window narrower than that class cuts a real answer in flight and the walk fails over on a budget artifact.
    private static (DnsForwarder Fwd, FakeProvider Doh) MakeMixed(FakePlainDnsServer server, FakeClock clock, int plainRetries = 0, TimeSpan? plainTimeout = null)
    {
        var doh = new FakeProvider();
        var fwd = new DnsForwarder(
            [new DnsForwarder.Provider($"127.0.0.1:{server.Port}", null, new IPEndPoint(IPAddress.Loopback, server.Port)),
             new DnsForwarder.Provider("https://doh.test/dns-query")],
            null,
            (p, d) => p.Endpoint is { } ep
                ? new PlainDnsClient(ep, plainTimeout ?? TimeSpan.FromMilliseconds(250), retries: plainRetries, useSocketMark: false, d)
                : new DohClient(p.Entry, TimeSpan.FromMilliseconds(120), retries: 0, useSocketMark: false, d, handler: doh),
            clock.Get,
            // The subjects are the breaker/failover semantics, NOT the production total deadline — that is pinned by
            // the dedicated deadline tests, which build their own forwarder with an explicit deadline. Under runner
            // contention a silent plain-slot walk can stretch past the default 5 s cap, and the deadline then cuts
            // the walk before the DoH slot answers; decoupling keeps these tests about their subject.
            queryDeadline: TimeSpan.FromMinutes(1));
        return (fwd, doh);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mixed_list_plain_slot_answers_first_the_DoH_slot_stays_idle()
    {
        using var server = new FakePlainDnsServer();
        server.UdpAct = (_, _) => DnsWire.BuildResponse(1, "example.com", DnsWire.TypeA, DnsWire.RcodeNoError, true, 60, IPAddress.Parse("192.0.2.41"));
        var clock = new FakeClock();
        // Issue #718: the storm-stalled-continuation class's per-attempt-window shape, the same one #702 hardened the
        // half-open probe against — the old 250 ms window was narrower than the storm's delivery-latency class, so
        // under a loaded runner the plain answer (192.0.2.41) could be cut mid-exchange, the walk fell through to DoH,
        // and 192.0.2.99 won the assertion. The window is not this test's subject — the plain slot's PRIORITY is — so
        // the stall-class-scaled window keeps the subject intact (the assertions below still demand the plain answer
        // win and DoH stay idle) while delivery can no longer be cut under load.
        var (fwd, doh) = MakeMixed(server, clock, plainTimeout: TimingBudget.StallClass + TimingBudget.LoadFloor);
        using (fwd)
        {
            Answer(doh, "192.0.2.99"); // would answer too — must not be dialed
            var answer = await fwd.ForwardAsync(Query(1));
            Assert.True(DnsWire.TryParseResponse(answer!, out _, out _, out _, out var parsed));
            Assert.Equal(IPAddress.Parse("192.0.2.41"), Assert.Single(parsed).A); // the answer came from the plain server
            Assert.Equal(1, server.UdpExchanges);
            Assert.Equal(0, doh.Requests);
            Assert.Equal(1L, fwd.ProviderForwards[0].Forwards); // the forward counted on the plain slot
            Assert.Equal(0L, fwd.ProviderForwards[1].Forwards);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mixed_list_plain_timeout_fails_the_same_query_over_to_DoH_without_an_error_event()
    {
        using var server = new FakePlainDnsServer(); // silence — the plain slot times out
        var clock = new FakeClock();
        var (fwd, doh) = MakeMixed(server, clock);
        using (fwd)
        {
            var events = new List<DnsForwarder.ExhaustedFailure>();
            fwd.AllProvidersFailed += events.Add;
            Answer(doh, "192.0.2.7");
            var answer = await fwd.ForwardAsync(Query(3));
            Assert.NotNull(answer); // failover answered
            Assert.Equal(1, server.UdpExchanges); // the plain slot WAS dialed (and timed out)
            Assert.Equal(1, doh.Requests);
            Assert.Empty(events); // a mid-list failover stays the non-event it is for DoH pairs
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mixed_list_two_plain_failures_open_the_plain_breaker_exactly_like_a_DoH_one()
    {
        using var server = new FakePlainDnsServer();
        var clock = new FakeClock();
        // Issue #702: the half-open probe's answer rides a REAL loopback UDP exchange, and its per-attempt window must
        // be wider than the storm's delivery-latency class — the old 250 ms window was narrower than that class, so
        // under CI runner load the probe's answer lost the race: the per-attempt CTS cut the stalled exchange, the
        // walk fell through to DoH, and 192.0.2.7 won the assertion (the storm-stalled-continuation class's
        // per-attempt-window shape; the breaker itself transitioned correctly — a probe cut before its answer IS a
        // failed probe). The window now carries the stall class + the floor, and the two opening failures fail fast on
        // a garbage datagram instead of burning the wide window twice on silences — the failure vehicle is incidental
        // to the breaker's parity claim (the DoH parity test fails its providers with errors, not timeouts), and the
        // plain timeout shape stays pinned by the failover test above.
        var (fwd, doh) = MakeMixed(server, clock, plainTimeout: TimingBudget.StallClass + TimingBudget.LoadFloor);
        using (fwd)
        {
            Answer(doh, "192.0.2.7");
            server.UdpAct = (_, _) => new byte[16]; // garbage: ≥12 bytes, QR clear (no response parse) and TC clear (no TCP re-send) — a fast failed dial, no timeout to burn
            Assert.NotNull(await fwd.ForwardAsync(Query(11, "b1.test"))); // failure 1 — breaker closed… (distinct names: the shared cache must not short-circuit)
            Assert.NotNull(await fwd.ForwardAsync(Query(12, "b2.test"))); // failure 2 — breaker opens: the plain slot cools down…
            Assert.Equal(2, server.UdpExchanges);
            Assert.NotNull(await fwd.ForwardAsync(Query(13, "b3.test"))); // …the third query SKIPS it — dialed anyway would be 3
            Assert.Equal(2, server.UdpExchanges);
            Assert.Equal(2L, fwd.ProviderForwards[0].Forwards); // attempts counted only for real dials

            clock.Advance(TimeSpan.FromSeconds(31)); // window elapsed: the half-open probe gets its chance
            server.UdpAct = (q, _) => DnsWire.BuildResponse((ushort)(q[0] << 8 | q[1]), "b4.test", DnsWire.TypeA, DnsWire.RcodeNoError, true, 60, IPAddress.Parse("192.0.2.42"));
            var answer = await fwd.ForwardAsync(Query(14, "b4.test"));
            Assert.True(DnsWire.TryParseResponse(answer!, out _, out _, out _, out var parsed));
            Assert.Equal(IPAddress.Parse("192.0.2.42"), Assert.Single(parsed).A); // recovered — the probe's answer wins
            Assert.Equal(3L, fwd.ProviderForwards[0].Forwards);
            Assert.Equal(3, server.UdpExchanges);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mixed_list_two_plain_timeouts_open_the_plain_breaker_skipping_the_slot_without_dialing()
    {
        using var server = new FakePlainDnsServer(); // silence — the plain slot burns its window and times out
        var clock = new FakeClock();
        // Pins the timeout-path breaker opening the hardened #702 test's garbage vehicle no longer exercises: two
        // consecutive plain-slot TIMEOUTS — on the DEFAULT 250 ms per-attempt window — open the plain breaker just
        // like the error failures do. The failover test above pins ONE timeout's failover; this one pins the breaker.
        var (fwd, doh) = MakeMixed(server, clock); // no plainTimeout — the default window is the subject
        using (fwd)
        {
            Answer(doh, "192.0.2.7"); // DoH answers the failover queries
            Assert.NotNull(await fwd.ForwardAsync(Query(21, "t1.test"))); // timeout 1 — breaker still closed… (distinct names: the shared cache must not short-circuit)
            Assert.NotNull(await fwd.ForwardAsync(Query(22, "t2.test"))); // timeout 2 — breaker opens: the plain slot cools down…
            Assert.Equal(2, server.UdpExchanges); // both timeouts were real dials
            Assert.NotNull(await fwd.ForwardAsync(Query(23, "t3.test"))); // …the third query SKIPS it — dialed anyway would be 3
            Assert.Equal(2, server.UdpExchanges);
            Assert.Equal(2L, fwd.ProviderForwards[0].Forwards); // attempts counted only for real dials
            Assert.Equal(3, doh.Requests); // all three queries were answered by DoH
        }
    }

    private static byte[] Query(ushort id, string name = "example.com") => DnsWire.BuildQuery(id, name, DnsWire.TypeA);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Failover_timeout_on_provider_1_answers_from_provider_2_without_an_error_event()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(2, clock);
        using (fwd)
        {
            var events = new List<DnsForwarder.ExhaustedFailure>();
            fwd.AllProvidersFailed += events.Add;
            providers[0].Act = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct); // the client's per-attempt timeout fires
                throw new InvalidOperationException();
            };
            Answer(providers[1], "192.0.2.7");

            var answer = await fwd.ForwardAsync(Query(7));

            Assert.NotNull(answer);
            Assert.True(DnsWire.TryParseResponse(answer!, out var id, out var rcode, out var name, out var parsed));
            Assert.Equal((ushort)7, id);
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal("example.com", name);
            Assert.Equal(IPAddress.Parse("192.0.2.7"), Assert.Single(parsed).A);
            Assert.Equal(1, providers[0].Requests); // provider 1 WAS dialed (and timed out)
            Assert.Equal(1, providers[1].Requests);
            Assert.Empty(events); // a successful failover is a non-event
            var counters = fwd.ProviderForwards;
            Assert.Equal((1L, 1L), (counters[0].Forwards, counters[1].Forwards)); // the forward shows on provider 2
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cooldown_two_failures_open_skips_without_dialing_probe_closes_and_resets()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(2, clock);
        using (fwd)
        {
            Dead(providers[0]);
            Answer(providers[1], "192.0.2.9");

            Assert.NotNull(await fwd.ForwardAsync(Query(1, "c1.test"))); // failure 1 — breaker still closed
            Assert.Equal(1, providers[0].Requests);
            Assert.NotNull(await fwd.ForwardAsync(Query(2, "c2.test"))); // failure 2 — breaker opens for 30 s
            Assert.Equal(2, providers[0].Requests);

            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.NotNull(await fwd.ForwardAsync(Query(3, "c3.test")));
            Assert.Equal(2, providers[0].Requests); // cooling: skipped without dialing

            clock.Advance(TimeSpan.FromSeconds(31)); // window elapsed → exactly one half-open probe
            Assert.NotNull(await fwd.ForwardAsync(Query(4, "c4.test")));
            Assert.Equal(3, providers[0].Requests);
            Assert.NotNull(await fwd.ForwardAsync(Query(5, "c5.test")));
            Assert.Equal(3, providers[0].Requests); // probe failed → doubled window (60 s): +0 s still cooling
            clock.Advance(TimeSpan.FromSeconds(30));
            Assert.NotNull(await fwd.ForwardAsync(Query(6, "c6.test")));
            Assert.Equal(3, providers[0].Requests); // still inside the 60 s window
            clock.Advance(TimeSpan.FromSeconds(31)); // 61 s after the failed probe → a second probe
            Assert.NotNull(await fwd.ForwardAsync(Query(7, "c7.test")));
            Assert.Equal(4, providers[0].Requests); // its failure doubles again (120 s)

            clock.Advance(TimeSpan.FromSeconds(121)); // that window elapses — and the provider has healed
            Answer(providers[0], "192.0.2.5"); // the probe succeeds, the breaker closes
            var healed = await fwd.ForwardAsync(Query(8, "c8.test"));
            Assert.NotNull(healed);
            Assert.True(DnsWire.TryParseResponse(healed!, out _, out _, out _, out var parsed));
            Assert.Equal(IPAddress.Parse("192.0.2.5"), Assert.Single(parsed).A); // provider 1 serves first again
            Assert.Equal(5, providers[0].Requests);

            Dead(providers[0]); // and the backoff reset: two fresh failures open the FIRST window (30 s), not 60
            await fwd.ForwardAsync(Query(9, "c9.test")); // fresh failure 1 — dialed
            await fwd.ForwardAsync(Query(10, "c10.test")); // fresh failure 2 — opens at 30 s again
            clock.Advance(TimeSpan.FromSeconds(29));
            await fwd.ForwardAsync(Query(11, "c11.test"));
            Assert.Equal(7, providers[0].Requests);
            clock.Advance(TimeSpan.FromSeconds(2));
            await fwd.ForwardAsync(Query(12, "c12.test"));
            Assert.Equal(8, providers[0].Requests); // probed right on the 30 s mark — the doubling did not persist
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cooldown_failure_doubles_the_window_up_to_the_five_minute_cap()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            Dead(providers[0]);

            Assert.Null(await fwd.ForwardAsync(Query(1))); // failure 1
            Assert.Null(await fwd.ForwardAsync(Query(2))); // failure 2 → open, window 30 s
            Assert.Equal(2, providers[0].Requests);

            foreach (var window in new[] { 30, 60, 120, 240, 300, 300 }) // doubling to the 5 min cap, capped stays
            {
                clock.Advance(TimeSpan.FromSeconds(window - 1));
                Assert.Null(await fwd.ForwardAsync(Query(3))); // not yet — still cooling, no dial
                clock.Advance(TimeSpan.FromSeconds(2));
                Assert.Null(await fwd.ForwardAsync(Query(4))); // window elapsed → one probe, failed again
            }

            Assert.Equal(8, providers[0].Requests); // 2 + six probes
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task SingleFlight_twenty_concurrent_identical_queries_cost_one_upstream_request_and_keep_their_ids()
    {
        var clock = new FakeClock();
        // Issue #628: decouple the per-attempt/walk deadlines — the gated leader walk is released by a test continuation a
        // storm can starve past the 120 ms cap (DohClient then cuts the walk and the query answers null); the subject (one
        // POST for all twenty, each joiner's id patched back) is unchanged. See Make's comment.
        var (fwd, providers) = Make(1, clock, dohTimeout: TimeSpan.FromMinutes(1), queryDeadline: TimeSpan.FromMinutes(1));
        using (fwd)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ip = IPAddress.Parse("192.0.2.22");
            providers[0].Act = async (q, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                return FakeProvider.Ok(ip.ToString(), q); // echoes the LEADER's id — joiners must get patched
            };

            var queries = Enumerable.Range(0, 20).Select(i => Query((ushort)(1000 + i))).ToList();
            var tasks = queries.Select(q => fwd.ForwardAsync(q)).ToList(); // the first call leads, 19 join synchronously
            await Task.Delay(50); // margin beat — let the leader's POST land
            Assert.Equal(1, providers[0].Requests);
            gate.SetResult();

            var answers = await Task.WhenAll(tasks);
            Assert.Equal(1, providers[0].Requests); // exactly one HTTP POST for all twenty
            for (var i = 0; i < answers.Length; i++)
            {
                Assert.NotNull(answers[i]);
                Assert.True(DnsWire.TryParseResponse(answers[i]!, out var id, out _, out _, out var parsed));
                Assert.Equal((ushort)(1000 + i), id); // each waiter answers with its own id
                Assert.Equal(ip, Assert.Single(parsed).A);
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task SingleFlight_different_names_do_not_block_each_other()
    {
        var clock = new FakeClock();
        // Issue #628: same gated-walk hazard as the twenty-query test above — decouple the deadlines so a storm-starved
        // gate-release continuation cannot cut the slow query's walk before it answers (latent same-class member).
        var (fwd, providers) = Make(1, clock, dohTimeout: TimeSpan.FromMinutes(1), queryDeadline: TimeSpan.FromMinutes(1));
        using (fwd)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            providers[0].Act = async (q, ct) =>
            {
                if (q.Name == "slow.test")
                {
                    await gate.Task.WaitAsync(ct);
                }

                return FakeProvider.Ok("192.0.2.30", q);
            };

            var slow = fwd.ForwardAsync(Query(2, "slow.test"));
            var fast = fwd.ForwardAsync(Query(3, "fast.test"));
            var winner = await Task.WhenAny(fast, Task.Delay(2000));
            Assert.Same(fast, winner); // fast answered while slow is still gated
            Assert.NotNull(await fast);

            gate.SetResult();
            Assert.NotNull(await slow);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Aggregate_error_fires_once_per_exhausted_query_carrying_the_last_failure()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(2, clock);
        var events = new List<DnsForwarder.ExhaustedFailure>();
        fwd.AllProvidersFailed += events.Add;
        using (fwd)
        {
            Dead(providers[0], "p0 boom");
            Dead(providers[1], "p1 boom");

            Assert.Null(await fwd.ForwardAsync(Query(1)));
            var ev = Assert.Single(events);
            Assert.Equal("https://p1.test/dns-query", ev.ProviderUrl); // the LAST provider's failure
            Assert.Contains("p1 boom", ev.Message);
            Assert.Equal(1, fwd.Stats.ErrorCount);
            Assert.NotNull(fwd.Stats.LastErrorMessage);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            foreach (var p in providers)
            {
                Dead(p); // "provider down"
                var dead = p.Act;
                p.Act = async (q, ct) =>
                {
                    await gate.Task.WaitAsync(ct);
                    return await dead!(q, ct);
                };
            }

            var joined = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => fwd.ForwardAsync(Query(2)))); // ONE joined query
            gate.SetResult();
            Assert.All(joined, a => Assert.Null(a));
            Assert.Equal(2, events.Count); // exhaustion is counted per query, not per waiter
            Assert.Equal(2, fwd.Stats.ErrorCount);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Garbage_query_is_dropped_without_touching_providers_or_stats()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            Assert.Null(await fwd.ForwardAsync([1, 2, 3]));
            Assert.Equal(0, providers[0].Requests);
            Assert.Equal(0, fwd.Stats.ErrorCount); // unparseable input is not a provider failure
        }
    }

    // ---- cache (task 03) ------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cache_second_identical_query_answered_from_cache_with_age_adjusted_ttl()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            Answer(providers[0], "192.0.2.40"); // canned answer carries TTL 60

            Assert.NotNull(await fwd.ForwardAsync(Query(1)));
            clock.Advance(TimeSpan.FromSeconds(20));
            var second = await fwd.ForwardAsync(Query(2));

            Assert.NotNull(second);
            Assert.Equal(1, providers[0].Requests); // the fake handler saw exactly ONE HTTP POST
            Assert.Equal(1, fwd.CacheHits);
            Assert.True(DnsWire.TryParseResponse(second!, out var id, out var rcode, out var name, out var parsed));
            Assert.Equal((ushort)2, id); // the cache renders the QUERIER's packet, not the leader's
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal("example.com", name);
            Assert.Equal(40, Assert.Single(parsed).Ttl); // 60 original minus 20 s elapsed, rewritten in the bytes
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cache_case_of_the_later_querier_is_echoed_from_a_lowercased_entry()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            Answer(providers[0], "192.0.2.44");

            Assert.NotNull(await fwd.ForwardAsync(Query(1, "example.com")));
            var mixed = await fwd.ForwardAsync(Query(2, "ExAmPle.CoM"));

            Assert.Equal(1, providers[0].Requests); // served from the entry created by the lowercase query
            Assert.True(DnsWire.TryParseResponse(mixed!, out _, out _, out var name, out _));
            Assert.Equal("ExAmPle.CoM", name);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cache_stored_ttl_is_capped_at_3600()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            providers[0].Act = (q, _) => Task.FromResult(FakeProvider.Ok("192.0.2.41", q, ttl: 99999));

            Assert.NotNull(await fwd.ForwardAsync(Query(1)));
            clock.Advance(TimeSpan.FromSeconds(3599));
            var second = await fwd.ForwardAsync(Query(2));

            Assert.NotNull(second); // entry lives 3600 s, not 99999
            Assert.True(DnsWire.TryParseResponse(second!, out _, out _, out _, out var parsed));
            Assert.Equal(1, Assert.Single(parsed).Ttl); // 3600 - 3599, and never above the cap
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.NotNull(await fwd.ForwardAsync(Query(3))); // now expired → live again
            Assert.Equal(2, providers[0].Requests);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cache_nxdomain_negative_cached_for_30s_and_never_stale_served()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            providers[0].Act = (q, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(DnsWire.BuildResponse(q.Id, q.Name, q.Qtype, DnsWire.RcodeNxDomain, q.Rd, 0, null)),
            });

            var first = await fwd.ForwardAsync(Query(1, "gone.test"));
            Assert.True(DnsWire.TryParseResponse(first!, out _, out var rcode1, out _, out _));
            Assert.Equal(DnsWire.RcodeNxDomain, rcode1);

            var second = await fwd.ForwardAsync(Query(2, "gone.test")); // the negative is the cache entry
            Assert.True(DnsWire.TryParseResponse(second!, out _, out var rcode2, out _, out _));
            Assert.Equal(DnsWire.RcodeNxDomain, rcode2);
            Assert.Equal(1, providers[0].Requests); // two sequential NXDOMAIN queries hit the provider ONCE

            clock.Advance(TimeSpan.FromSeconds(31)); // the 30 s negative TTL is over
            Dead(providers[0]);
            Assert.Null(await fwd.ForwardAsync(Query(3, "gone.test"))); // expired negative: never stale-served
            Assert.Equal(0, fwd.StaleHits);
            Assert.Equal(2, providers[0].Requests);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stale_serves_only_within_grace_after_a_total_failure_and_stays_quiet()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        var events = new List<DnsForwarder.ExhaustedFailure>();
        fwd.AllProvidersFailed += events.Add;
        using (fwd)
        {
            Answer(providers[0], "192.0.2.42"); // TTL 60 → grace max(30, 60) = 60 s → servable until t+120

            Assert.NotNull(await fwd.ForwardAsync(Query(1)));
            Dead(providers[0]); // every later dial fails

            clock.Advance(TimeSpan.FromSeconds(30)); // still fresh
            var fresh = await fwd.ForwardAsync(Query(2));
            Assert.NotNull(fresh);
            Assert.Equal(1, providers[0].Requests); // fresh cache never dials

            clock.Advance(TimeSpan.FromSeconds(31)); // t+61: expired, inside grace, and the provider fails
            var stale = await fwd.ForwardAsync(Query(3));
            Assert.NotNull(stale);
            Assert.Equal(2, providers[0].Requests); // the stale path dials first — stale only answers TOTAL failure
            Assert.Equal(1, fwd.StaleHits);
            Assert.Empty(events); // the whole list failed but stale answered → NO warning event
            Assert.True(DnsWire.TryParseResponse(stale!, out _, out var rcode, out var name, out var parsed));
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal("example.com", name);
            Assert.Equal(IPAddress.Parse("192.0.2.42"), Assert.Single(parsed).A);

            clock.Advance(TimeSpan.FromSeconds(120)); // t+181: past TTL 60 + grace 60
            Assert.Null(await fwd.ForwardAsync(Query(4))); // SERVFAIL
            Assert.Equal(1, fwd.StaleHits);
            var ev = Assert.Single(events); // now, and only now, the exhausted-query event
            Assert.Equal("https://p0.test/dns-query", ev.ProviderUrl);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Servfail_and_nodata_are_not_cached()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            providers[0].Act = (q, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(DnsWire.BuildResponse(q.Id, q.Name, q.Qtype, DnsWire.RcodeServFail, q.Rd, 0, null)),
            });

            Assert.NotNull(await fwd.ForwardAsync(Query(1)));
            Assert.NotNull(await fwd.ForwardAsync(Query(2))); // SERVFAIL is not cached
            Assert.Equal(2, providers[0].Requests);
            Assert.Equal(0, fwd.CacheHits);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cache_is_an_LRU_bound_by_capacity()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock, lruCapacity: 2);
        using (fwd)
        {
            var hits = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            providers[0].Act = (q, _) =>
            {
                hits.AddOrUpdate(q.Name, 1, (_, n) => n + 1);
                return Task.FromResult(FakeProvider.Ok("192.0.2.99", q));
            };

            await fwd.ForwardAsync(Query(1, "a.test")); // cache: a
            await fwd.ForwardAsync(Query(2, "b.test")); // cache: b, a (capacity 2)
            await fwd.ForwardAsync(Query(3, "a.test")); // hit — a becomes most recent
            Assert.Equal(1, hits["a.test"]);
            await fwd.ForwardAsync(Query(4, "c.test")); // capacity evicts the least recent: b
            Assert.NotNull(await fwd.ForwardAsync(Query(5, "b.test"))); // b had to go live again
            Assert.Equal(2, hits["b.test"]);
            Assert.NotNull(await fwd.ForwardAsync(Query(6, "c.test"))); // c survived (more recent than the evicted b)
            Assert.Equal(1, hits["c.test"]);
            Assert.Equal(2, fwd.CacheHits); // a once, c once
        }
    }

    // ---- answer integrity (spec #278): id / question must match the query before any hand-off or cache --------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Answer_With_Foreign_Transaction_Id_Is_Dropped_And_The_Next_Provider_Answers()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(2, clock);
        using (fwd)
        {
            providers[0].Act = (q, _) => Task.FromResult(FakeProvider.Ok("198.18.0.66", q with { Id = (ushort)(q.Id ^ 0xFF) })); // right question, wrong id
            Answer(providers[1], "192.0.2.5");
            var answer = await fwd.ForwardAsync(Query(1, "spoof-id.test"));
            Assert.NotNull(answer); // failover answered
            Assert.True(DnsWire.TryParseResponse(answer!, out var id, out var rcode, out var question, out var parsed));
            Assert.Equal(1, id);
            Assert.Equal("spoof-id.test", question);
            Assert.Equal(IPAddress.Parse("192.0.2.5"), Assert.Single(parsed).A); // the spoofed answer was never handed on
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Answer_With_Foreign_Question_Name_Is_Dropped()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(1, clock);
        using (fwd)
        {
            providers[0].Act = (q, _) => Task.FromResult(FakeProvider.Ok("198.18.0.66", q with { Name = "evil.test" })); // our id, someone else's question
            var answer = await fwd.ForwardAsync(Query(2, "poison.test"));
            Assert.Null(answer); // never forwarded to the stub — SERVFAIL posture
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Spoofed_Answer_Is_Never_Cached_The_Validated_One_Rides_Above_It()
    {
        var clock = new FakeClock();
        var (fwd, providers) = Make(2, clock);
        using (fwd)
        {
            providers[0].Act = (q, _) => Task.FromResult(FakeProvider.Ok("198.18.0.66", q with { Name = "evil.test" }));
            Answer(providers[1], "192.0.2.5");

            Assert.NotNull(await fwd.ForwardAsync(Query(1, "poison.test"))); // provider 0's spoof is dropped; provider 1's validated answer lands
            Assert.Equal(0, fwd.CacheHits); // the spoof was never even looked at through the cache

            var repeat = await fwd.ForwardAsync(Query(2, "poison.test")); // fresh cache hit — what a poisoning WOULD have served
            Assert.Equal(1, fwd.CacheHits);
            Assert.True(DnsWire.TryParseResponse(repeat!, out var id2, out _, out var question2, out var parsed2));
            Assert.Equal(2, id2); // the join/rewrite layer stays intact over cached answers
            Assert.Equal("poison.test", question2);
            Assert.Equal(IPAddress.Parse("192.0.2.5"), Assert.Single(parsed2).A); // the verified answer, not the spoof
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Every_Answer_Spoofed_Exhausts_The_List_And_Warns_Naming_The_Provider()
    {
        var clock = new FakeClock();
        var lines = new List<string>();
        var (fwd, providers) = Make(1, clock, d => { lock (lines) { lines.Add(d); } });
        using (fwd)
        {
            providers[0].Act = (q, _) => Task.FromResult(FakeProvider.Ok("198.18.0.66", q with { Id = (ushort)(q.Id + 1) }));
            var answer = await fwd.ForwardAsync(Query(1, "all-spoof.test"));
            Assert.Null(answer);
            lock (lines)
            {
                Assert.Contains(lines, l => l.Contains("dropped") && l.Contains("p0.test")); // one log-once line naming the upstream
            }
        }
    }

    // ---- the total per-query deadline (spec #619 item 4) ---------------------------------------------------------

    /// <summary>The black-holed provider: never answers, only observes the cancellation — the worst-case upstream
    /// the total deadline exists for (the sequential worst case it bounds: 5 s per attempt × retries × providers).</summary>
    private sealed class BlackHoleTransport : IDnsTransport
    {
        public int Attempts;

        public async Task<byte[]?> ResolveAsync(byte[] query, CancellationToken ct)
        {
            Interlocked.Increment(ref Attempts);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { /* cut short by the total deadline — null, never a provider failure */ }
            return null;
        }

        public DohStats Stats => new(null, 0, null);
        public void Dispose() { }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Black_Holed_List_Returns_Within_The_Total_Deadline_And_Releases_The_Slot()
    {
        // Spec #619 item 4: with every provider black-holed, a forwarded query must not hold its in-flight slot for
        // the providers' sequential worst case — it returns (null → the caller's SERVFAIL) within the total deadline
        // + ε, and the single-flight slot is released with it: the NEXT identical query dials afresh instead of
        // joining a dead leader forever. A dial cut short by the deadline is not a provider failure — the breaker
        // keeps its own truth (both queries still dial provider 1).
        var transports = new List<BlackHoleTransport>();
        var fwd = new DnsForwarder(
            [new DnsForwarder.Provider("https://blackhole.test/dns-query"), new DnsForwarder.Provider("https://blackhole2.test/dns-query")],
            null,
            (p, d) => { var t = new BlackHoleTransport(); lock (transports) { transports.Add(t); } return t; },
            queryDeadline: TimeSpan.FromMilliseconds(400));
        using (fwd)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Null(await fwd.ForwardAsync(Query(1, "stall.test")).WaitAsync(TimeSpan.FromSeconds(5)));
            sw.Stop();
            // Issue #628: the 400 ms total deadline's cancellation AND its continuation (the catch → null → walk-break)
            // ride the thread pool; under a full-suite storm a starved continuation delayed the bounded return to 2958 ms
            // (observed), past the old 2000 ms ε. The raised ε still verifies the query returned in finite, near-deadline
            // time — the deadline bounded it, NOT the providers' infinite worst case — and the 5 s WaitAsync above stays the
            // hard backstop that catches a deadline which never fires (a regression hangs to 5 s and fails THERE).
            Assert.True(sw.ElapsedMilliseconds < 4500, $"the black-holed query took {sw.ElapsedMilliseconds} ms — the total deadline did not bound it");

            // The slot is released: the same query again, bounded the same way (a stuck leader hangs this forever).
            Assert.Null(await fwd.ForwardAsync(Query(1, "stall.test")).WaitAsync(TimeSpan.FromSeconds(5)));

            lock (transports)
            {
                Assert.Equal(2, transports[0].Attempts); // both queries dialed provider 1 — the breaker stayed closed
                Assert.Equal(0, transports.Count > 1 ? transports[1].Attempts : 0); // the deadline stopped the walk before provider 2
            }
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Failover_Within_The_Deadline_Still_Answers()
    {
        // The deadline bounds the walk, it does not disable failover: provider 1 fails fast, provider 2 answers
        // inside the shared budget — the answer lands (the "next provider" half of the expiry contract).
        var fast = new FakeProvider();
        var slow = new FakeProvider();
        Dead(fast);
        Answer(slow, "192.0.2.77");
        var fwd = new DnsForwarder(
            [new DnsForwarder.Provider("https://fast.test/dns-query"), new DnsForwarder.Provider("https://slow.test/dns-query")],
            null,
            (p, d) => new DohClient(p.Entry, TimeSpan.FromMilliseconds(300), retries: 0, useSocketMark: false, d,
                handler: p.Entry == "https://fast.test/dns-query" ? fast : slow),
            null,
            queryDeadline: TimeSpan.FromSeconds(2));
        using (fwd)
        {
            var answer = await fwd.ForwardAsync(Query(1, "fail.test")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(answer);
            Assert.True(DnsWire.TryParseResponse(answer!, out _, out _, out _, out var parsed));
            Assert.Equal(IPAddress.Parse("192.0.2.77"), Assert.Single(parsed).A); // provider 2 answered within the budget
            Assert.Equal(1L, fwd.ProviderForwards[0].Forwards); // provider 1 was dialed (and failed fast)
            Assert.Equal(1L, fwd.ProviderForwards[1].Forwards);
        }
    }
}
