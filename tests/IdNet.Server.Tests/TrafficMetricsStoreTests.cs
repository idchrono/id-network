using IdNet.Core.Coordination;
using IdNet.Server.Metrics;
using IdNet.Storage;

namespace IdNet.Tests;

/// <summary>The monthly traffic rollup store (<see cref="MetricsStore"/>, plan sqlite-storage-and-server-dashboard
/// task 07): AddDelta UPSERT accumulation on a repeated (node, month) key, separate rows per month, the months-list
/// query bucketing rows and omitting empty months, and values surviving a store reopen (restart proof). Shares the
/// SqliteLogStore temp-dir discipline: fresh file per test under a GUID directory.</summary>
public class TrafficMetricsStoreTests : IDisposable
{
    private readonly string _dir;

    public TrafficMetricsStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-traffic-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true); // includes -wal/-shm siblings once connections are pooled-closed.
        }
        catch (IOException)
        {
            // Best-effort temp cleanup; a locked leftover file is not a test failure.
        }
    }

    private MetricsStore OpenStore() => new(Path.Combine(_dir, "idnet.db"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void AddDelta_Twice_Same_Month_And_Node_Sums_Every_Column()
    {
        var store = OpenStore();
        store.AddDelta("node-a", "2026-10", 100, 200, 30, 40);
        store.AddDelta("node-a", "2026-10", 5, 6, 7, 8);

        var rows = store.GetTrafficByMonths(["2026-10"])["2026-10"];
        var row = Assert.Single(rows);
        Assert.Equal(new MetricsStore.TrafficRow("node-a", "2026-10", 105, 206, 37, 48), row);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Different_Months_And_Nodes_Get_Separate_Rows_Bucketed_By_The_Query()
    {
        var store = OpenStore();
        store.AddDelta("node-a", "2026-10", 1, 1, 0, 0);
        store.AddDelta("node-a", "2026-11", 10, 10, 10, 10); // same node, next month → its own row
        store.AddDelta("node-b", "2026-10", 2, 2, 2, 2);      // same month, other node → its own row

        var oct = store.GetTrafficByMonths(["2026-10"])["2026-10"];
        Assert.Equal(2, oct.Count); // ordered by node_id
        Assert.Equal("node-a", oct[0].NodeId);
        Assert.Equal("node-b", oct[1].NodeId);

        var nov = store.GetTrafficByMonths(["2026-11"]);
        Assert.Equal(10L, Assert.Single(nov["2026-11"]).Tx);

        // Months list drives the query: unlisted months stay invisible, empty-list asks nothing and runs no query.
        Assert.False(store.GetTrafficByMonths(["2026-10"]).ContainsKey("2026-11"));
        Assert.Empty(store.GetTrafficByMonths([]));
        Assert.Empty(store.GetTrafficByMonths(["1999-01"])); // month with no rows is absent from the buckets
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Values_Survive_Store_Reopen() // restart proof — the whole point of persisting the ledger
    {
        var path = Path.Combine(_dir, "idnet.db");
        new MetricsStore(path).AddDelta("node-x", "2026-09", 1_000_000, 2_000_000, 33, 44);

        var reopened = new MetricsStore(path); // fresh instance over the same file (own connection)
        reopened.AddDelta("node-x", "2026-09", 1, 1, 1, 1); // accumulation continues across the restart
        var row = Assert.Single(reopened.GetTrafficByMonths(["2026-09"])["2026-09"]);
        Assert.Equal(1_000_001L, row.Tx);
        Assert.Equal(2_000_001L, row.Rx);
        Assert.Equal(34L, row.ExitTx);
        Assert.Equal(45L, row.ExitRx);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Shares_One_Database_File_With_The_Log_Store() // Program wires both onto <data>/idnet.db — disjoint tables must coexist
    {
        var path = Path.Combine(_dir, "idnet.db");
        var logs = new SqliteLogStore(path);
        var traffic = new MetricsStore(path);

        logs.Write(new Core.Logging.LogEntry(DateTime.UtcNow, Core.Logging.LogLevel.Info, "hello"));
        traffic.AddDelta("node-s", "2026-10", 7, 7, 0, 0);

        Assert.NotEmpty(logs.Query());
        Assert.Equal(7L, Assert.Single(traffic.GetTrafficByMonths(["2026-10"])["2026-10"]).Tx);
    }
}

/// <summary><see cref="TrafficPersister"/> (task 07): Flush hands ledger deltas to the store under the current server
/// local month and is idempotent when idle; Dispose flushes what remains; cancelling the lifetime token final-flushes
/// inside the loop task. Failure-path restore semantics of the ledger itself are covered in
/// <see cref="TrafficLedgerTests.Restore_Hands_Failed_Writes_Back_To_The_Next_Take"/>.</summary>
public class TrafficPersisterTests : IDisposable
{
    private readonly string _dir;

    public TrafficPersisterTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "idnet-traffic-persister-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Flush_Persists_Under_Current_Local_Month_And_Idle_Flush_Changes_Nothing()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new MetricsStore(path);
        var ledger = new TrafficLedger();
        using var persister = new TrafficPersister(ledger, store);

        persister.Flush(); // idle: must not even touch the database — no rows appear
        Assert.Empty(store.GetTrafficByMonths([CurrentLocalMonth()]));

        var node = Convert.ToHexString(new byte[] { 0xAB, 0xCD }).ToLowerInvariant() + new string('0', 28); // any hex id ≥8 bytes works cold-side
        ledger.SetMember(node, present: true, gateway: false);
        ledger.Tap(Convert.FromHexString(node), Convert.FromHexString(node), 123); // self-directed frame still taps tx+rx symmetrically

        persister.Flush();
        var row = Assert.Single(store.GetTrafficByMonths([CurrentLocalMonth()])[CurrentLocalMonth()]);
        Assert.Equal(node, row.NodeId);
        Assert.Equal(123L, row.Tx);
        Assert.Equal(123L, row.Rx);

        persister.Flush(); // nothing pending → same single unchanged row
        row = Assert.Single(store.GetTrafficByMonths([CurrentLocalMonth()])[CurrentLocalMonth()]);
        Assert.Equal(123L, row.Tx);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dispose_Flushes_Pending_Deltas()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new MetricsStore(path);
        var ledger = new TrafficLedger();
        using (var persister = new TrafficPersister(ledger, store))
        {
            ledger.Tap(new byte[16], new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, 55);
            // no explicit Flush — Dispose must drain.
        }

        var rows = store.GetTrafficByMonths([CurrentLocalMonth()]).SelectMany(kv => kv.Value).ToList();
        var dst = Assert.Single(rows, r => r.NodeId == Convert.ToHexString(new byte[] { 1 }).PadRight(32, '0').ToLowerInvariant());
        Assert.Equal(55L, dst.Rx);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cancelling_The_Lifetime_Token_Final_Flushes_From_Inside_The_Loop()
    {
        var path = Path.Combine(_dir, "idnet.db");
        var store = new MetricsStore(path);
        var ledger = new TrafficLedger();
        using var persister = new TrafficPersister(ledger, store, cadence: TimeSpan.FromHours(1)); // the tick itself will never fire

        using var cts = new CancellationTokenSource();
        var loop = persister.Start(cts.Token);
        ledger.Tap(new byte[16], new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, 777);
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(5)); // final drain ran on cancellation…

        var rows = store.GetTrafficByMonths([CurrentLocalMonth()]).SelectMany(kv => kv.Value).ToList();
        Assert.Contains(rows, r => r.NodeId == Convert.ToHexString(new byte[] { 2 }).PadRight(32, '0').ToLowerInvariant() && r.Rx == 777L);
    }

    private static string CurrentLocalMonth() => DateTime.Now.ToString("yyyy-MM");
}
