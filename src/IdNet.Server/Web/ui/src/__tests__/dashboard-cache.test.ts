// Pure dashboard history merge (plan #6 task 04): full replace, delta tail-replace + append, server-time trim, empty delta.
import { describe, expect, it } from "vitest";
import { applyDeltaResponse, applyFullResponse, emptyDashboardCache, trimHistory } from "../dashboardCache";
import type { DashboardCache } from "../dashboardCache";
import type { DashboardHostPoint, DashboardResponse } from "../types";

const TRAFFIC = { currentMonth: "2026-01", previousMonth: "2025-12", rows: [] };

const pt = (hhmm: string, cpuPct = 1): DashboardHostPoint => ({ tsUtc: `2026-01-15T${hhmm}:00.000Z`, cpuPct, cpuMaxPct: cpuPct * 2, ramUsedBytes: 1000 });

function resp(generatedAtUtc: string, history: DashboardHostPoint[] | null, rangeHours = 1): DashboardResponse {
    return {
        generatedAtUtc,
        host: history == null ? undefined : { cpuPct: 5, ramUsedBytes: 1, ramTotalBytes: 2, diskFreeBytes: 3, diskTotalBytes: 4, rangeHours, bucketSeconds: 60, history },
        traffic: TRAFFIC,
    };
}

const ts = (c: DashboardCache) => c.history.map((p) => p.tsUtc.slice(11, 16));

describe("dashboard cache: full", () => {
    it("replaces history and records the loaded range", () => {
        const before: DashboardCache = { ...emptyDashboardCache(), rangeHours: 4, history: [pt("09:00"), pt("09:01")], loadedRangeHours: 1 };
        const r = resp("2026-01-15T12:00:30.000Z", [pt("11:59"), pt("12:00")], 4);
        const after = applyFullResponse(before, r, 4);
        expect(ts(after)).toEqual(["11:59", "12:00"]);
        expect(after.loadedRangeHours).toBe(4);
        expect(after.rangeHours).toBe(4); // selection untouched
        expect(after.last).toBe(r);
    });

    it("a full response without a host block empties the history", () => {
        const after = applyFullResponse({ ...emptyDashboardCache(), history: [pt("11:00")] }, resp("2026-01-15T12:00:00.000Z", null), 1);
        expect(after.history).toEqual([]);
        expect(after.loadedRangeHours).toBe(1);
    });
});

describe("dashboard cache: delta", () => {
    const loaded: DashboardCache = { ...emptyDashboardCache(), history: [pt("11:57"), pt("11:58"), pt("11:59", 3)], loadedRangeHours: 1 };

    it("replaces the last (partial) bucket and appends newer ones", () => {
        const after = applyDeltaResponse(loaded, resp("2026-01-15T12:01:10.000Z", [pt("11:59", 7), pt("12:00"), pt("12:01")]));
        expect(ts(after)).toEqual(["11:57", "11:58", "11:59", "12:00", "12:01"]);
        expect(after.history[2].cpuPct).toBe(7); // the re-sent bucket's fresh average wins over the cached partial one
        expect(after.history.filter((p) => p.tsUtc.endsWith("11:59:00.000Z"))).toHaveLength(1); // no duplicate bucket
    });

    it("drops every cached point at or after the first returned bucket", () => {
        const after = applyDeltaResponse(loaded, resp("2026-01-15T12:00:10.000Z", [pt("11:58", 9)]));
        expect(ts(after)).toEqual(["11:57", "11:58"]);
        expect(after.history[1].cpuPct).toBe(9);
    });

    it("trims points older than generatedAtUtc − loadedRangeHours (server time, bucket-floored)", () => {
        const cache: DashboardCache = { ...emptyDashboardCache(), history: [pt("10:59"), pt("11:00"), pt("11:01"), pt("11:59")], loadedRangeHours: 1 };
        // window start 12:00:30 − 1 h = 11:00:30 → floor 11:00: 10:59 goes, 11:00 (partly in window, server still sends it) stays
        const after = applyDeltaResponse(cache, resp("2026-01-15T12:00:30.000Z", [pt("11:59"), pt("12:00")]));
        expect(ts(after)).toEqual(["11:00", "11:01", "11:59", "12:00"]);
    });

    it("trims against loadedRangeHours, not the (narrower) selected range", () => {
        const cache: DashboardCache = { rangeHours: 1, history: [pt("07:59"), pt("08:30"), pt("11:59")], loadedRangeHours: 4, last: null };
        const after = applyDeltaResponse(cache, resp("2026-01-15T12:00:00.000Z", [pt("12:00")], 4));
        expect(ts(after)).toEqual(["08:30", "11:59", "12:00"]); // kept window is [08:00, now] — 08:30 survives though older than 1 h
        expect(after.rangeHours).toBe(1);
    });

    it("an empty delta leaves the history intact apart from the trim and updates last", () => {
        const r = resp("2026-01-15T12:00:00.000Z", []);
        const after = applyDeltaResponse(loaded, r);
        expect(ts(after)).toEqual(["11:57", "11:58", "11:59"]);
        expect(after.last).toBe(r);

        const noHost = resp("2026-01-15T12:58:30.000Z", null); // host omitted: nothing in the window → still just trim
        const trimmed = applyDeltaResponse(loaded, noHost);
        expect(ts(trimmed)).toEqual(["11:58", "11:59"]); // window start 11:58:30 → floor 11:58
        expect(trimmed.last).toBe(noHost);
    });

    it("never trims before a full load (loadedRangeHours null)", () => {
        const cache: DashboardCache = { ...emptyDashboardCache(), history: [pt("01:00")] };
        expect(ts(applyDeltaResponse(cache, resp("2026-01-15T12:00:00.000Z", [])))).toEqual(["01:00"]);
    });
});

describe("trimHistory", () => {
    it("returns the same array when nothing is dropped and ignores an unparseable server time", () => {
        const h = [pt("11:30"), pt("11:45")];
        expect(trimHistory(h, "2026-01-15T12:00:00.000Z", 1)).toBe(h);
        expect(trimHistory(h, "garbage", 0)).toBe(h);
    });
});
