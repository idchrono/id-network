// The Storage sub-tab of Diagnostics (spec #237 S3): "#/diagnostics/storage" boots straight onto the temporary-files
// panel (the generic diagSub hash plumbing now that "storage" joined DIAG_SUBS), the sub-tab strip switches to it and
// mirrors the hash, and Clean is a confirm-first destructive flow: the kit confirm modal appears, confirming POSTs
// /api/temp/clean once, toasts the freed size and reloads the report — which in the fake is now empty, so the panel
// falls to its empty state with the button off. Cancelling asks again never cleans; booting with no debris shows the
// empty state straight away; a failed load shows a retry prompt instead of a blank panel, and the retry renders the
// report.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const REPORT = {
  totalBytes: 1_331_200,
  totalCount: 2,
  items: [
    { id: "update-downloads", label: "downloaded updates", root: "/tmp", bytes: 1_258_291, count: 1 },
    { id: "settings-tmp", label: "abandoned settings writes", root: "/home/alice/.config/idnet", bytes: 72_909, count: 1 },
  ],
};
const ZEROED = { totalBytes: 0, totalCount: 0, items: [] };

const ok = (body: unknown) => ({ status: 200, ok: true, statusText: "OK", json: async () => body });
const fail = { status: 500, ok: false, statusText: "Internal Server Error", json: async () => ({ error: "boom" }) };

/** stubServer + a temp-aware fetch overlay: GET /api/temp answers the mutable report (or the failure while failGet is
 *  on — the retry affordance is pinned through the real error path), POST /api/temp/clean zeroes it and answers the
 *  clean body — counting presses so the test can pin that the confirm gate really gates the POST, counting GETs and
 *  optionally holding the POST pending so the retry-yields-while-busy rule is pinned too. */
