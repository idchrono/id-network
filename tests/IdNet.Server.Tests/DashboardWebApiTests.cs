using System.Net;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Server.Web;
using IdNet.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>GET /api/dashboard over real HTTP (plan sqlite-storage-and-server-dashboard task 09), following the LogsWebApiTests harness:
/// a live WebServer on an ephemeral port against temp-dir SQLite stores wired through <see cref="DashboardSources"/>. Covers: exact JSON shape
/// and per-month split from seeded traffic_monthly rows (union across months, missing side zeroed, names resolved at read time via the client
/// records so unknown ids carry no name property); the December↔January boundary of the month-pair helper pinned directly (local-time bucketing
/// happens at WRITE — the endpoint just selects the stored "yyyy-MM" strings); the host block (plan #6): `range` 1h/4h/12h (default 1h, else
/// 400) and `since` (malformed → 400), per-minute bucket history (avg/max CPU, avg RAM/swap, nulls omitted per point) oldest→newest, `since`
/// re-sending its own bucket plus newer ones and clamped to the window start, gauges from the newest RAW sample, host omitted when no sample
/// is in the window but kept (empty history) on a delta with nothing newer; the no-store case answering 200 WITHOUT a host field, empty rows
/// and zero storage files created; auth enforced like every other /api route (401 without/with-a-wrong token, checked before the query).</summary>
public class DashboardWebApiTests : IAsyncLifetime
{
    private const string Token = "dashboard-web-test-token";

