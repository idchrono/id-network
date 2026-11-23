// Diagnostics → Route trace (spec #300): on a desktop host (/api/state.platform.routeTrace true) "#/diagnostics/trace"
// boots onto the trace panel — URL field, Test, the "app rules are not evaluated" line and the empty prompt. Test POSTs
// /api/diag/trace with the typed URL; while it is in flight the button is disabled with a spinner and the SSE
// "trace-progress" frames flip the step list live; the answer renders the verdict, the hop path and the report download —
// ghost on ok, primary on a problem (whose problems are listed) — and the download pulls GET /api/diag/trace/report with
// the Bearer header under the server's filename. A 409 refusal shows its text where the result would be. On Android
// (routeTrace false) the sub-tab does not exist and a "#/diagnostics/trace" bookmark lands on the checklist.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const DESKTOP = { name: "Linux", localExit: true, apps: true, routeTrace: true };
const ANDROID = { name: "Android", localExit: false, apps: true, routeTrace: false, routeTraceReason: "route trace is desktop-only" };
const frame = (platform: object) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform });

const HOPS_OK = [
  { kind: "device", label: "this device", status: "pass", detail: "udp transport · dns dns-forwarding" },
  { kind: "dns", label: "forwarder https://dns.example/dns-query", status: "pass", detail: "example.com → 203.0.113.10" },
  { kind: "layer", label: "tunnel", status: "pass", detail: "engine saw 4 out / 3 in" },
  { kind: "rule", label: "row #1 → frankfurt", status: "pass" },
  { kind: "exit", label: "frankfurt", status: "pass", detail: "frankfurt (row #1)" },
  { kind: "destination", label: "example.com:443", status: "pass", detail: "HTTP 200 in 80 ms" },
];
const TRACE_OK = {
  traceId: "t1",
  startedUtc: "2026-11-23T10:00:00Z",
  durationMs: 120,
  target: { scheme: "https", host: "example.com", port: 443, path: "/", display: "https://example.com:443/" },
  session: { dnsMode: "dns-forwarding", transport: "udp", policyFingerprintBefore: "ab", policyFingerprintAfter: "ab" },
  dns: { resolver: "forwarder", answeredBy: "https://dns.example/dns-query", fromCache: false, durationMs: 9, addresses: ["203.0.113.10"], probedAddress: "203.0.113.10", observedDomains: ["example.com"] },
  predicted: { layer: "tunnel", action: "gateway", source: "row", rowIndex: 0, nodeId: "gw1", nodeName: "frankfurt", steps: [{ rowIndex: 0, what: "gateway gw1", outcome: "gateway gw1 chosen" }] },
  observed: { seenByEngine: true, verdict: "peer", nodeId: "gw1", nodeName: "frankfurt", packetsOut: 4, packetsIn: 3 },
  probe: { connectMs: 12, tlsMs: 30, httpStatus: 200, totalMs: 80 },
  hops: HOPS_OK,
  verdict: { status: "ok", problems: [] },
};
const MISMATCH = "predicted frankfurt (row #1), engine sent via amsterdam (tail: anchor or first available)";
const TRACE_PROBLEM = {
  ...TRACE_OK,
  traceId: "t2",
  observed: { ...TRACE_OK.observed, nodeId: "gw2", nodeName: "amsterdam" },
  hops: [...HOPS_OK.slice(0, 4), { kind: "exit", label: "amsterdam", status: "fail", detail: "predicted frankfurt, engine sent via amsterdam" }, HOPS_OK[5]],
  verdict: { status: "problem", problems: [MISMATCH] },
};

const json = (status: number, body: unknown) => ({ status, ok: status < 400, statusText: String(status), json: async () => body });

/** stubServer on the given host + a trace-aware overlay: POST /api/diag/trace answers `answer` (or stays pending until
 *  release() when held — the in-flight window), GET /api/diag/trace/report answers a Markdown attachment. */
