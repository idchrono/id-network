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
/// <see cref="DataDir"/> is the server data dir whose mount supplies the live disk-path figure. <see cref="Clock"/> is
/// "now" (UTC) for the host range window and <c>generatedAtUtc</c> (null = wall clock) — a seam so tests pin window
/// membership against seeded samples instead of the real time.</summary>
public sealed record DashboardSources(MetricsStore? Traffic, HostSampleStore? Samples, string? DataDir, Func<DateTime>? Clock = null);

/// <summary>The admin Dashboard feed (plan sqlite-storage-and-server-dashboard task 09): GET /api/dashboard answers
/// <c>{ generatedAtUtc, host?, traffic }</c>. Wire shape (camelCase like every other /api route, nulls omitted per the
/// shared contract): <c>host</c> = { cpuPct, ramUsedBytes, ramTotalBytes, swapUsedBytes, swapTotalBytes, diskFreeBytes,
/// diskTotalBytes, diskPath, loadAvg[], rangeHours, bucketSeconds, history: [{ tsUtc, cpuPct, cpuMaxPct, ramUsedBytes,
/// swapUsedBytes }] } (plan #6, swap: plan #8).<para/>
/// Query <c>range</c> ∈ {1h, 4h, 12h} (absent → 1h; anything else → 400 "bad range") selects the window
/// [now − range, now]; optional <c>since</c> (ISO-8601, naive = UTC; malformed → 400 "bad since") asks for a delta.
/// <c>history</c> is <see cref="HostSampleStore.Buckets"/> at <see cref="BucketSize"/> (1 min) from
/// <c>max(floorMinute(since ?? windowStart), floorMinute(windowStart))</c>, oldest→newest: <c>tsUtc</c> = bucket start,
/// <c>cpuPct</c>/<c>ramUsedBytes</c>/<c>swapUsedBytes</c> = bucket averages, <c>cpuMaxPct</c> = bucket peak. A client re-polling with
/// <c>since</c> = its last bucket's tsUtc gets that (possibly still filling) bucket re-sent plus newer ones; a
/// <c>since</c> older than the window is clamped to the window start. The gauges come from the newest RAW sample
/// (<see cref="HostSampleStore.Latest"/>), not a bucket average; when there is no store, no sample, or the newest sample
/// predates the window, the WHOLE host block is OMITTED, never faked with zeros — a delta with nothing newer keeps
/// <c>host</c> with <c>history: []</c>. Because host_samples persists only ts/cpu/ram/swap/disk-bytes, the two figures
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
    /// <summary>The selectable history windows (query <c>range</c>) in hours — all well inside the store's 7-day
    /// retention. An absent <c>range</c> means <see cref="DefaultRange"/>.</summary>
    internal static readonly IReadOnlyDictionary<string, int> RangeHours = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["1h"] = 1,
        ["4h"] = 4,
        ["12h"] = 12,
    };

    internal const string DefaultRange = "1h";

    /// <summary>History bucket size: one point per minute (twelve raw 5 s samples), 60–720 points per range.</summary>
    internal static readonly TimeSpan BucketSize = TimeSpan.FromMinutes(1);

    public static void Map(WebApplication app, WebOptions o)
    {
        app.MapGet("/api/dashboard", (HttpContext ctx) =>
        {
            if (!ApiResults.Authorized(ctx, o.Token))
            {
                return ApiResults.Err(ctx, "unauthorized", StatusCodes.Status401Unauthorized);
            }

            var rangeKey = ctx.Request.Query.TryGetValue("range", out var rawRange) ? rawRange.ToString() : DefaultRange;
            if (!RangeHours.TryGetValue(rangeKey, out var rangeHours))
            {
                return ApiResults.Err(ctx, "bad range", StatusCodes.Status400BadRequest);
            }

            DateTime? since = null;
            if (ctx.Request.Query.TryGetValue("since", out var rawSince))
            {
                if (!DateTime.TryParse(rawSince.ToString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    return ApiResults.Err(ctx, "bad since", StatusCodes.Status400BadRequest);
                }

                since = parsed;
            }

            var nowUtc = o.Dashboard?.Clock?.Invoke() ?? DateTime.UtcNow;
            var (current, previous) = MonthPair(DateTime.Now); // SERVER LOCAL: the writer's bucketing convention
            return ApiResults.Ok(ctx, new
            {
                generatedAtUtc = IsoUtc(nowUtc),
                host = BuildHost(o.Dashboard, nowUtc, rangeHours, since), // null → property omitted entirely (WhenWritingNull)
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

    /// <summary>The host gauges + minute-bucket history for the requested range; null (= whole block omitted) when no
    /// store is wired, no sample exists, or the newest sample predates the window. Gauges come from the newest raw row;
    /// diskPath/loadAvg ride a live sampler read because persisted rows do not carry them.</summary>
    private static object? BuildHost(DashboardSources? src, DateTime nowUtc, int rangeHours, DateTime? sinceUtc)
    {
        if (src?.Samples is not { } store)
        {
            return null; // no store → nothing honest to say about this host
        }

        var windowStart = nowUtc - TimeSpan.FromHours(rangeHours);
        if (store.Latest() is not { } latest || latest.TimestampUtc < windowStart)
        {
            return null; // no sample in the window — omit rather than fake zeros
        }

        var windowFloor = FloorToBucket(windowStart);
        var sinceFloor = FloorToBucket(sinceUtc ?? windowStart);
        var from = sinceFloor > windowFloor ? sinceFloor : windowFloor; // a since older than the window is clamped to it
        var history = store.Buckets(from, BucketSize); // oldest → newest by contract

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
            swapUsedBytes = latest.SwapUsedBytes,
            swapTotalBytes = latest.SwapTotalBytes,
            diskFreeBytes = latest.DiskFreeBytes,
            diskTotalBytes = latest.DiskTotalBytes,
            diskPath,
            loadAvg,
            rangeHours,
            bucketSeconds = (int)BucketSize.TotalSeconds,
            history = history.Select(b => new
            {
                tsUtc = IsoUtc(b.StartUtc),
                cpuPct = b.CpuAvgPct,
                cpuMaxPct = b.CpuMaxPct,
                ramUsedBytes = b.RamUsedAvgBytes is { } ram ? (long?)Math.Round(ram) : null,
                swapUsedBytes = b.SwapUsedAvgBytes is { } swap ? (long?)Math.Round(swap) : null,
            }).ToArray(),
        };
    }

    // Floors a UTC instant to the start of its history bucket (UTC-epoch aligned, same as HostSampleStore.Buckets).
    private static DateTime FloorToBucket(DateTime utc) => new(utc.Ticks - (utc.Ticks % BucketSize.Ticks), DateTimeKind.Utc);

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
