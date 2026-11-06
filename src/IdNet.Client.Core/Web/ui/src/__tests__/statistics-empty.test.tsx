// Plan state-to-action (#72) task 05: before any session has ever run, the Statistics page shows a "no sessions yet"
// EmptyState instead of the four "—" tiles — the gate is the cumulative journal (cumulative.sessions === 0 with the
// frame arrived). From cumulative.sessions ≥ 1 on the tiles render as today, "—" included while the tunnel is
// currently down (explained by #st-uptime). StatsStore only counts a session when it ENDS, so the frames below pair
// the journal with what the engine reports: a live first session still reads cumulative.sessions: 0 and keeps its tiles.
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

/** Signs in and opens the Statistics tab — the way a user reaches the page. */
async function openStats(overrides: Record<string, unknown> = {}) {
  stubServer(overrides);
  const { view, es } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="statistics"]') as HTMLButtonElement).click());
  await settle();
  return { c, es };
}

it("no session ever ran: the four tiles give way to a 'no sessions yet' placeholder", async () => {
  const { c } = await openStats({ "/api/stats": IDLE_FRAME });
  for (const id of TILE_IDS) expect(c.querySelector(id)).toBeNull();
  const empty = c.querySelector("#stats-empty");
  expect(empty).not.toBeNull();
  expect(empty!.textContent).toMatch(/no sessions yet/);
  // only the tile grid is replaced: the rates row, cum line and the drops table's own empty state stay as today
  expect(c.querySelector("#st-rx-rate")).not.toBeNull();
  expect(c.querySelector("#cum-line")).not.toBeNull();
  expect(c.querySelector("#drops-empty")).not.toBeNull();
});

it("a session has run: the tiles render as today — '—' values while the tunnel is down", async () => {
  const ran = { ...IDLE_FRAME, cumulative: { ...IDLE_FRAME.cumulative, rxBytes: 4096, txBytes: 2048, rxPackets: 42, txPackets: 40, sessions: 1 } };
  const { c } = await openStats({ "/api/stats": ran });
  expect(c.querySelector("#stats-empty")).toBeNull();
  for (const id of TILE_IDS) expect(c.querySelector(id)!.textContent).toBe("—");
  expect(c.querySelector("#st-uptime")!.textContent).toBe("tunnel down"); // the down state stays explained there
  // plan #74: the all-time journal is a short labelled stack inside the #cum-line anchor — one labelled line per
  // metric, every old value reachable (the wire lines appear only while a session runs, like the old single line).
  const cum = c.querySelector("#cum-line")!;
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

it("the first session is live before the journal counts it: the tiles show its live values", async () => {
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
});