function stubTrace(platform: object, answer: { status: number; body: unknown }) {
  const base = stubServer({ "/api/state": frame(platform) });
  const posts: string[] = [];
  let hold = false;
  let release: (() => void) | null = null;
  const fetchMock = vi.fn(async (path: string, init?: RequestInit) => {
    if (path === "/api/diag/trace" && init?.method === "POST") {
      posts.push(String(init.body));
      const res = json(answer.status, answer.body);
      if (hold) return new Promise((resolve) => (release = () => resolve(res)));
      return res;
    }
    if (path === "/api/diag/trace/report") {
      return {
        status: 200,
        ok: true,
        statusText: "OK",
        headers: new Headers({ "Content-Disposition": 'attachment; filename="idnet-trace-20261123T100000Z.md"' }),
        blob: async () => new Blob(["# idnet route trace\n"], { type: "text/markdown" }),
        json: async () => ({}),
      };
    }
    return base(path, init);
  });
  vi.stubGlobal("fetch", fetchMock);
  return { fetchMock, posts, hold: () => (hold = true), release: () => release?.() };
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  delete (URL as unknown as Record<string, unknown>).createObjectURL;
  delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
  history.replaceState(null, "", "/");
});

async function bootTrace() {
  history.replaceState(null, "", "#/diagnostics/trace");
  const r = await renderAuthed();
  await settle();
  return r;
}

async function runTrace(view: Awaited<ReturnType<typeof renderAuthed>>["view"], url: string) {
  const input = view.container.querySelector("#trace-url") as HTMLInputElement;
  fireEvent.change(input, { target: { value: url } });
  act(() => (view.container.querySelector("#trace-run") as HTMLButtonElement).click());
}

