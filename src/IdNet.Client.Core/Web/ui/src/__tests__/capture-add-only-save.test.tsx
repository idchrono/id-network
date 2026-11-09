// Routing → Capture's "add selected to rules" persists ONLY the added rules (plan 71-silent-state-traps): the PUT
// /api/routing it sends is built from the SAVED snapshot plus the new patterns — no `appGroups`, no section switches,
// those keys stay absent and RoutingApi keeps them — while an unsaved Traffic-rules draft neither rides along nor gets
// lost, and the added row becomes a SAVED rule (its server-minted id known, so the later full save re-writes it instead
// of re-minting it). Both states of the criterion: a dirty draft (the trap) and a clean draft (add persists, selection
// clears). Driven through the real App against a stateful /api/routing that mints rule ids the way RoutingApi does.
// A second describe covers the Capture section's "export" button (plan #74): the client-side .txt of the CURRENT FILTER,
// over the anchor path in browsers and — spec #99 — over the /__idnet/dl-* bridge in the native shell.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

// jsdom's Blob has no arrayBuffer() — downloadBlob reads the export's bytes through it, so give it the FileReader
// stand-in download-bridge.test.tsx uses (every real browser and WebView has the real method).
if (typeof Blob.prototype.arrayBuffer !== "function") {
  Blob.prototype.arrayBuffer = function (this: Blob): Promise<ArrayBuffer> {
    return new Promise((resolve, reject) => {
      const r = new FileReader();
      r.onload = () => resolve(r.result as ArrayBuffer);
      r.onerror = () => reject(r.error);
      r.readAsArrayBuffer(this);
    });
  };
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks(); // the export tests' anchor-click spy
  delete (window as unknown as Record<string, unknown>).__IDNET_NATIVE__; // …and the export test's native-shell flag
  delete (URL as unknown as Record<string, unknown>).createObjectURL; // …and their object-URL stubs (jsdom ships none)
  delete (URL as unknown as Record<string, unknown>).revokeObjectURL;
  document.body.innerHTML = ""; // toasts / modals rendered outside the container go too
});

const GATEWAYS = [
  { nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" },
  { nodeId: "gw2", name: "amsterdam", overlayIp: "10.0.0.12" },
];
const LINUX = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
const ADDED = "(?:^|\\.)example\\.com$";
const routing = () => ({
  localSubnets: [],
  routeMode: "full",
  appRulesEnabled: true,
  domainRulesEnabled: true,
  exitNodes: {
    default: "",
    groups: [{ name: "G", gateway: "gw1", enabled: true }],
    rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" }],
    appGroups: [{ name: "Browsers", gateway: "gw1", apps: ["firefox.desktop"], enabled: true }],
  },
});
const DOMAINS = {
  domains: [
    { domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "(?:^|\\.)x\\.example\\.com$", domainGroup: "example.com", groupSuggestedPattern: ADDED },
  ],
};

// A stateful /api/routing mirroring RoutingApi (like persistRoutingPuts, plus what that fake leaves out): PUT merges
// PER KEY (an absent key keeps — the add-only body relies on exactly that for appGroups), and a rule carried with an
// empty id gets a server-minted id on save, which the next GET reads back. Install it AFTER stubServer.
function serveRouting(fetchMock: ReturnType<typeof stubServer>, initial: Record<string, unknown>) {
  const clone = <T,>(v: T): T => JSON.parse(JSON.stringify(v)) as T; // trailing comma: <T> alone parses as JSX in a .tsx file
  let doc = clone(initial);
  let seq = 0;
  const passthrough = fetchMock.getMockImplementation()!;
  fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
    if (path !== "/api/routing") return passthrough(path, init);
    if (init?.method === "PUT") {
      const { exitNodes, ...rest } = JSON.parse(String(init.body)) as Record<string, unknown>;
      if (exitNodes) {
        const rules = (exitNodes as { rules?: { id?: string }[] }).rules;
        if (Array.isArray(rules)) for (const r of rules) if (!r.id) r.id = "srv" + ++seq;
        doc = { ...doc, ...rest, exitNodes: { ...(doc.exitNodes as object), ...(exitNodes as object) } };
      } else doc = { ...doc, ...rest };
    }
    return { status: 200, ok: true, statusText: "OK", json: async () => clone(doc) };
  });
}