function stubTemp(initial: unknown, clean: unknown) {
  const base = stubServer();
  let report = initial;
  let cleanCalls = 0;
  let gets = 0;
  let failGet = false;
  let hold = false;
  let release: (() => void) | null = null;
  vi.stubGlobal(
    "fetch",
    vi.fn(async (path: string, init?: RequestInit) => {
      if (path === "/api/temp") {
        gets++;
        return failGet ? fail : ok(report);
      }
      if (path === "/api/temp/clean" && init?.method === "POST") {
        cleanCalls++;
        report = ZEROED;
        if (hold) return new Promise<{ status: number }>((resolve) => (release = () => resolve(ok(clean))));
        return ok(clean);
      }
      return base(path, init);
    }),
  );
  return {
    cleanCalls: () => cleanCalls,
    gets: () => gets,
    failGet: (on: boolean) => (failGet = on),
    holdClean: () => (hold = true),
    releaseClean: () => release?.(),
  };
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

async function openStorage(view: Awaited<ReturnType<typeof renderAuthed>>["view"]) {
  act(() => (view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click());
  await settle();
  act(() => (view.container.querySelector('[data-diag-sub="storage"]') as HTMLButtonElement).click());
  await settle();
}

describe("diagnostics → storage (temp files)", () => {
  it("boots straight onto the storage sub-tab from #/diagnostics/storage with the report rendered", async () => {
    stubTemp(REPORT, { freedBytes: 1_331_200, removed: 2, failed: [] });
    history.replaceState(null, "", "#/diagnostics/storage");
    const { view } = await renderAuthed();
    await settle();

    const panel = view.container.querySelector("#diag-panel-storage") as HTMLElement;
    expect(panel.className).not.toContain("hidden");
    expect((view.container.querySelector("#diag-panel-checks") as HTMLElement).className).toContain("hidden");
    expect(location.hash).toBe("#/diagnostics/storage");
    expect(panel.textContent).toContain("downloaded updates");
    expect(panel.textContent).toContain("1.2 MB"); // the row's bytes
    expect(panel.textContent).toContain("1.3 MB"); // the total tile
    expect((view.container.querySelector("#temp-clean") as HTMLButtonElement).disabled).toBe(false);
  });

  it("switches to the panel from the sub-tab strip and mirrors the hash", async () => {
    stubTemp(REPORT, { freedBytes: 1_331_200, removed: 2, failed: [] });
    const { view } = await renderAuthed();
    await openStorage(view);
    expect(location.hash).toBe("#/diagnostics/storage");
    expect(view.container.querySelector("#diag-panel-storage #temp-items")).not.toBeNull();
  });

  it("cleans through the confirm: one POST, a freed-size toast, and the panel reloads empty", async () => {
    const temp = stubTemp(REPORT, { freedBytes: 1_331_200, removed: 2, failed: [] });
    const { view } = await renderAuthed();
    await openStorage(view);
    const panel = view.container.querySelector("#diag-panel-storage") as HTMLElement;

    act(() => (panel.querySelector("#temp-clean") as HTMLButtonElement).click());
    await settle();
    expect(view.container.querySelector("#confirm-message")!.textContent).toContain("abandoned debris");
    expect(temp.cleanCalls()).toBe(0); // the confirm gate stands before any destructive call
    act(() => (view.container.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();

    expect(temp.cleanCalls()).toBe(1);
    expect(view.container.querySelector("#toasts")!.textContent).toContain("1.3 MB freed");
    expect(panel.querySelector("#temp-empty")).not.toBeNull(); // the reloaded zero report renders the empty state
    expect((panel.querySelector("#temp-clean") as HTMLButtonElement).disabled).toBe(true);
  });

  it("a cancelled confirm posts nothing", async () => {
    const temp = stubTemp(REPORT, { freedBytes: 1_331_200, removed: 2, failed: [] });
    const { view } = await renderAuthed();
    await openStorage(view);
    const panel = view.container.querySelector("#diag-panel-storage") as HTMLElement;

    act(() => (panel.querySelector("#temp-clean") as HTMLButtonElement).click());
    await settle();
    act(() => (view.container.querySelector("#confirm-cancel") as HTMLButtonElement).click());
    await settle();

    expect(temp.cleanCalls()).toBe(0);
    expect(view.container.querySelector("#confirm-ok")).toBeNull();
    expect(panel.querySelector("#temp-items")).not.toBeNull(); // nothing changed: the rows still stand
  });

  it("starts empty when the machine left no debris — the button offers nothing", async () => {
    stubTemp(ZEROED, { freedBytes: 0, removed: 0, failed: [] });
    history.replaceState(null, "", "#/diagnostics/storage");
    const { view } = await renderAuthed();
    await settle();

    const panel = view.container.querySelector("#diag-panel-storage") as HTMLElement;
    expect(panel.querySelector("#temp-empty")).not.toBeNull();
    expect(panel.querySelector("#temp-items")).toBeNull();
    expect((panel.querySelector("#temp-clean") as HTMLButtonElement).disabled).toBe(true);
  });

  it("a failed load shows a retry prompt instead of a blank panel, and retry renders the report", async () => {
    const temp = stubTemp(REPORT, { freedBytes: 1_331_200, removed: 2, failed: [] });
    temp.failGet(true); // unreachable host: the first GET throws
    history.replaceState(null, "", "#/diagnostics/storage");
    const { view } = await renderAuthed();
    await settle();

    const panel = view.container.querySelector("#diag-panel-storage") as HTMLElement;
    expect(panel.querySelector("#temp-load-failed")).not.toBeNull(); // the prompt stands where the panel would be
    expect(panel.querySelector("#temp-panel")).toBeNull(); // no half-built card, no Clean to press
    expect(panel.textContent).toContain("could not be read");

    temp.failGet(false); // the host answers again
    act(() => (panel.querySelector("#temp-retry") as HTMLButtonElement).click());
    await settle();

    expect(panel.querySelector("#temp-load-failed")).toBeNull(); // the prompt is gone
    expect(panel.querySelector("#temp-items")).not.toBeNull(); // …and the real report rendered through the retry
  });

  it("retry yields while a clean is in flight — no second inventory GET races the sweep", async () => {
    const temp = stubTemp(REPORT, { freedBytes: 1_331_200, removed: 2, failed: [] });
    history.replaceState(null, "", "#/diagnostics/storage");
    const { view } = await renderAuthed();
    await settle();

    const panel = view.container.querySelector("#diag-panel-storage") as HTMLElement;
    expect(panel.querySelector("#temp-items")).not.toBeNull();
    temp.failGet(true); // from here every reload fails, so a failed one leaves the stale note (with retry) next to the panel

    // a first clean whose POST answers but whose reload fails: the state the race needs — busy can now overlap the note
    act(() => (panel.querySelector("#temp-clean") as HTMLButtonElement).click());
    await settle();
    act(() => (view.container.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    const retry = panel.querySelector("#temp-retry") as HTMLButtonElement;
    expect(retry.disabled).toBe(false); // idle: retry is free to press

    temp.holdClean(); // the second clean's POST hangs — the busy window the retry must respect
    act(() => (panel.querySelector("#temp-clean") as HTMLButtonElement).click());
    await settle();
    act(() => (view.container.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();

    expect(retry.disabled).toBe(true); // retry yields: the in-flight clean owns the next answer
    const getsWhileBusy = temp.gets();
    act(() => retry.click()); // a press is a no-op, not a second GET behind the sweep
    await settle();
    expect(temp.gets()).toBe(getsWhileBusy);

    act(() => temp.releaseClean()); // the POST lands; its reload fails (failGet) — the stale note stays, retry frees again
    await settle();
    expect(panel.querySelector("#temp-load-failed")).not.toBeNull();
    expect((panel.querySelector("#temp-retry") as HTMLButtonElement).disabled).toBe(false);
  });
});
