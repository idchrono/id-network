// The plan #113 D5 single-title rule (recorded on #104): a single-card page names itself ONCE — through the nav — so its card
// carries no inner title heading; a multi-card page keeps its card titles as anchors. Swept over the three single-card pages the
// spec named (Statistics, DNS, Updates) through the real App, plus one multi-card sanity (the Connection card head still titles).
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

async function open(page: "statistics" | "dns" | "updates" | "connection") {
  stubServer();
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector(`[data-page="${page}"]`) as HTMLButtonElement).click());
  await settle();
  return c;
}

const headings = (root: Element) => [...root.querySelectorAll("h1,h2,h3,h4")].map((h) => h.textContent?.trim());

describe("single-title rule (plan #113 D5)", () => {
  it("Statistics: the card head repeats no page name — the nav names the page once, clear stays", async () => {
    const c = await open("statistics");
    const page = c.querySelector("#page-statistics")!;
    expect(headings(page)).not.toContain("Statistics");
    expect(page.querySelector("#stats-clear")).not.toBeNull(); // the head survives for its action
    expect(c.querySelector('[data-page="statistics"]')?.textContent).toContain("Statistics"); // the screen's single render
  });

  it("DNS: no inner title; the apply badge rides the head with save", async () => {
    const c = await open("dns");
    const page = c.querySelector("#page-dns")!;
    expect(headings(page)).not.toContain("DNS"); // the dim subtitle sentence still mentions DNS in prose — that is not a heading
    const head = page.querySelector("#dns-card > .net-head")!;
    expect(head.querySelector('[data-apply="next-connect"]')).not.toBeNull(); // the badge left the title, it did not leave the head
    expect(head.querySelector("#save-dns")).not.toBeNull();
    expect(c.querySelector('[data-page="dns"]')?.textContent).toContain("DNS");
  });

  it("Updates: the title-only head is gone; the summary state line and the inner head survive", async () => {
    const c = await open("updates");
    const card = c.querySelector("#updates-card")!;
    expect(card.querySelector(":scope > .net-head")).toBeNull();
    expect(headings(card)).not.toContain("Updates");
    expect(card.querySelector("summary")).not.toBeNull(); // "updates: …" state summary opens the card
    expect(card.querySelector("#run-update")).not.toBeNull(); // the inner title-less head with check/update kept
    expect(c.querySelector('[data-page="updates"]')?.textContent).toContain("Updates");
  });

  it("multi-card sanity: the Connection page keeps its card head title as an anchor", async () => {
    const c = await open("connection");
    expect(headings(c.querySelector("#page-connection")!)).toContain("Connection");
  });
});