// Signs in on Routing (Traffic rules sub-tab, where the app-group rows live) with one capturable family waiting.
async function openRouting() {
  const fetchMock = stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: LINUX, gateways: GATEWAYS, routeMode: "full" },
    "/api/routing": routing(),
    "/api/apps": { apps: [{ label: "Firefox", package: "firefox.desktop" }] },
    "/api/domains": DOMAINS,
  });
  serveRouting(fetchMock, routing());
  history.replaceState(null, "", "/#/routing");
  const { view } = await renderAuthed();
  return { c: view.container, fetchMock };
}

const puts = (fm: ReturnType<typeof stubServer>) =>
  fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
const appGwSelect = (c: HTMLElement) => c.querySelector<HTMLSelectElement>('#app-groups tr[data-app-group="Browsers"] select')!;
const saveBtn = (c: HTMLElement) => c.querySelector<HTMLButtonElement>("#save-traffic-rules")!;
const dot = (c: HTMLElement) => c.querySelector('[data-page="routing"] .dirty-dot');
const sub = (c: HTMLElement, name: string) => c.querySelector<HTMLButtonElement>(`[data-routing-sub="${name}"]`)!;

async function addFamilyToRules(c: HTMLElement) {
  act(() => sub(c, "capture").click());
  await settle();
  act(() => c.querySelector<HTMLInputElement>(".cap-gcheck")!.click()); // the whole example.com family
  await act(async () => c.querySelector<HTMLButtonElement>("#capture-add")!.click());
  await settle();
}

