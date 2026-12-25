// The Diagnostics page (plan diagnostics-doctor-page task 08): the finished report renders as a layer-grouped checklist with
// pass/warn/fail/skip chips and hint lines ONLY under failures; before the first run GET /api/diag/last answers {never:true}
// and the page shows its empty prompt. Clicking Run disables the button for the whole in-flight POST while "diag-progress" SSE
// frames flip per-check statuses live; and a run started ELSEWHERE (the CLI) still drives the same disabled+spinner state from
// its progress frames alone, resolving once a poll of GET /api/diag/last sees the finished report's new runId.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const REPORT = {
  runId: "r1",
  startedUtc: "2026-10-27T10:00:00Z",
  durationMs: 3456,
  layers: [
    { layer: "server", checks: [{ id: "server-tcp", layer: "server", title: "Server reachable", status: "pass", detail: "rtt 12 ms", hint: null, durationMs: 12 }] },
    {
      layer: "dns",
      checks: [
        { id: "mesh-dns", layer: "dns", title: "Mesh DNS", status: "warn", detail: "peer name stale", hint: "must not render on warn", durationMs: 8 },
        { id: "doh-reachability", layer: "dns", title: "DoH reachability", status: "fail", detail: "timed out after 5 s", hint: "provider blocked via tunnel — check the exit path", durationMs: 5000 },
      ],
    },
    { layer: "gatewayEgress", checks: [{ id: "gateway-egress", layer: "gatewayEgress", title: "Gateway egress", status: "skip", detail: "skipped — blocked by failed gate 'doh-reachability'", hint: null, durationMs: 0 }] },
  ],
};

const REPORT2 = { ...REPORT, runId: "r2", layers: [{ layer: "health", checks: [{ id: "data-plane-health", layer: "health", title: "Data plane health", status: "pass", detail: "rx growing", hint: null, durationMs: 3 }] }] };

const ok = (body: unknown) => ({ status: 200, ok: true, statusText: "OK", json: async () => body });

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

