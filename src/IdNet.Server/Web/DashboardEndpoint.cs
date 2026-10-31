using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using IdNet.Server.Metrics;
using IdNet.Storage;

namespace IdNet.Server.Web;

/// <summary>The dashboard's read handles (plan sqlite-storage-and-server-dashboard task 09) — ONE optional
/// <see cref="WebOptions"/> param instead of two so WebOptions stays tidy. Program.cs constructs it once where both
/// stores are already built and passes each through exactly as it degraded them: an unopenable store simply arrives
/// null and its half of the answer degrades (traffic rows empty, host block omitted), never an error.
/// <see cref="DataDir"/> is the server data dir whose mount supplies the live disk-path figure.</summary>
public sealed record DashboardSources(MetricsStore? Traffic, HostSampleStore? Samples, string? DataDir);

/// <summary>The admin Dashboard feed (plan sqlite-storage-and-server-dashboard task 09): GET /api/dashboard answers
/// <c>{ generatedAtUtc, host?, traffic }</c>. Wire shape (camelCase like every other /api route, nulls omitted per the
/// shared contract): <c>host</c> = { cpuPct, ramUsedBytes, ramTotalBytes, diskFreeBytes, diskTotalBytes, diskPath,
/// loadAvg[], history: [{ tsUtc, cpuPct, ramUsedBytes }] } from <see cref="HostSampleStore.Recent"/>'s last-24 h window
/// — latest row for the gauges, oldest→newest rows for sparklines; when no samples exist (or no store) the WHOLE host
/// block is OMITTED, never faked with zeros. Because host_samples persists only ts/cpu/ram/disk-bytes, the two figures
/// it cannot carry — <c>diskPath</c> and <c>loadAvg</c> — are read LIVE per request through a fresh
/// <see cref="HostMetricsSampler"/> on the data dir (that sampler never throws; an unsupported OS just yields nulls →
/// fields omitted).<para/>
/// <c>traffic</c> = { currentMonth, previousMonth, rows[] }: month keys are "yyyy-MM" computed in SERVER LOCAL time
/// (the bucketing convention of the writer, see <see cref="MetricsStore"/>), and this endpoint merely SELECTS those two
/// strings — entries written near a midnight/month boundary land by their stored <c>month</c>, which is exactly why
/// December rolls to ("2025-12", "2025-11") style pairs via <see cref="MonthPair"/> rather than any timestamp math.
/// Rows union every node id present in either month (ordered by nodeIdHex); the missing side zeroes all four counters.
/// Device names resolve AT READ TIME from <see cref="WebOptions.Clients"/> (same source as ClientsEndpoints' merge), so
/// renaming a device never rewrites history; an unknown node id simply carries no name (null-omitted). Auth exactly
/// like every other /api route.</summary>
internal static class DashboardEndpoint
{
    /// <summary>The sparkline feed window — well inside the store's 7-day retention, sized for the SPA's day view.</summary>
    internal static readonly TimeSpan HistoryWindow = TimeSpan.FromHours(24);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/dashboard", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var (current, previous) = MonthPair(DateTime.Now); // SERVER LOCAL: the writer's bucketing convention
            return ApiResults.Ok(ctx, new
            {
                generatedAtUtc = IsoUtc(DateTime.UtcNow),
                host = BuildHost(o.Dashboard), // null → property omitted entirely (WhenWritingNull)
                traffic = BuildTraffic(o, current, previous),
            });
        });
    }

    /// <summary>The two month keys the dashboard reports for an instant of server-local time: the containing month and
    /// its predecessor. AddMonths on a first-of-month date handles the December→January rollover (year decrement) with
    /// no special case; pure function so tests pin the boundary directly.</summary>
    internal static (string Current, string Previous) MonthPair(DateTime nowLocal)
    {
        var firstOfMonth = new DateTime(nowLocal.Year, nowLocal.Month, 1);
        return (MonthKey(firstOfMonth), MonthKey(firstOfMonth.AddMonths(-1)));
    }

    private static string MonthKey(DateTime firstOfMonth) => firstOfMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>The host gauges + history from the samples store's recent window; null (= whole block omitted) when no
    /// store is wired or the window holds no rows. Latest row wins the gauge fields; diskPath/loadAvg ride a live
    /// sampler read because persisted rows do not carry them.</summary>
    private static object? BuildHost(DashboardSources? src)
    {
        if (src?.Samples is not { } store)
        {
            return null; // no store → nothing honest to say about this host
        }

        var recent = store.Recent(HistoryWindow); // oldest → newest by contract
        if (recent.Count == 0)
        {
            return null; // no samples yet — omit rather than fake zeros
        }

        var latest = recent[^1];
        string? diskPath = null;
        double[]? loadAvg = null;
        if (src.DataDir is { Length: > 0 } dataDir)
        {
            var live = new HostMetricsSampler(dataDir).Sample(); // never throws; unsupported OS / unreadable proc → all-null here
            diskPath = live.DiskPath;
            loadAvg = live.LoadAvg is { } la ? [.. la] : null;
        }

        return new
        {
            cpuPct = latest.CpuPct,
            ramUsedBytes = latest.RamUsedBytes,
            ramTotalBytes = latest.RamTotalBytes,
            diskFreeBytes = latest.DiskFreeBytes,
            diskTotalBytes = latest.DiskTotalBytes,
            diskPath,
            loadAvg,
            history = recent.Select(s => new { tsUtc = IsoUtc(s.TimestampUtc), cpuPct = s.CpuPct, ramUsedBytes = s.RamUsedBytes }).ToArray(),
        };
    }

    /// <summary>Per-node current/previous-month traffic from the rollup store. No store → empty rows with valid month
    /// keys (the SPA renders "no data" rather than an error). Names come from the client records at read time.</summary>
    private static object BuildTraffic(WebOptions o, string current, string previous)
    {
        var byNode = new SortedDictionary<string, (MetricsStore.TrafficRow? Cur, MetricsStore.TrafficRow? Prev)>(StringComparer.Ordinal);
        if (o.Dashboard?.Traffic is { } store)
        {
            foreach (var (month, rows) in store.GetTrafficByMonths(new[] { current, previous }))
            {
                foreach (var row in rows)
                {
                    byNode.TryGetValue(row.NodeId, out var slot);
                    slot = month == current ? (row, slot.Prev) : (slot.Cur, row);
                    byNode[row.NodeId] = slot;
                }
            }
        }

        // Read-time name resolution (renames never rewrite history): nodeIdHex → configured name, same source as GET /api/clients.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in o.Clients.GetClients())
        {
            if (!string.IsNullOrEmpty(c.NodeIdHex))
            {
                names[c.NodeIdHex] = c.Name;
            }
        }

        return new
        {
            currentMonth = current,
            previousMonth = previous,
            rows = byNode.Select(kv => new
            {
                nodeIdHex = kv.Key,
                name = names.TryGetValue(kv.Key, out var n) ? n : null, // unknown id → omitted
                current = Side(kv.Value.Cur),
                previous = Side(kv.Value.Prev),
            }).ToArray(),
        };
    }

    /// <summary>One month's four counters for a node; an absent side zeroes all of them (the row exists because the
    /// OTHER month had traffic).</summary>
    private static object Side(MetricsStore.TrafficRow? row) => new
    {
        txBytes = row?.Tx ?? 0L,
        rxBytes = row?.Rx ?? 0L,
        exitTxBytes = row?.ExitTx ?? 0L,
        exitRxBytes = row?.ExitRx ?? 0L,
    };

    // Canonical UTC ISO timestamp form — byte-for-byte the logs endpoints' convention.
    private static string IsoUtc(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
