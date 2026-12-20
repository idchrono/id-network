// The plan #113 D5 single-title rule (recorded on #104): a single-card page names itself ONCE — through the nav — so its card
// carries no inner title heading; a multi-card page keeps its card titles as anchors. Plan #124 reshaped who counts as what:
// Updates is a card on the multi-card Connection page (its head stays anchor), the statistics and logs surfaces are
// Diagnostics sub-tabs (the sub-tab strip names each once, no heading repeats) — swept here through the real App, plus the
// Connection multi-card sanity (its card head still titles) and the Traffic page's single-title posture (#358 retired the
// Local network card that used to anchor a second title there).
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

/** Opens one of the four pages; subTab picks the Diagnostics panel (plan #124 sub-tab). */
async function open(page: "connection" | "diagnostics", subTab?: "stats" | "logs") {
  stubServer();
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector(`[data-page="${page}"]`) as HTMLButtonElement).click());
  if (subTab) act(() => (c.querySelector(`[data-diag-sub="${subTab}"]`) as HTMLButtonElement).click());
  await settle();
  return c;
}

const headings = (root: Element) => [...root.querySelectorAll("h1,h2,h3,h4")].map((h) => h.textContent?.trim());

describe("single-title rule (plan #113 D5; shape per plan #124)", () => {
  it("Statistics sub-tab: no heading repeats the panel name — the sub-tab strip names it once, clear stays", async () => {
    const c = await open("diagnostics", "stats");
    const page = c.querySelector("#page-statistics")!;
    expect(headings(page)).not.toContain("Statistics");
    expect(page.querySelector("#stats-clear")).not.toBeNull(); // the head survives for its action
    expect(c.querySelector('[data-diag-sub="stats"]')?.textContent).toBe("Statistics"); // the screen's single render…
    expect(c.querySelector('[data-page="diagnostics"]')?.textContent).toContain("Diagnostics"); // …and the nav names the page once
  });

  it("Traffic page: one page title and the rules table is the whole page — the Local network card is gone (spec #358)", async () => {
    stubServer({ "/api/routing": { rules: [] } });
    const { view } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelector("h2")?.textContent).toBe("Traffic");
    expect(headings(page)).not.toContain("Local network"); // the card's anchor title left with the card (#358)
    expect(page.querySelectorAll(".apply-badge")).toHaveLength(1); // the table's ONE on-save badge — the card's next-connect badge left with it
    expect(page.querySelector("#save-traffic-rules")).not.toBeNull(); // the table's one save bar is the page's only save
  });

  it("Updates panel on Connection: one inline Install, no disclosure/summary and no modal", async () => {
    stubServer({ "/api/update": { state: "update-available", version: "2.0", latestVersion: "2.0", staged: true, stagedBytes: 1024 } });
    const { view } = await renderAuthed();
    const card = view.container.querySelector("#updates-card")!;
    expect(card.querySelector("summary")).toBeNull();
    expect(headings(card)).toContain("Updates");
    expect(card.querySelector("#run-update")?.textContent).toBe("Install");
  });

  it("Logs sub-tab: the card carries no title heading — the sub-tab strip names it once", async () => {
    const c = await open("diagnostics", "logs");
    expect(c.querySelector('[data-diag-sub="logs"]')?.textContent).toBe("Logs"); // the single render
    expect(headings(c.querySelector("#page-logs")!)).not.toContain("Logs");
  });

  it("four-tab nav: each screen names itself once in the strip — Traffic and Devices included", async () => {
    const c = await open("connection");
    const labels = [...c.querySelectorAll(".tab-bar button")].map((b) => b.textContent?.replace(/•|new/g, "").trim());
    expect(labels).toEqual(["Connection", "Traffic", "Devices", "Diagnostics"]); // #351: Profiles retired, #352: DNS retired
    expect(c.querySelector("#page-connection .tab-bar")).toBeNull(); // the strip is the shell's, not a page's — the page's own anchor is its card title
    expect(headings(c.querySelector("#page-connection")!)).toContain("Connection settings"); // multi-card sanity: the settings card still titles
  });
});
