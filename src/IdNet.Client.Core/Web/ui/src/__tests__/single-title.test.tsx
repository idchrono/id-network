// The plan #113 D5 single-title rule (recorded on #104): a single-card page names itself ONCE — through the nav — so its card
// carries no inner title heading; a multi-card page keeps its card titles as anchors. Plan #124 reshaped who counts as what:
// DNS and Updates are cards on the multi-card Connection page (their heads stay anchors), the statistics and logs surfaces are
// Diagnostics sub-tabs (the sub-tab strip names each once, no heading repeats) — swept here through the real App, plus the
// Connection multi-card sanity (its card head still titles).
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

  it("DNS card on Connection: no inner title; the apply badge rides the head with save", async () => {
    const c = await open("connection");
    const card = c.querySelector("#dns-card")!;
    expect(c.querySelector("#page-connection")!.contains(card)).toBe(true); // plan #124: the card rides the Connection page
    expect(headings(card)).not.toContain("DNS"); // the dim subtitle sentence still mentions DNS in prose — that is not a heading
    const head = card.querySelector(":scope > .net-head")!;
    expect(head.querySelector('[data-apply="next-connect"]')).not.toBeNull(); // the badge left the title, it did not leave the head
    expect(head.querySelector("#save-dns")).not.toBeNull();
  });

  it("Updates card on Connection: the title-only head is gone; the summary state line and the inner head survive", async () => {
    const c = await open("connection");
    const card = c.querySelector("#updates-card")!;
    expect(card.querySelector(":scope > .net-head")).toBeNull();
    expect(headings(card)).not.toContain("Updates");
    expect(card.querySelector("summary")).not.toBeNull(); // "updates: …" state summary opens the card
    expect(card.querySelector("#run-update")).not.toBeNull(); // the inner title-less head with check/update kept
  });

  it("Logs sub-tab: the card carries no title heading — the sub-tab strip names it once", async () => {
    const c = await open("diagnostics", "logs");
    expect(c.querySelector('[data-diag-sub="logs"]')?.textContent).toBe("Logs"); // the single render
    expect(headings(c.querySelector("#page-logs")!)).not.toContain("Logs");
  });

  it("four-tab nav: each screen names itself once in the strip — Traffic and Devices included", async () => {
    const c = await open("connection");
    const labels = [...c.querySelectorAll(".tab-bar button")].map((b) => b.textContent?.replace(/•|new/g, "").trim());
    expect(labels).toEqual(["Connection", "Traffic", "Devices", "Diagnostics"]); // no "DNS"/"Updates"/"Statistics"/"Logs" tab remains
    expect(c.querySelector("#page-connection .tab-bar")).toBeNull(); // the strip is the shell's, not a page's — the page's own anchor is its card title
    expect(headings(c.querySelector("#page-connection")!)).toContain("Connection"); // multi-card sanity: the card head still titles
  });
});