describe("diagnostics → route trace (spec #300)", () => {
  it("boots onto the trace sub-tab from #/diagnostics/trace with the field, Test and the no-app-identity line", async () => {
    stubTrace(DESKTOP, { status: 200, body: TRACE_OK });
    const { view } = await bootTrace();
    const root = view.container;

    expect(root.querySelector("#subtab-trace")!.textContent).toBe("Route trace");
    const subs = [...root.querySelectorAll("[data-diag-sub]")].map((b) => b.getAttribute("data-diag-sub"));
    expect(subs.indexOf("trace")).toBe(subs.indexOf("checks") + 1); // right after the checklist
    const panel = root.querySelector("#diag-panel-trace") as HTMLElement;
    expect(panel.className).not.toContain("hidden");
    expect((root.querySelector("#diag-panel-checks") as HTMLElement).className).toContain("hidden");
    expect(location.hash).toBe("#/diagnostics/trace");
    expect(panel.querySelector("#trace-url")).not.toBeNull();
    expect((panel.querySelector("#trace-run") as HTMLButtonElement).disabled).toBe(true); // nothing typed yet
    expect(panel.querySelector("#trace-no-app")!.textContent).toBe("app rules are not evaluated — the probe has no app identity");
    expect(panel.querySelector("#trace-empty")).not.toBeNull();
    expect(panel.querySelector("#trace-download")).toBeNull(); // no trace, nothing to download
  });

  it("Test POSTs the URL, shows the running state with live SSE steps, then the ok verdict, path and a ghost download", async () => {
    const t = stubTrace(DESKTOP, { status: 200, body: TRACE_OK });
    t.hold();
    const { view, es } = await bootTrace();
    const panel = view.container.querySelector("#diag-panel-trace") as HTMLElement;

    await runTrace(view, "https://example.com/");
    await settle();
    expect(t.posts).toEqual([JSON.stringify({ url: "https://example.com/" })]);
    const btn = panel.querySelector("#trace-run") as HTMLButtonElement;
    expect(btn.disabled).toBe(true);
    expect(btn.querySelector(".spinner")).not.toBeNull();

    act(() => es.emit("trace-progress", { step: "dns", status: "pass" }));
    act(() => es.emit("trace-progress", { step: "route", status: "running" }));
    act(() => es.emit("trace-progress", { step: "bogus", status: "pass" })); // an unknown step is dropped
    const steps = () => [...panel.querySelectorAll("#trace-progress [data-hop-kind]")].map((li) => `${li.getAttribute("data-hop-kind")}:${li.getAttribute("data-hop-status")}`);
    expect(steps()).toEqual(["dns:pass", "route:running", "probe:pending", "verdict:pending"]);

    act(() => t.release());
    await settle();
    expect(btn.disabled).toBe(false);
    expect(panel.querySelector("#trace-progress")).toBeNull();
    expect(panel.querySelector("#trace-verdict")!.textContent).toContain("ok");
    expect(panel.querySelector("#trace-problems")).toBeNull();
    expect([...panel.querySelectorAll("#trace-path [data-hop-kind]")].map((li) => li.getAttribute("data-hop-kind"))).toEqual(["device", "dns", "layer", "rule", "exit", "destination"]);
    expect(panel.querySelector("#trace-path")!.textContent).toContain("row #1 → frankfurt");
    const dl = panel.querySelector("#trace-download") as HTMLButtonElement;
    expect(dl.textContent).toContain("download report (.md)");
    expect(dl.className).toContain("ghost");
  });

  it("a problem lists its problems, makes the download primary, and the download saves the server's report", async () => {
    const t = stubTrace(DESKTOP, { status: 200, body: TRACE_PROBLEM });
    let saved = "";
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) {
      saved = this.download;
    });
    (URL as unknown as Record<string, unknown>).createObjectURL = vi.fn(() => "blob:trace");
    (URL as unknown as Record<string, unknown>).revokeObjectURL = vi.fn();
    const { view } = await bootTrace();
    const panel = view.container.querySelector("#diag-panel-trace") as HTMLElement;

    await runTrace(view, "https://example.com/");
    await settle();
    expect(panel.querySelector("#trace-verdict")!.textContent).toContain("problem");
    expect([...panel.querySelectorAll("#trace-problems li")].map((li) => li.textContent)).toEqual([MISMATCH]);
    expect(panel.querySelector('#trace-path [data-hop-kind="exit"]')!.getAttribute("data-hop-status")).toBe("fail");
    const dl = panel.querySelector("#trace-download") as HTMLButtonElement;
    expect(dl.className).toContain("primary");

    act(() => dl.click());
    await settle();
    const call = t.fetchMock.mock.calls.find(([p]) => p === "/api/diag/trace/report");
    expect(call).toBeDefined();
    expect((call![1] as { headers: Record<string, string> }).headers.Authorization).toMatch(/^Bearer ./);
    expect(saved).toBe("idnet-trace-20261123T100000Z.md");
  });

  it("a 409 refusal shows its text where the result would be", async () => {
    stubTrace(DESKTOP, { status: 409, body: { error: "a trace is already running" } });
    const { view } = await bootTrace();
    const panel = view.container.querySelector("#diag-panel-trace") as HTMLElement;

    await runTrace(view, "https://example.com/");
    await settle();
    expect(panel.querySelector("#trace-error")!.textContent).toContain("a trace is already running");
    expect(panel.querySelector("#trace-verdict")).toBeNull();
    expect(panel.querySelector("#trace-empty")).toBeNull();
    expect((panel.querySelector("#trace-run") as HTMLButtonElement).disabled).toBe(false); // free to try again
  });

  it("on Android the sub-tab is absent and a #/diagnostics/trace bookmark lands on the checklist", async () => {
    stubTrace(ANDROID, { status: 409, body: { error: "route trace is desktop-only" } });
    const { view } = await bootTrace();
    const root = view.container;

    expect(root.querySelector("#subtab-trace")).toBeNull();
    expect(root.querySelector('[data-diag-sub="trace"]')).toBeNull();
    expect(root.querySelector("#diag-panel-trace")).toBeNull();
    expect((root.querySelector("#diag-panel-checks") as HTMLElement).className).not.toContain("hidden");
    expect(location.hash).toBe("#/diagnostics"); // the dead sub is rewritten to the view it shows
    expect(root.querySelector('[data-diag-sub="checks"]')).not.toBeNull(); // the other sub-tabs stand
  });
});
