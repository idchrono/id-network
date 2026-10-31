// Dashboard host-history cache (plan #6 task 04) — pure merge/trim logic behind the store's dashboard slice, kept free
// of React so it is unit-testable. A full GET /api/dashboard?range=Xh replaces the cached history; a delta
// (&since=<last cached tsUtc>) re-sends the possibly still-filling bucket at floor(since) plus newer ones, so cached
// points at or after the first returned bucket are dropped before appending. Trimming mirrors the server's window
// (buckets starting at or after floor(generatedAtUtc − range)) and only ever uses server time — never the client clock.
import type { DashboardHostPoint, DashboardResponse } from "./types";

export type DashboardRange = 1 | 4 | 12;

export const DEFAULT_BUCKET_SECONDS = 60; // DashboardEndpoint.BucketSize — used when a response carries no host block

export interface DashboardCache {
    rangeHours: DashboardRange; // the selected range (default 1)
    history: DashboardHostPoint[]; // oldest→newest minute buckets covering loadedRangeHours
    loadedRangeHours: number | null; // the range the cache was last fully loaded for; null before the first full load
    last: DashboardResponse | null; // the newest response (gauges, traffic, generatedAtUtc)
}

export function emptyDashboardCache(): DashboardCache {
    return { rangeHours: 1, history: [], loadedRangeHours: null, last: null };
}

// Drops points whose bucket starts before floor(generatedAtUtc − rangeHours) — the server's own window start.
export function trimHistory(history: DashboardHostPoint[], generatedAtUtc: string, rangeHours: number, bucketSeconds = DEFAULT_BUCKET_SECONDS): DashboardHostPoint[] {
    const now = Date.parse(generatedAtUtc);
    if (Number.isNaN(now)) return history; // unparseable server time — never guess with the client clock
    const bucketMs = bucketSeconds * 1000;
    const start = now - rangeHours * 3_600_000;
    const cutoff = start - (((start % bucketMs) + bucketMs) % bucketMs);
    const kept = history.filter((p) => Date.parse(p.tsUtc) >= cutoff);
    return kept.length === history.length ? history : kept;
}

// Full load: the response's history replaces the cache, which now covers `rangeHours`.
export function applyFullResponse(cache: DashboardCache, resp: DashboardResponse, rangeHours: number): DashboardCache {
    return { ...cache, history: resp.host?.history ?? [], loadedRangeHours: rangeHours, last: resp };
}

// Delta: replace the cached tail from the first returned bucket on, append the rest, then trim to loadedRangeHours.
// An empty delta (no host block or no points) keeps the history and only updates `last` + trims.
export function applyDeltaResponse(cache: DashboardCache, resp: DashboardResponse): DashboardCache {
    const points = resp.host?.history ?? [];
    let history = cache.history;
    if (points.length > 0) {
        const first = Date.parse(points[0].tsUtc);
        history = [...history.filter((p) => Date.parse(p.tsUtc) < first), ...points];
    }
    if (cache.loadedRangeHours != null) {
        history = trimHistory(history, resp.generatedAtUtc, cache.loadedRangeHours, resp.host?.bucketSeconds ?? DEFAULT_BUCKET_SECONDS);
    }
    return { ...cache, history, last: resp };
}