async function openDiagnostics(view: Awaited<ReturnType<typeof renderAuthed>>["view"]) {
  act(() => (view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click());
  await settle();
}

/** stubServer + a diag-aware fetch overlay: GET /api/diag/last answers `state.last` (read per request), POST /api/diag/run
 *  hangs until releaseRun() answers it with REPORT2. Mutate `.state` between awaits to move the server's answer. */
function stubDiag(state: { last: unknown }) {
  const base = stubServer();
  let releaseRun!: (res: unknown) => void;
  vi.stubGlobal("fetch", vi.fn(async (path: string, init?: RequestInit) => {
    if (path === "/api/diag/run" && (init?.method ?? "GET") === "POST") return new Promise((res) => (releaseRun = res));
    if (path === "/api/diag/last") return ok(state.last);
    return base(path, init); // the canned bootstrap endpoints, untouched
  }));
  return { state, releaseRun: () => act(async () => void releaseRun(ok(REPORT2))) };
}

describe("diagnostics page", () => {
  it("renders the cached report grouped by layer with color-coded chips and hints only under failures", async () => {
    stubServer({ "/api/diag/last": REPORT });
    const { view } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;

    expect([...root.querySelectorAll(".diag-layer h3")].map((h) => h.textContent)).toEqual(["Server", "DNS", "Gateway egress"]);
    expect(root.querySelectorAll(".diag-row").length).toBe(4);
    expect([...root.querySelectorAll(".diag-row .badge")].map((b) => b.textContent)).toEqual(["pass", "warn", "fail", "skip"]);
    const toneOf = (status: string) => [...root.querySelectorAll(".badge")].find((b) => b.textContent === status)?.className; // kit Badge tones replaced the .diag-* colour classes (plan #66 P3)
    expect(toneOf("pass")).toContain("accent");
    expect(toneOf("warn")).toContain("warn");
    expect(toneOf("fail")).toContain("err");
    expect(toneOf("skip")).toBe("badge"); // neutral — the base class alone

    // hint lines appear ONLY on fail rows — the seeded warn row carries one and must not show it
    const hints = [...root.querySelectorAll(".result-hint")];
    expect(hints.length).toBe(1);
    expect(hints[0].textContent).toContain("provider blocked via tunnel");
    expect(root.querySelector("#diag-empty")).toBeNull();
    expect(root.querySelector("#diag-footer")?.textContent).toContain("3.5 s"); // total duration footer
  });

  it("empty before the first run; Run disables the button while in flight, flips checks live from SSE frames, renders the report when it lands", async () => {
    const dyn = stubDiag({ last: { never: true } });
    const { view, es } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;
    expect(root.querySelector("#diag-empty")).not.toBeNull(); // {never:true} → prompt, no checklist

    const btn = root.querySelector("#diag-run") as HTMLButtonElement;
    act(() => btn.click());
    expect(btn.disabled).toBe(true); // disabled for the whole in-flight POST…
    expect(btn.textContent).toContain("running");

    act(() => es.emit("diag-progress", { checkId: "server-tcp", status: "pass" })); // …with per-check statuses flipping live as frames land
    expect([...root.querySelectorAll("#diag-live .badge")].map((b) => b.textContent)).toEqual(["pass"]);
    expect(btn.disabled).toBe(true);

    await dyn.releaseRun(); // POST answers with the full report
    await settle();
    expect(root.querySelectorAll(".diag-row").length).toBe(1); // REPORT2's single health check
    expect(root.querySelector("#diag-live")).toBeNull();
    expect((root.querySelector("#diag-run") as HTMLButtonElement).disabled).toBe(false); // re-armed
  });

  it("a run started elsewhere (SSE progress only) disables Run and resolves when GET /api/diag/last shows the finished report", async () => {
    const dyn = stubDiag({ last: REPORT }); // a previous report stands rendered while the foreign run progresses
    const { view, es } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;
    const btn = root.querySelector("#diag-run") as HTMLButtonElement;
    expect(btn.disabled).toBe(false);

    act(() => es.emit("diag-progress", { runId: "r2", checkId: "server-tcp", status: "warn" })); // another initiator — this tab never POSTed; its runId differs from the rendered r1, so the frame is a FOREIGN run's (#459)
    expect(btn.disabled).toBe(true); // …still flips to the running+spinner state
    expect(root.querySelector("#diag-run .spinner")).not.toBeNull();

    dyn.state.last = REPORT2; // the foreign run finishes → LastReport gains a new runId
    await act(async () => void (await new Promise((r) => setTimeout(r, 1400)))); // past the page's 1 s completion poll
    expect([...root.querySelectorAll(".diag-row .badge")].map((b) => b.textContent)).toEqual(["pass"]); // REPORT2 rendered
    expect((root.querySelector("#diag-run") as HTMLButtonElement).disabled).toBe(false);
  });

  it("a late progress frame of the page's own run leaves Run enabled", async () => {
    // Issue #459: the host pushes progress frames fire-and-forget behind a per-connection lock, so the LAST frame of the page's
    // own run can reach the browser AFTER the POST answer — on a frame without the run id it was taken for a foreign run and
    // locked Run (plus its 60 s watcher) for a minute. The frame carries the run's id; the store drops it once the report is rendered.
    const dyn = stubDiag({ last: { never: true } });
    const { view, es } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;
    const btn = root.querySelector("#diag-run") as HTMLButtonElement;

    act(() => btn.click()); // this tab's own run
    await dyn.releaseRun(); // the POST answers REPORT2 (runId r2) → the report renders
    await settle();
    expect(btn.disabled).toBe(false);

    act(() => es.emit("diag-progress", { runId: "r2", checkId: "server-tcp", status: "pass" })); // the run's LAST frame lands after the answer
    expect((root.querySelector("#diag-run") as HTMLButtonElement).disabled).toBe(false); // Run stays enabled — no "running…", no spinner
    expect(root.querySelector("#diag-run .spinner")).toBeNull();
    expect(root.querySelector("#diag-run")!.textContent).not.toContain("running");
    expect([...root.querySelectorAll(".diag-row .badge")].map((b) => b.textContent)).toEqual(["pass"]); // REPORT2 still stands, un-overlaid
  });
});

// plan #124 collapsed the tabs: Diagnostics grew a sub-tab strip — checks (the doctor above), statistics and logs panels,
// all mounted, switched via #/diagnostics/<sub>. These cases pin the panel-side mechanics: the logs console mounts LAZILY
// on its sub's first visibility (no /api/logs request while checks shows), survives switches without a remount, and the
describe("diagnostics sub-tabs (plan #124)", () => {
  const logsCalls = (m: ReturnType<typeof stubServer>) => m.mock.calls.map(([u]) => String(u)).filter((u) => u.split("?")[0] === "/api/logs");

  it("the logs console mounts lazily on the logs sub's first visibility and survives sub-tab switches", async () => {
    const fetchMock = stubServer({ "/api/logs": { lines: "" } });
    history.replaceState(null, "", "/#/diagnostics"); // the page opens on checks — the console must stay cold
    const { view } = await renderAuthed();
    await settle();
    const root = view.container;
    expect(logsCalls(fetchMock)).toHaveLength(0); // no boot fetch while checks shows…
    expect(root.querySelector('[data-diag-panel="logs"] .log-console')).toBeNull(); // …and the console isn't even mounted

    act(() => (root.querySelector('[data-diag-sub="logs"]') as HTMLButtonElement).click());
    await settle();
    expect(logsCalls(fetchMock)).toHaveLength(1); // first visibility boots exactly one load…
    expect(root.querySelector('[data-diag-panel="logs"] .log-console')).not.toBeNull();
    expect(root.querySelector('[data-diag-panel="checks"]')!.classList.contains("hidden")).toBe(true); // exactly one visible panel

    fireEvent.change(root.querySelector(".log-console-q")!, { target: { value: "draft" } }); // a component-local draft…
    act(() => (root.querySelector('[data-diag-sub="checks"]') as HTMLButtonElement).click());
    act(() => (root.querySelector('[data-diag-sub="logs"]') as HTMLButtonElement).click());
    await settle();
    expect(logsCalls(fetchMock)).toHaveLength(1); // switching never remounts or refetches…
    expect((root.querySelector(".log-console-q") as HTMLInputElement).value).toBe("draft"); // …the state rode through the switches
  });


});

// The "download report" action (spec #99): the report as shown, saved as JSON — bridge first, and this jsdom run is a
// browser (no __IDNET_NATIVE__), so downloadBlob resolves false and the anchor path must produce
// idnet-diagnostics-<stamp>.json carrying exactly the rendered report. Captured the way the capture-export tests
// capture theirs: anchor-click spy + createObjectURL stub (jsdom ships no object URLs; the Blob reads back via FileReader).
describe("diagnostics report download (spec #99)", () => {
  afterEach(() => {
    vi.restoreAllMocks(); // the anchor-click spy
    delete (URL as unknown as Record<string, unknown>).createObjectURL; // …and the object-URL stubs
    delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
  });

  function stubDownload() {
    let downloadName = "";
    let saved: Blob | null = null;
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      downloadName = this.download;
    });
    (URL as unknown as Record<string, unknown>).createObjectURL = vi.fn((b: Blob) => {
      saved = b;
      return "blob:captured";
    });
    (URL as unknown as Record<string, unknown>).revokeObjectURL = vi.fn();
    return {
      name: () => downloadName,
      text: () =>
        new Promise<string>((resolve, reject) => {
          const fr = new FileReader();
          fr.onload = () => resolve(String(fr.result));
          fr.onerror = () => reject(fr.error);
          fr.readAsText(saved!);
        }),
    };
  }

  it("download report anchors idnet-diagnostics-<stamp>.json whose bytes parse back to the rendered report", async () => {
    stubServer({ "/api/diag/last": REPORT }); // the finished-report fixture the checklist test already seeds
    const { view } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;
    const dl = stubDownload();
    fireEvent.click(root.querySelector("#diag-download")!);
    await settle(); // the handler awaits downloadBlob's false before the anchor click fires

    expect(dl.name()).toMatch(/^idnet-diagnostics-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-\d{3}Z\.json$/); // the kit LogManagement's stamp shape
    expect(JSON.parse(await dl.text())).toEqual(REPORT); // the bytes ARE the report the checklist shows
    expect((URL as unknown as { revokeObjectURL: ReturnType<typeof vi.fn> }).revokeObjectURL).toHaveBeenCalledWith("blob:captured"); // no object URL leaks
  });

  it("no download button before any report; present once the report renders", async () => {
    const dyn = stubDiag({ last: { never: true } });
    const { view } = await renderAuthed();
    await openDiagnostics(view);
    const root = view.container.querySelector("#page-diagnostics") as HTMLElement;
    expect(root.querySelector("#diag-empty")).not.toBeNull();
    expect(root.querySelector("#diag-download")).toBeNull(); // nothing to save yet — the action is simply absent

    act(() => (root.querySelector("#diag-run") as HTMLButtonElement).click());
    await dyn.releaseRun(); // POST answers REPORT2 → the checklist renders
    await settle();
    const btn = root.querySelector("#diag-download") as HTMLButtonElement;
    expect(btn).not.toBeNull(); // a report now stands → download appears, armed
    expect(btn.disabled).toBe(false);
  });
});