    // Fixed fake "now" for the endpoint (DashboardSources.Clock) and the samples store: the range window must be evaluated
    // against the SEED base, not the wall clock — otherwise every row ages out of the window as real time passes and this
    // file rots within the hour.
    private static readonly DateTime FakeNowUtc = new(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dataDir = null!;
    private MetricsStore _metrics = null!;
    private HostSampleStore _samples = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public ValueTask InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-dashweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        _metrics = new MetricsStore(Path.Combine(_dataDir, "idnet.db"));
        _samples = new HostSampleStore(Path.Combine(_dataDir, "idnet.db"), () => FakeNowUtc);
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, Dashboard: new DashboardSources(_metrics, _samples, _dataDir, () => FakeNowUtc)));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _web.DisposeAsync();
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private async Task<JsonDocument> GetAsync(string path = "/api/dashboard", string? token = Token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        using var res = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    private async Task<(HttpStatusCode Status, string? Error)> GetStatusAsync(string path, string? token = Token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        using var res = await _http.SendAsync(req);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return (res.StatusCode, doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null);
    }

    private static string[] KeySet(JsonElement el) => el.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    // ---- traffic rows ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Traffic_Rows_Split_By_Month_Union_Nodes_Zeroed_Missing_Side_And_Read_Time_Names()
    {
        var (cur, prev) = DashboardEndpoint.MonthPair(DateTime.Now); // the exact strings the endpoint will select
        _metrics.AddDelta("node-a", cur, 10, 20, 30, 40);
        _metrics.AddDelta("node-a", prev, 1, 2, 3, 4);
        _metrics.AddDelta("node-b", cur, 5, 6, 7, 8);              // present only in the current month
        _metrics.AddDelta("node-c", prev, 9, 10, 11, 12);          // present only in the previous month
        _metrics.AddDelta("node-z", "2000-01", 99, 99, 99, 99);    // outside both selected months → never appears
        _clients.Records.Add(new ClientRecord("c-a", "alpha", "node-a", DateTime.UtcNow, false));   // name resolves at read time…
        _clients.Records.Add(new ClientRecord("c-g", "gamma", "node-c", DateTime.UtcNow, false));   // …"node-b" stays unknown.
        _clients.Records.Add(new ClientRecord("c-d", "ghost", "node-d", DateTime.UtcNow, false));   // configured but no traffic → no row.

        using var doc = await GetAsync();
        var root = doc.RootElement;
        Assert.Equal(["generatedAtUtc", "traffic"], KeySet(root)); // no samples seeded → host omitted entirely
        DateTimeOffset.Parse(root.GetProperty("generatedAtUtc").GetString()!); // parses as an ISO instant

        var traffic = root.GetProperty("traffic");
        Assert.Equal(["currentMonth", "previousMonth", "rows"], KeySet(traffic));
        Assert.Equal(cur, traffic.GetProperty("currentMonth").GetString());
        Assert.Equal(prev, traffic.GetProperty("previousMonth").GetString());

        var rows = traffic.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(["node-a", "node-b", "node-c"], rows.Select(r => r.GetProperty("nodeIdHex").GetString()!).ToArray());

        Assert.Equal(["current", "name", "nodeIdHex", "previous"], KeySet(rows[0])); // known id carries a name…
        Assert.Equal("alpha", rows[0].GetProperty("name").GetString());
        AssertSide(rows[0].GetProperty("current"), 10, 20, 30, 40);
        AssertSide(rows[0].GetProperty("previous"), 1, 2, 3, 4);

        Assert.False(rows[1].TryGetProperty("name", out _)); // unknown node id → name omitted, never fabricated
        AssertSide(rows[1].GetProperty("current"), 5, 6, 7, 8);
        AssertSide(rows[1].GetProperty("previous"), 0, 0, 0, 0); // missing side zeroes all four counters

        Assert.Equal("gamma", rows[2].GetProperty("name").GetString());
        AssertSide(rows[2].GetProperty("current"), 0, 0, 0, 0);
        AssertSide(rows[2].GetProperty("previous"), 9, 10, 11, 12);
    }

    private static void AssertSide(JsonElement side, long tx, long rx, long exitTx, long exitRx)
    {
        Assert.Equal(["exitRxBytes", "exitTxBytes", "rxBytes", "txBytes"], KeySet(side));
        Assert.Equal(tx, side.GetProperty("txBytes").GetInt64());
        Assert.Equal(rx, side.GetProperty("rxBytes").GetInt64());
        Assert.Equal(exitTx, side.GetProperty("exitTxBytes").GetInt64());
        Assert.Equal(exitRx, side.GetProperty("exitRxBytes").GetInt64());
    }

    // ---- month-pair helper (December boundary) ----------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MonthPair_Rolls_December_To_Previous_Year_January_And_Keeps_Plain_Months()
    {
        // Bucketing is done at WRITE by the stored "yyyy-MM" key; the endpoint only SELECTS these two strings — so the
        // whole local-time boundary story reduces to this pure pair computation, pinned here including both rollovers.
        Assert.Equal(("2025-12", "2025-11"), DashboardEndpoint.MonthPair(new DateTime(2025, 12, 1)));
        Assert.Equal(("2025-12", "2025-11"), DashboardEndpoint.MonthPair(new DateTime(2025, 12, 31, 23, 59, 59))); // last second of December
        Assert.Equal(("2026-01", "2025-12"), DashboardEndpoint.MonthPair(new DateTime(2026, 1, 1, 0, 0, 0)));     // New Year's midnight: year decrements
        Assert.Equal(("2026-03", "2026-02"), DashboardEndpoint.MonthPair(new DateTime(2026, 3, 17, 12, 0, 0)));   // plain month, prev shorter (no Feb-30 style math)
        Assert.Equal(("2024-03", "2024-02"), DashboardEndpoint.MonthPair(new DateTime(2024, 3, 1)));              // leap-year February as the previous key
    }

    // ---- host block -------------------------------------------------------------------------------------------------

    // Seed shared by the host tests, against FakeNowUtc = 12:00:00 (1 h window → [11:00, 12:00], 4 h → [08:00, 12:00]):
    //   10:30 bucket — one row, outside the 1 h window, inside 4 h;
    //   11:00 bucket — cpu 10/30 → avg 20, max 30; ram 1000/2000 → avg 1500;
    //   11:30 bucket — cpu unread (null) on every row → cpuPct/cpuMaxPct omitted; ram 1000/1001/1001 → avg 1000.67 → 1001;
    //   11:59 bucket — cpu 40/60 → avg 50, max 60; ram 5000/6000 → avg 5500; the 11:59:55 row is the newest RAW sample.
    private void SeedHostSamples()
    {
        var t = FakeNowUtc;
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-90), 99, 9999, 8000, 1, 2));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-60).AddSeconds(10), 10, 1000, 8000, 1, 2));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-60).AddSeconds(40), 30, 2000, 8000, 1, 2));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-30).AddSeconds(5), null, 1000, 8000, null, null));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-30).AddSeconds(10), null, 1001, 8000, null, null));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-30).AddSeconds(15), null, 1001, 8000, null, null));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-1).AddSeconds(55), 60, 6000, 8000, 7000, 10000)); // newest → gauges (inserted out of order on purpose)
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-1).AddSeconds(5), 40, 5000, 8000, 6000, 10000));
    }

    private static string[] HistoryTs(JsonElement host) => host.GetProperty("history").EnumerateArray().Select(p => p.GetProperty("tsUtc").GetString()!).ToArray();

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bad_Range_Or_Malformed_Since_Is_400()
    {
        Assert.Equal((HttpStatusCode.BadRequest, "bad range"), await GetStatusAsync("/api/dashboard?range=2h"));
        Assert.Equal((HttpStatusCode.BadRequest, "bad range"), await GetStatusAsync("/api/dashboard?range="));     // present but empty is not "absent"
        Assert.Equal((HttpStatusCode.BadRequest, "bad since"), await GetStatusAsync("/api/dashboard?since=yesterday"));
        Assert.Equal((HttpStatusCode.BadRequest, "bad since"), await GetStatusAsync("/api/dashboard?range=4h&since=2026-13-45T99:00:00Z"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetStatusAsync("/api/dashboard?range=2h", token: null)).Status); // auth is checked first
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Full_Request_Defaults_To_One_Hour_Of_Minute_Buckets_Oldest_To_Newest()
    {
        SeedHostSamples();

        using var doc = await GetAsync(); // no range, no since
        var root = doc.RootElement;
        Assert.Equal(["generatedAtUtc", "host", "traffic"], KeySet(root));
        Assert.Equal("2026-10-30T12:00:00.000Z", root.GetProperty("generatedAtUtc").GetString()); // the same clock as the window
        var host = root.GetProperty("host");
        Assert.Equal(1, host.GetProperty("rangeHours").GetInt32());
        Assert.Equal(60, host.GetProperty("bucketSeconds").GetInt32());

        var history = host.GetProperty("history").EnumerateArray().ToArray(); // every populated minute of [11:00, 12:00], the 10:30 row excluded
        Assert.Equal(["2026-10-30T11:00:00.000Z", "2026-10-30T11:30:00.000Z", "2026-10-30T11:59:00.000Z"], HistoryTs(host));

        Assert.Equal(["cpuMaxPct", "cpuPct", "ramUsedBytes", "tsUtc"], KeySet(history[0]));
        Assert.Equal(20.0, history[0].GetProperty("cpuPct").GetDouble(), precision: 9);    // avg
        Assert.Equal(30.0, history[0].GetProperty("cpuMaxPct").GetDouble(), precision: 9); // max
        Assert.Equal(1500, history[0].GetProperty("ramUsedBytes").GetInt64());               // avg, integral on the wire

        Assert.Equal(["ramUsedBytes", "tsUtc"], KeySet(history[1])); // all-null CPU bucket: both CPU fields omitted, never zeroed
        Assert.Equal(1001, history[1].GetProperty("ramUsedBytes").GetInt64()); // 1000.67 rounded to a long

        Assert.Equal(50.0, history[2].GetProperty("cpuPct").GetDouble(), precision: 9);
        Assert.Equal(60.0, history[2].GetProperty("cpuMaxPct").GetDouble(), precision: 9);
        Assert.Equal(5500, history[2].GetProperty("ramUsedBytes").GetInt64());

        using var wide = await GetAsync("/api/dashboard?range=4h"); // a wider range reaches the 10:30 bucket too
        var wideHost = wide.RootElement.GetProperty("host");
        Assert.Equal(4, wideHost.GetProperty("rangeHours").GetInt32());
        Assert.Equal(["2026-10-30T10:30:00.000Z", "2026-10-30T11:00:00.000Z", "2026-10-30T11:30:00.000Z", "2026-10-30T11:59:00.000Z"], HistoryTs(wideHost));

        using var twelve = await GetAsync("/api/dashboard?range=12h");
        Assert.Equal(12, twelve.RootElement.GetProperty("host").GetProperty("rangeHours").GetInt32());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Since_Resends_Its_Own_Bucket_Plus_Newer_And_Is_Clamped_To_The_Window()
    {
        SeedHostSamples();

        using (var delta = await GetAsync("/api/dashboard?since=2026-10-30T11:59:00.000Z")) // the last bucket's tsUtc from a previous answer
        {
            var host = delta.RootElement.GetProperty("host");
            var point = Assert.Single(host.GetProperty("history").EnumerateArray()); // that (still filling) bucket again, nothing older
            Assert.Equal("2026-10-30T11:59:00.000Z", point.GetProperty("tsUtc").GetString());
            Assert.Equal(50.0, point.GetProperty("cpuPct").GetDouble(), precision: 9);
            Assert.Equal(1, host.GetProperty("rangeHours").GetInt32());
        }

        using (var mid = await GetAsync("/api/dashboard?since=2026-10-30T11:30:20.000Z")) // mid-bucket since floors to its minute
        {
            Assert.Equal(["2026-10-30T11:30:00.000Z", "2026-10-30T11:59:00.000Z"], HistoryTs(mid.RootElement.GetProperty("host")));
        }

        using (var naive = await GetAsync("/api/dashboard?since=2026-10-30T11:30:00")) // no offset → taken as UTC
        {
            Assert.Equal(["2026-10-30T11:30:00.000Z", "2026-10-30T11:59:00.000Z"], HistoryTs(naive.RootElement.GetProperty("host")));
        }

        using (var old = await GetAsync("/api/dashboard?range=1h&since=2026-10-30T09:00:00.000Z")) // older than the window → window start
        {
            Assert.Equal(["2026-10-30T11:00:00.000Z", "2026-10-30T11:30:00.000Z", "2026-10-30T11:59:00.000Z"], HistoryTs(old.RootElement.GetProperty("host")));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Gauges_Come_From_Newest_Raw_Sample_And_Host_Stays_On_An_Empty_Delta()
    {
        SeedHostSamples();

        using var doc = await GetAsync("/api/dashboard?since=2026-10-30T12:00:00.000Z"); // nothing newer than "now"
        var root = doc.RootElement;
        Assert.Equal(["generatedAtUtc", "host", "traffic"], KeySet(root)); // host present even though the delta is empty
        var host = root.GetProperty("host");
        Assert.Empty(host.GetProperty("history").EnumerateArray());

        Assert.Equal(60.0, host.GetProperty("cpuPct").GetDouble()); // the 11:59:55 RAW row, not the 11:59 bucket average (50)
        Assert.Equal(6000, host.GetProperty("ramUsedBytes").GetInt64()); // …not 5500
        Assert.Equal(8000, host.GetProperty("ramTotalBytes").GetInt64());
        Assert.Equal(7000, host.GetProperty("diskFreeBytes").GetInt64());
        Assert.Equal(10000, host.GetProperty("diskTotalBytes").GetInt64());
        if (host.TryGetProperty("loadAvg", out var load)) // live /proc read — environment-dependent presence, shape-pinned when present
        {
            Assert.Equal(3, load.GetArrayLength());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Swap_Gauges_Come_From_Newest_Sample_And_History_Carries_Rounded_Swap_Average_In_Full_And_Delta()
    {
        // 11:00 bucket — swap 100/101/101 → avg 100.67 → 101; 11:59 bucket — swap 300/500 → avg 400; the 11:59:55 row
        // (500 of 5000) is the newest RAW sample, so the gauges are 500/5000 — not the bucket average, not the older total.
        var t = FakeNowUtc;
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-60).AddSeconds(10), 10, 1000, 8000, 1, 2, 100, 4000));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-60).AddSeconds(20), 10, 1000, 8000, 1, 2, 101, 4000));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-60).AddSeconds(30), 10, 1000, 8000, 1, 2, 101, 4000));
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-1).AddSeconds(55), 60, 6000, 8000, 7000, 10000, 500, 5000)); // newest → gauges
        _samples.Insert(new HostSampleStore.Sample(t.AddMinutes(-1).AddSeconds(5), 40, 5000, 8000, 6000, 10000, 300, 4000));

        using (var full = await GetAsync()) // full answer
        {
            var host = full.RootElement.GetProperty("host");
            Assert.Equal(500, host.GetProperty("swapUsedBytes").GetInt64());
            Assert.Equal(5000, host.GetProperty("swapTotalBytes").GetInt64());
            var history = host.GetProperty("history").EnumerateArray().ToArray();
            Assert.Equal(["2026-10-30T11:00:00.000Z", "2026-10-30T11:59:00.000Z"], HistoryTs(host));
            Assert.Equal(["cpuMaxPct", "cpuPct", "ramUsedBytes", "swapUsedBytes", "tsUtc"], KeySet(history[0]));
            Assert.Equal(101, history[0].GetProperty("swapUsedBytes").GetInt64()); // 100.67 rounded to a long
            Assert.Equal(400, history[1].GetProperty("swapUsedBytes").GetInt64());
        }

        using (var delta = await GetAsync("/api/dashboard?since=2026-10-30T11:59:00.000Z")) // `since` delta: same projection
        {
            var host = delta.RootElement.GetProperty("host");
            Assert.Equal(500, host.GetProperty("swapUsedBytes").GetInt64());
            Assert.Equal(5000, host.GetProperty("swapTotalBytes").GetInt64());
            var point = Assert.Single(host.GetProperty("history").EnumerateArray());
            Assert.Equal(400, point.GetProperty("swapUsedBytes").GetInt64());
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Swap_Properties_Are_Omitted_Not_Null_When_Stored_Swap_Is_Null()
    {
        SeedHostSamples(); // every seeded row leaves swap null (a host without swap, or an unread figure)

        foreach (var path in new[] { "/api/dashboard", "/api/dashboard?since=2026-10-30T11:59:00.000Z" }) // full and delta
        {
            using var doc = await GetAsync(path);
            var host = doc.RootElement.GetProperty("host");
            Assert.False(host.TryGetProperty("swapUsedBytes", out _));  // absent, never `null` or a fake 0
            Assert.False(host.TryGetProperty("swapTotalBytes", out _));
            var history = host.GetProperty("history").EnumerateArray().ToArray();
            Assert.NotEmpty(history);
            Assert.All(history, p => Assert.False(p.TryGetProperty("swapUsedBytes", out _)));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Host_Omitted_When_Newest_Sample_Predates_The_Window()
    {
        _samples.Insert(new HostSampleStore.Sample(FakeNowUtc.AddMinutes(-90), 12.5, 1000, 8000, null, null)); // only row: 1 h 30 min old

        using (var oneHour = await GetAsync()) // 1 h window: the newest sample is outside it → whole block omitted, not stale gauges
        {
            Assert.Equal(["generatedAtUtc", "traffic"], KeySet(oneHour.RootElement));
        }

        using var fourHours = await GetAsync("/api/dashboard?range=4h"); // the same row is inside a 4 h window
        var host = fourHours.RootElement.GetProperty("host");
        Assert.Equal(12.5, host.GetProperty("cpuPct").GetDouble());
        Assert.Equal(["2026-10-30T10:30:00.000Z"], HistoryTs(host));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Store_Wired_But_No_Samples_Yet_Omits_Host()
    {
        using var doc = await GetAsync(); // fresh store from InitializeAsync — table exists, no rows
        Assert.False(doc.RootElement.TryGetProperty("host", out _)); // omit, don't fake zeros
        Assert.Empty(doc.RootElement.GetProperty("traffic").GetProperty("rows").EnumerateArray());
    }

    // ---- no stores at all ---------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task No_Stores_Answers_Without_Host_Creates_No_Files_And_Keeps_Month_Keys()
    {
        var bareDir = Path.Combine(Path.GetTempPath(), $"idnet-dashweb-bare-{Guid.NewGuid():N}");
        Directory.CreateDirectory(bareDir);
        var bare = new WebServer(new WebOptions(0, Token, _registry, _clients)); // Dashboard not wired — exactly a test host without SQLite
        try
        {
            bare.Start();
            using var http = new HttpClient { BaseAddress = new Uri(bare.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token);
            using (var res = await http.GetAsync("/api/dashboard"))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var root = doc.RootElement;
                Assert.Equal(["generatedAtUtc", "traffic"], KeySet(root)); // no host field at all
                var traffic = root.GetProperty("traffic");
                Assert.Equal(DashboardEndpoint.MonthPair(DateTime.Now).Current, traffic.GetProperty("currentMonth").GetString());
                Assert.Empty(traffic.GetProperty("rows").EnumerateArray());
            }

            Assert.Empty(Directory.GetFileSystemEntries(bareDir)); // the endpoint opens nothing on its own — no idnet.db materialized
        }
        finally
        {
            await bare.DisposeAsync();
            Directory.Delete(bareDir, recursive: true);
        }
    }

    // ---- auth ----------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Without_Token_Or_With_Wrong_Token_Is_401()
    {
        using (var anonymous = await _http.GetAsync("/api/dashboard")) // no Authorization header at all
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/dashboard");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "not-the-token");
        using (var wrong = await _http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
            using var doc = JsonDocument.Parse(await wrong.Content.ReadAsStringAsync());
            Assert.Equal("unauthorized", doc.RootElement.GetProperty("error").GetString()); // the standard error envelope
        }
    }

    // Stub admin: the dashboard reads names through IClientAdmin.GetClients at request time; create/revoke stay unused.
    private sealed class StubClientAdmin : IClientAdmin
    {
        public List<ClientRecord> Records { get; } = [];
        public ClientConfig CreateClient(string name, string serverHost) => throw new NotSupportedException();
        public IReadOnlyList<ClientRecord> GetClients() => Records;
        public bool RevokeClient(string clientId) => false;
    }
}
