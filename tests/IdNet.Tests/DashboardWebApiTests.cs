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
/// happens at WRITE — the endpoint just selects the stored "yyyy-MM" strings); the host block built from HostSampleStore.Recent's latest row +
/// oldest→newest history with null metrics omitted per point and out-of-window rows excluded; the no-store case answering 200 WITHOUT a host
/// field, empty rows and zero storage files created; auth enforced like every other /api route (401 without/with-a-wrong token).</summary>
public class DashboardWebApiTests : IAsyncLifetime
{
    private const string Token = "dashboard-web-test-token";

    // Fixed fake "now" for the samples store: Recent()'s 24 h window must be evaluated against the SEED base, not the
    // wall clock — otherwise every row ages out of the window as real time passes and this file rots within a day.
    private static readonly DateTime FakeNowUtc = new(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly InMemoryNetworkRegistry _registry = new();
    private readonly StubClientAdmin _clients = new();
    private string _dataDir = null!;
    private MetricsStore _metrics = null!;
    private HostSampleStore _samples = null!;
    private WebServer _web = null!;
    private HttpClient _http = null!;

    public Task InitializeAsync()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"idnet-dashweb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);
        _metrics = new MetricsStore(Path.Combine(_dataDir, "idnet.db"));
        _samples = new HostSampleStore(Path.Combine(_dataDir, "idnet.db"), () => FakeNowUtc);
        _web = new WebServer(new WebOptions(0, Token, _registry, _clients, Dashboard: new DashboardSources(_metrics, _samples, _dataDir)));
        _web.Start();
        _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(30) };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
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

    private static string[] KeySet(JsonElement el) => el.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    // ---- traffic rows ---------------------------------------------------------------------------------------------

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task Host_Block_Uses_Latest_Sample_Plus_Oldest_First_History_Window()
    {
        var t = FakeNowUtc; // store runs on the same fake clock (see field) → window membership is deterministic forever
        _samples.Insert(new HostSampleStore.Sample(t.AddHours(-25), 9.9, 9999, 99999, 9, 9));      // outside the 24 h window → excluded
        _samples.Insert(new HostSampleStore.Sample(t.AddHours(-3), null, 2000, 4000, null, null)); // mid row: cpu/disk unread this tick
        _samples.Insert(new HostSampleStore.Sample(t.AddHours(-1), 42.5, 3000, 4000, 7000, 10000));// latest → drives the gauges

        using var doc = await GetAsync();
        var root = doc.RootElement;
        Assert.Equal(["generatedAtUtc", "host", "traffic"], KeySet(root));
        var host = root.GetProperty("host");

        Assert.Equal(42.5, host.GetProperty("cpuPct").GetDouble()); // LATEST sample wins the gauge fields…
        Assert.Equal(3000, host.GetProperty("ramUsedBytes").GetInt64());
        Assert.Equal(4000, host.GetProperty("ramTotalBytes").GetInt64());
        Assert.Equal(7000, host.GetProperty("diskFreeBytes").GetInt64());
        Assert.Equal(10000, host.GetProperty("diskTotalBytes").GetInt64());
        if (host.TryGetProperty("loadAvg", out var load)) // live /proc read — environment-dependent presence, shape-pinned when present
        {
            Assert.Equal(3, load.GetArrayLength());
        }

        var history = host.GetProperty("history").EnumerateArray().ToArray(); // window rows only, oldest → newest for sparklines
        Assert.Equal(2, history.Length);
        Assert.Equal("2026-10-30T09:00:00.000Z", history[0].GetProperty("tsUtc").GetString());
        Assert.Equal(["ramUsedBytes", "tsUtc"], KeySet(history[0])); // a point carries tsUtc/cpuPct/ramUsedBytes — the null cpu is omitted, never zeroed
        Assert.Equal(2000, history[0].GetProperty("ramUsedBytes").GetInt64());
        Assert.Equal("2026-10-30T11:00:00.000Z", history[1].GetProperty("tsUtc").GetString());
        Assert.Equal(["cpuPct", "ramUsedBytes", "tsUtc"], KeySet(history[1]));
        Assert.Equal(42.5, history[1].GetProperty("cpuPct").GetDouble());
    }

    [Fact]
    public async Task Store_Wired_But_No_Samples_Yet_Omits_Host()
    {
        using var doc = await GetAsync(); // fresh store from InitializeAsync — table exists, no rows
        Assert.False(doc.RootElement.TryGetProperty("host", out _)); // omit, don't fake zeros
        Assert.Empty(doc.RootElement.GetProperty("traffic").GetProperty("rows").EnumerateArray());
    }

    // ---- no stores at all ---------------------------------------------------------------------------------------------

    [Fact]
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

    [Fact]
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
