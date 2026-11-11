// The update offer is visible from EVERY tab (plan 71-silent-state-traps task 05), driven through the real App against fakeServer's
// /api/update mirror: an update-available snapshot puts a "new" badge on the Connection nav item — the tab the UpdatesCard
// sits on since plan #124 — in BOTH NavBar forms: the strip button and the compact ☰ sheet — while up-to-date and error snapshots never do; an SSE "update" frame flips the badge live off the
// refetch it triggers. And with an offer standing the summary row carries no apply control at all (plan #90 correction —
// the summary-row CTA is gone); applying goes through the details-head #run-update, which POSTs /api/update/run.
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";
import type { UpdateResponse } from "../types";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const OFFER: UpdateResponse = { state: "update-available", version: "2.0", currentVersion: "1.0", latestVersion: "2.0", autoUpdate: false };
const CURRENT: UpdateResponse = { state: "up-to-date", currentVersion: "1.0", autoUpdate: false };
const FAILED: UpdateResponse = { state: "error", error: "download failed — hash mismatch", currentVersion: "1.0", autoUpdate: false };

const badgeIn = (root: ParentNode, item: string) => root.querySelector<HTMLElement>(`[data-page="${item}"] .badge`);
const openSheet = (root: HTMLElement) => act(() => (root.querySelector("header .page-menu-toggle") as HTMLButtonElement).click());

describe("update-available: nav badge + the single details-head apply button", () => {
  it("an update-available snapshot badges the Connection item in the strip AND in the ☰ sheet — no other item badges", async () => {
    stubServer({ "/api/update": OFFER });
    const { view } = await renderAuthed();
    const root = view.container;

    expect(badgeIn(root, "connection")?.textContent).toBe("new");
    expect(badgeIn(root, "connection")?.title).toContain("update available");
    expect(root.querySelector(".tab-bar .badge:not(.accent)")).toBeNull(); // no other item carries a badge
    expect(badgeIn(root, "routing")).toBeNull();

    openSheet(root);
    expect(root.querySelector('[data-menu-page="connection"] .badge')?.textContent).toBe("new");
    expect(root.querySelector('[data-menu-page="routing"] .badge')).toBeNull();
  });

  it("up to date: no badge in either form, and the summary row stays as before", async () => {
    stubServer({ "/api/update": CURRENT });
    const { view } = await renderAuthed();
    const root = view.container;

    expect(badgeIn(root, "connection")).toBeNull();
    openSheet(root);
    expect(root.querySelector('[data-menu-page="connection"] .badge')).toBeNull();
    // plan #90 correction: the summary row is state text only — no button rides it, offer or not
    expect(root.querySelectorAll("#updates-card details summary button").length).toBe(0);
    expect(root.querySelector("#updates-card details summary")?.textContent).toBe("updates: up to date");
  });

  it("an error snapshot (last run failed) does not badge — only an offer stands", async () => {
    stubServer({ "/api/update": FAILED });
    const { view } = await renderAuthed();
    expect(badgeIn(view.container, "connection")).toBeNull();
  });

  it("the SSE update frame flips the badge live: refetch answers offer → badge; answers up-to-date → gone", async () => {
    const snapshot: UpdateResponse = { ...CURRENT }; // mutated in place — the stub answers GET /api/update from this very object
    stubServer({ "/api/update": snapshot });
    const { view, es } = await renderAuthed();
    const root = view.container;
    expect(badgeIn(root, "connection")).toBeNull();

    act(() => Object.assign(snapshot, { state: "update-available", version: "2.0", latestVersion: "2.0" }));
    act(() => es.emit("update", null)); // plan update-push-on-publish: the frame bumps updateRev — the card refetches now, no 10 s poll wait
    await settle();
    expect(badgeIn(root, "connection")?.textContent).toBe("new");
    openSheet(root);
    expect(root.querySelector('[data-menu-page="connection"] .badge')).not.toBeNull();
    act(() => (root.querySelector(".page-menu-backdrop") as HTMLElement).click());

    act(() => Object.assign(snapshot, { state: "up-to-date" }));
    act(() => es.emit("update", null));
    await settle();
    expect(badgeIn(root, "connection")).toBeNull(); // a withdrawn offer clears the badge too
  });

  it("offer + collapsed card: no apply control in the summary row; expanding reveals #run-update, whose click POSTs /api/update/run", async () => {
    const fetchMock = stubServer({ "/api/update": OFFER });
    const { view } = await renderAuthed();
    const root = view.container;

    const details = root.querySelector("#updates-card details") as HTMLDetailsElement;
    expect(details.open).toBe(false); // the card collapsed by default — nobody expanded it
    expect(details.querySelector("summary button")).toBeNull(); // plan #90 correction: the summary row carries no apply control

    act(() => {
      details.open = true;
    });
    const run = details.querySelector("#run-update") as HTMLButtonElement;
    expect(run).not.toBeNull(); // the apply button sits in the details head
    expect(run.textContent).toBe("update");

    fireEvent.click(run);
    await waitFor(() =>
      expect(fetchMock.mock.calls.some(([path, init]) => path === "/api/update/run" && init?.method === "POST")).toBe(true),
    );
  });
});