describe("Capture → add selected to rules: add-only persistence (plan 71-silent-state-traps)", () => {
  it("with unsaved app-rules in the draft: the PUT carries snapshot + added rule only, the draft survives uncommitted", async () => {
    const { c, fetchMock } = await openRouting();
    fireEvent.change(appGwSelect(c), { target: { value: "local" } }); // an unsaved App rules edit — the trap's payload
    await addFamilyToRules(c);

    const bodies = puts(fetchMock);
    expect(bodies).toHaveLength(1); // ONE request for the add…
    const body = bodies[0];
    expect(Object.prototype.hasOwnProperty.call(body.exitNodes, "appGroups")).toBe(false); // …built without the draft's app groups — RoutingApi keeps them
    expect(Object.prototype.hasOwnProperty.call(body, "appRulesEnabled")).toBe(false);
    expect(Object.prototype.hasOwnProperty.call(body, "domainRulesEnabled")).toBe(false);
    expect(body.exitNodes.groups).toEqual([{ name: "G", gateway: "gw1" }]); // the SAVED snapshot…
    expect(body.exitNodes.rules).toEqual([
      { id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" },
      { id: "", pattern: ADDED, gateway: "gw1", group: "G" }, // …plus ONLY the added rule (a fresh row — the server mints its id)
    ]);

    // The draft survives the add: back on Traffic rules the app edit is still there, still unsaved.
    act(() => sub(c, "rules").click());
    await settle();
    expect(appGwSelect(c).value).toBe("local");
    expect(saveBtn(c).classList.contains("dirty")).toBe(true);
    expect(dot(c)).not.toBeNull();

    // Pressing the Save bar now commits the edit EXPLICITLY — and the added rule goes out under the id the server minted
    // for it (an unre-keyed draft row would ride out as id "" again and be stored twice).
    await act(async () => saveBtn(c).click());
    await settle();
    const saved = puts(fetchMock)[1];
    expect(saved.exitNodes.appGroups).toEqual([{ name: "Browsers", gateway: "local", apps: ["firefox.desktop"] }]);
    expect(saved.exitNodes.rules).toEqual([
      { id: "r1", pattern: "a\\.com", gateway: "gw1", group: "G" },
      { id: "srv1", pattern: ADDED, gateway: "gw1", group: "G" },
    ]);
    expect(dot(c)).toBeNull(); // everything the user asked for is now saved — nothing dangles
  });

  it("with a clean draft: the add persists the new rule, marks it saved and clears the selection", async () => {
    const { c, fetchMock } = await openRouting();
    await addFamilyToRules(c);

    const bodies = puts(fetchMock);
    expect(bodies).toHaveLength(1);
    expect(bodies[0].exitNodes.rules.map((r: { pattern: string }) => r.pattern)).toEqual(["a\\.com", ADDED]);
    expect(Object.prototype.hasOwnProperty.call(bodies[0].exitNodes, "appGroups")).toBe(false);

    // the selection cleared as before, and the family now reads as ruled…
    expect((c.querySelector(".cap-gcheck") as HTMLInputElement).checked).toBe(false);
    expect(c.querySelector(".cap-family")!.textContent).toContain("ruled");
    // …while NOTHING shows as an unsaved edit: the added row carries its minted id in the snapshot and the draft alike.
    expect(dot(c)).toBeNull();
    expect(saveBtn(c).classList.contains("dirty")).toBe(false);
  });

  it("a group that exists only in the draft is refused with a pointer at the Save bar — its rules never silently fall off the add", async () => {
    const { c, fetchMock } = await openRouting();
    act(() => c.querySelector<HTMLButtonElement>("#new-group")!.click()); // a fresh domain group — draft-only, like the app edit above
    const dlg = document.querySelector('[role="dialog"]')!;
    fireEvent.change(dlg.querySelector<HTMLInputElement>("#ng-name")!, { target: { value: "Fresh" } });
    act(() => (dlg.querySelector<HTMLButtonElement>("#ng-save") as HTMLButtonElement).click());
    act(() => sub(c, "capture").click());
    await settle();
    fireEvent.change(c.querySelector("#capture-group")!, { target: { value: "Fresh" } }); // the picker offers draft groups too
    act(() => c.querySelector<HTMLInputElement>(".cap-gcheck")!.click());
    await act(async () => c.querySelector<HTMLButtonElement>("#capture-add")!.click());
    await settle();

    expect(puts(fetchMock)).toEqual([]); // the snapshot has no block for “Fresh” — nothing is written behind the user's back…
    expect(document.body.textContent).toContain("“Fresh” is not saved yet — press Save on Traffic rules first");
    expect((c.querySelector(".cap-gcheck") as HTMLInputElement).checked).toBe(true); // …and the selection stays for the retry after a save
  });
});

// The Capture section's "export" action (plan #74): the captured list AS SHOWN through the current filter, as a
// client-side .txt — `domain<TAB>count<TAB>suggestedPattern` per member line with "# family" headers — written without
// any server round trip. The download is captured the way the logs page tests capture theirs: anchor-click spy +
// createObjectURL stub (jsdom ships no object URLs; the Blob is read back through FileReader).
describe("Capture → export of the captured list (plan #74)", () => {
  // TWO families, unlike the single-family fixture above — the filter criterion needs a family the filter hides.
  const CAPTURED = [
    { domain: "x.example.com", count: 3, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:01Z", suggestedPattern: "(?:^|\\.)x\\.example\\.com$", domainGroup: "example.com", groupSuggestedPattern: ADDED },
    { domain: "deep.other.io", count: 7, firstSeenUtc: "2026-01-01T00:00:00Z", lastSeenUtc: "2026-01-01T00:00:02Z", suggestedPattern: "(?:^|\\.)deep\\.other\\.io$", domainGroup: "other.io", groupSuggestedPattern: "(?:^|\\.)other\\.io$" },
  ];

  // The same sign-in as openRouting(), only the capture list varies; opens the Capture sub-tab like a user would.
  async function openCapture(domains: Record<string, unknown>[]) {
    stubServer({
      "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: LINUX, gateways: GATEWAYS, routeMode: "full" },
      "/api/routing": routing(),
      "/api/apps": { apps: [] },
      "/api/domains": { domains },
    });
    history.replaceState(null, "", "/#/routing");
    const { view } = await renderAuthed();
    act(() => sub(view.container, "capture").click());
    await settle();
    return view.container;
  }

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
      bytes: () =>
        saved!.arrayBuffer().then((a) => new Uint8Array(a)), // the exact bytes the anchor path saved (native-case comparison)
      text: () =>
        new Promise<string>((resolve, reject) => {
          const fr = new FileReader();
          fr.onload = () => resolve(String(fr.result));
          fr.onerror = () => reject(fr.error);
          fr.readAsText(saved!);
        }),
    };
  }

  it("exports the captured list as idnet-captured-<stamp>.txt — domain, count and suggested pattern per line", async () => {
    const c = await openCapture(CAPTURED);
    const dl = stubDownload();
    fireEvent.click(c.querySelector("#capture-export")!);

    expect(dl.name()).toMatch(/^idnet-captured-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-\d{3}Z\.txt$/); // the kit LogManagement's stamp shape
    const text = await dl.text();
    expect(text).toContain("x.example.com\t3\t(?:^|\\.)x\\.example\\.com$");
    expect(text).toContain("deep.other.io\t7\t(?:^|\\.)deep\\.other\\.io$");
    expect(text).toContain("# example.com\t(?:^|\\.)example\\.com$"); // family header — eye-parseable, # lines separate it from the TSV rows
    expect((URL as unknown as { revokeObjectURL: ReturnType<typeof vi.fn> }).revokeObjectURL).toHaveBeenCalledWith("blob:captured"); // no object URL leaks
  });

  it("exports the CURRENT FILTER, not the whole registry", async () => {
    const c = await openCapture(CAPTURED);
    fireEvent.change(c.querySelector("#capture-filter")!, { target: { value: "example" } }); // only the example.com family stays visible
    const dl = stubDownload();
    fireEvent.click(c.querySelector("#capture-export")!);
    const text = await dl.text();
    expect(text).toContain("x.example.com\t3\t");
    expect(text).not.toContain("other.io");
  });

  // The same export inside the native shell (spec #99): that WebView silently drops blob: anchor clicks, so the bytes
  // must reach the shell over the /__idnet/dl-* bridge instead — while the anchor dance (createObjectURL included) is
  // skipped whole. Run against the browser step so the comparison is literal: same click, same table, byte-for-byte.
  it("native mode: export streams idnet-captured-<stamp>.txt over the dl-* bridge — byte-identical to the anchor file, zero object URLs", async () => {
    const c = await openCapture(CAPTURED);
    const dl = stubDownload();
    fireEvent.click(c.querySelector("#capture-export")!); // browser step first: its anchor file is the byte reference
    const browserBytes = await dl.bytes();
    const fetchMock = vi.mocked(fetch);
    expect(fetchMock.mock.calls.filter(([p]) => String(p).startsWith("/__idnet/"))).toEqual([]); // …and it touched no bridge

    (window as unknown as Record<string, unknown>).__IDNET_NATIVE__ = true; // the shell's document-start flag, as native-mode.test.tsx sets it
    fireEvent.click(c.querySelector("#capture-export")!);
    await settle(); // let the arrayBuffer → open → chunk → commit chain land through the stubbed fetch (stubServer answers /__idnet/* like stubNativeHost does)

    const bridge = fetchMock.mock.calls.map(([p]) => String(p)).filter((p) => p.startsWith("/__idnet/"));
    const pathOf = (u: string) => u.split("?")[0];
    const q = (u: string, k: string) => new URL(u, "http://native").searchParams.get(k)!;
    expect(bridge.map(pathOf)).toEqual(["/__idnet/dl-open", "/__idnet/dl-chunk", "/__idnet/dl-commit"]); // this TSV is one chunk — and no dl-abort
    expect(q(bridge[0], "name")).toMatch(/^idnet-captured-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-\d{3}Z\.txt$/);
    expect(q(bridge[0], "mime")).toBe("text/plain;charset=utf-8");
    expect(q(bridge[1], "seq")).toBe("0");
    expect(Uint8Array.from(atob(q(bridge[1], "b64")), (ch) => ch.charCodeAt(0))).toEqual(browserBytes); // the same TSV bytes the browser path saved
    expect(q(bridge[2], "seq")).toBe("1"); // commit carries the chunk count

    // …and the anchor path never ran for the native click: one anchor click, one createObjectURL — both from the browser step.
    expect(vi.mocked(HTMLAnchorElement.prototype.click)).toHaveBeenCalledTimes(1);
    expect((URL as unknown as { createObjectURL: ReturnType<typeof vi.fn> }).createObjectURL).toHaveBeenCalledTimes(1);
  });

  it("nothing captured → export is disabled", async () => {
    const c = await openCapture([]);
    expect(c.querySelector("#capture-empty")).not.toBeNull(); // sanity: the fresh-device empty state is showing
    expect((c.querySelector("#capture-export") as HTMLButtonElement).disabled).toBe(true);
  });
});
