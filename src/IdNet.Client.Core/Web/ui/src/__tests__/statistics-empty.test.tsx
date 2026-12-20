// Plan state-to-action (#72) task 05 + plan #113 D2: before any session has ever run, the Statistics page shows a "no sessions
// yet" EmptyState — the gate is the cumulative journal (cumulative.sessions === 0 with the frame arrived). The live ↓/↑ rate
// left the screen with #113 D2 (the hero's #hero-rates owns it — no #st-rx-rate/#st-tx-rate in ANY state): the page opens with
// totals — a live session's tiles above the lifetime journal, while a down tunnel opens with the journal itself (the four "—"
// session tiles render no more; "tunnel down" is explained by #st-uptime). StatsStore only counts a session when it ENDS, so
// the frames below pair the journal with what the engine reports: a live FIRST session still reads cumulative.sessions: 0 and
// keeps its tiles.
import { act, cleanup } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

// A realistic idle GET /api/stats: StatsStore's zeroed journal, no live session, no drops.
const IDLE_FRAME = { rxBps: 0, txBps: 0, cumulative: { rxBytes: 0, txBytes: 0, rxPackets: 0, txPackets: 0, sessions: 0, controlDrops: 0, drops: {} }, drops: [] };
const TILE_IDS = ["#st-rx-bytes", "#st-tx-bytes", "#st-rx-pkts", "#st-tx-pkts"];

/** plan #113 D2: the live rates are hero-only — this screen renders no rate nodes in any state. */
function expectNoRates(c: HTMLElement) {
  expect(c.querySelector("#st-rx-rate")).toBeNull();
  expect(c.querySelector("#st-tx-rate")).toBeNull();
}

/** Signs in and opens the Statistics sub-panel of Diagnostics — the way a user reaches it since plan #124. */
async function openStats(overrides: Record<string, unknown> = {}) {
  stubServer(overrides);
  const { view, es } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click());
  act(() => (c.querySelector('[data-diag-sub="stats"]') as HTMLButtonElement).click());
  await settle();
  return { c, es };
}

it("no session ever ran: the four tiles give way to a 'no sessions yet' placeholder", async () => {
  const { c } = await openStats({ "/api/stats": IDLE_FRAME });
  for (const id of TILE_IDS) expect(c.querySelector(id)).toBeNull();
  const empty = c.querySelector("#stats-empty");
  expect(empty).not.toBeNull();
  expect(empty!.textContent).toMatch(/no sessions yet/);
  // only the opener is replaced: the uptime row, the lifetime stack and the drops table's own empty state stay as today
  expectNoRates(c);
  expect(c.querySelector("#st-uptime")).not.toBeNull();
  expect(c.querySelector("#cum-line")).not.toBeNull();
  expect(c.querySelector("#drops-empty")).not.toBeNull();
});

it("the tunnel is down: the lifetime stack opens the page — no dash tiles, no rates (plan #113 D2)", async () => {
  const ran = { ...IDLE_FRAME, cumulative: { ...IDLE_FRAME.cumulative, rxBytes: 4096, txBytes: 2048, rxPackets: 42, txPackets: 40, sessions: 1 } };
  const { c } = await openStats({ "/api/stats": ran });
  expect(c.querySelector("#stats-empty")).toBeNull(); // the journal ran — the never-ran placeholder is gone
  for (const id of TILE_IDS) expect(c.querySelector(id)).toBeNull(); // the session is over: dashes explained nothing
  expectNoRates(c);
  expect(c.querySelector("#st-uptime")!.textContent).toBe("tunnel down"); // the down state stays explained there
  // plan #74: the all-time journal is a short labelled stack inside the #cum-line anchor — one labelled line per
  // metric, every old value reachable; since #113 D2 it is the page's opener while down (its only render).
  const cum = c.querySelector("#cum-line")!;
  expect(c.querySelectorAll("#cum-line")).toHaveLength(1);
  const rows = [...cum.querySelectorAll(":scope > div")];
  expect(rows.map((d) => d.textContent)).toEqual([
    "all-time ↓ 4.0 KB",
    "all-time ↑ 2.0 KB",
    "all-time packets 82",
    "sessions 1",
    "control drops 0",
    "lost (local) 0",
  ]);
});

it("#361: 'lost (local)' sums the REMAINING drop counters — the stale accessBlocked key is ignored", async () => {
  // The counter left the wire shape with the per-peer access rules: a frame still carrying an old accessBlocked key
  // (or any frame without one) must sum only the counters that remain — 2+3+4+5+6+7+8 = 35, not 35+99.
  const frame = {
    ...IDLE_FRAME,
    cumulative: { ...IDLE_FRAME.cumulative, sessions: 1, drops: { noPeer: 2, noExit: 3, unroutable: 4, queueOverflow: 5, rxAuthFailed: 6, staleSessions: 7, spoofedSource: 8, accessBlocked: 99 } },
  };
  const { c } = await openStats({ "/api/stats": frame });
  const cum = c.querySelector("#cum-line")!;
  const rows = [...cum.querySelectorAll(":scope > div")].map((d) => d.textContent);
  expect(rows).toContain("lost (local) 35");
});

it("a session is live: its totals open the page above the journal; uptime rides the rate's old row", async () => {
  const { c, es } = await openStats({ "/api/stats": IDLE_FRAME });
  expect(c.querySelector("#stats-empty")).not.toBeNull(); // sanity: placeholder while idle
  const session = { uptimeSec: 7, rxBytes: 4096, txBytes: 2048, rxPackets: 42, txPackets: 40 };
  act(() => es.emit("stats", { rxBps: 100, txBps: 50, session, cumulative: IDLE_FRAME.cumulative }));
  expect(c.querySelector("#stats-empty")).toBeNull();
  expect(c.querySelector("#st-rx-bytes")!.textContent).toBe("4.0 KB");
  expect(c.querySelector("#st-tx-bytes")!.textContent).toBe("2.0 KB");
  expect(c.querySelector("#st-rx-pkts")!.textContent).toBe("42");
  expect(c.querySelector("#st-tx-pkts")!.textContent).toBe("40");
  expect(c.querySelector("#st-uptime")!.textContent).toMatch(/^up /);
  expectNoRates(c);
  // the opener rule: session totals first, the lifetime journal below, every value rendered once
  const grid = c.querySelector(".stats-grid")!;
  const cum = c.querySelector("#cum-line")!;
  expect(grid.compareDocumentPosition(cum) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  expect(c.querySelectorAll("#cum-line")).toHaveLength(1);
});
