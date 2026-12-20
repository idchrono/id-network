// Diagnostics → Network settings (spec #337): the manual cleanup-routing remedy as one card under the checklist. On a
// desktop idle frame the card renders with the danger action; pressing it opens the kit confirm whose message names the
// routing rules, the firewall rules and leak guard, the exit-node NAT and the DNS override (and what stays), cancel POSTs
// nothing, confirm POSTs once with a disabled spinner until the answer lands. A connected/connecting frame disables the
// button and shows the "disconnect first" line, a raced 409 surfaces its exact text in the result line, an ok:false answer
// renders the host's leftovers sentence (administrator-rights remedy) in the error tone, and a host without the capability
// (the Android demo frame) renders no card at all. The Hint no longer promises that nothing here changes any setting.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

const DESKTOP = { name: "Linux", localExit: true, apps: true, routeTrace: true, networkReset: true };
const ANDROID = { name: "Android", localExit: false, apps: true, routeTrace: false, routeTraceReason: "route trace is desktop-only", networkReset: false, networkResetReason: "network settings reset is desktop-only — VpnService owns the tunnel routes" };

// The host's two verified-verdict sentences (NetworkReset.SuccessDetail / LeftoversDetail) — shown verbatim by the card.
const RESET_OK = { ok: true, leftovers: false, detail: "network settings reset — routes, firewall rules, the exit-node NAT and the DNS override were removed." };
const RESET_LEFTOVERS = { ok: false, leftovers: true, detail: "idnet network state is still present — the reset was not permitted (run the client with administrator rights)." };
const DISCONNECT_FIRST = "disconnect first — network settings are reset only while the tunnel is down";

const json = (status: number, body: unknown) => ({ status, ok: status < 400, statusText: String(status), json: async () => body });

/** stubServer on a state frame carrying the reset capability, plus a reset-aware overlay: POST /api/diag/reset-network
 *  answers `answer` (or stays pending until release() when held — the in-flight window) and counts presses. */
function stubReset(platform: object, state = "idle", answer: { status: number; body: unknown } = { status: 200, body: RESET_OK }) {
  const base = stubServer({ "/api/state": { state, status: state === "connected" ? "connected" : state, peers: [], appVersion: "1.0", platform } });
  let posts = 0;
  let hold = false;
  let release: (() => void) | null = null;
  vi.stubGlobal(
    "fetch",
    vi.fn(async (path: string, init?: RequestInit) => {
      if (path === "/api/diag/reset-network" && init?.method === "POST") {
        posts++;
        const res = json(answer.status, answer.body);
        if (hold) return new Promise((resolve) => (release = () => resolve(res)));
        return res;
      }
      return base(path, init);
    }),
  );
  return { posts: () => posts, hold: () => (hold = true), release: () => release?.() };
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

type View = Awaited<ReturnType<typeof renderAuthed>>["view"];

async function openDiagnostics(view: View): Promise<HTMLElement> {
  act(() => (view.container.querySelector('[data-page="diagnostics"]') as HTMLButtonElement).click());
  await settle();
  return view.container.querySelector("#diag-panel-checks") as HTMLElement;
}

async function pressReset(root: HTMLElement): Promise<HTMLButtonElement> {
  const btn = root.querySelector("#diag-reset-network") as HTMLButtonElement;
  act(() => btn.click());
  await settle();
  return btn;
}

describe("diagnostics → network settings reset (spec #337)", () => {
  it("renders the card on a desktop idle frame; the confirm names what goes and what stays, and cancel posts nothing", async () => {
    const t = stubReset(DESKTOP);
    const { view } = await renderAuthed();
    const checks = await openDiagnostics(view);

    const panel = checks.querySelector("#diag-reset-panel") as HTMLElement;
    expect(panel).not.toBeNull();
    expect(panel.querySelector("h3")!.textContent).toBe("Network settings");
    const btn = panel.querySelector("#diag-reset-network") as HTMLButtonElement;
    expect(btn.className).toContain("danger");
    expect(btn.disabled).toBe(false);
    expect(panel.querySelector("#diag-reset-blocked")).toBeNull();
    // the Hint correction: the page is no longer claimed to be entirely read-only
    expect(checks.textContent).not.toContain("Nothing here changes any setting");
    expect(checks.textContent).toContain("Network settings");

    await pressReset(checks);
    const msg = view.container.querySelector("#confirm-message")!.textContent!;
    expect(msg).toContain("routing rules");
    expect(msg).toContain("firewall rules and the leak guard");
    expect(msg).toContain("exit-node NAT");
    expect(msg).toContain("DNS override");
    expect(msg).toContain("Profiles, keys, logs, temporary files and the service stay");
    expect(msg).toContain("not an uninstall");
    expect(view.container.querySelector("#confirm-ok")!.textContent).toBe("reset");

    act(() => (view.container.querySelector("#confirm-cancel") as HTMLButtonElement).click());
    await settle();
    expect(t.posts()).toBe(0); // cancel never touches the host
    expect(view.container.querySelector("#diag-reset-result")).toBeNull();
  });

  it("confirm POSTs once, disables the button with a spinner until the answer, then shows the success line", async () => {
    const t = stubReset(DESKTOP);
    t.hold();
    const { view } = await renderAuthed();
    const checks = await openDiagnostics(view);

    const btn = await pressReset(checks);
    act(() => (view.container.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    expect(t.posts()).toBe(1);
    expect(btn.disabled).toBe(true);
    expect(btn.querySelector(".spinner")).not.toBeNull();
    expect(view.container.querySelector("#diag-reset-result")).toBeNull(); // nothing claimed before the answer

    act(() => t.release());
    await settle();
    expect(btn.disabled).toBe(false);
    expect(btn.querySelector(".spinner")).toBeNull();
    const line = view.container.querySelector("#diag-reset-result") as HTMLElement;
    expect(line.getAttribute("aria-live")).toBe("polite");
    expect(line.textContent).toContain(RESET_OK.detail);
    expect(line.textContent).toContain("run the doctor again to verify");
    expect(line.className).not.toContain("error");
  });

  it.each(["connected", "connecting"])("a %s frame disables the button and shows the disconnect-first line", async (state) => {
    stubReset(DESKTOP, state);
    const { view } = await renderAuthed();
    const checks = await openDiagnostics(view);

    const btn = checks.querySelector("#diag-reset-network") as HTMLButtonElement;
    expect(btn.disabled).toBe(true);
    expect(checks.querySelector("#diag-reset-blocked")!.textContent).toContain("disconnect first");
    expect(checks.querySelector("#diag-reset-blocked")!.textContent).toContain("only while the tunnel is down");
  });

  it("a raced 409 surfaces its exact text in the result line, in the error tone", async () => {
    stubReset(DESKTOP, "idle", { status: 409, body: { error: DISCONNECT_FIRST } });
    const { view } = await renderAuthed();
    const checks = await openDiagnostics(view);

    await pressReset(checks);
    act(() => (view.container.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    const line = view.container.querySelector("#diag-reset-result") as HTMLElement;
    expect(line.textContent).toBe(DISCONNECT_FIRST);
    expect(line.className).toContain("error");
    expect((checks.querySelector("#diag-reset-network") as HTMLButtonElement).disabled).toBe(false); // free to try again
  });

  it("an ok:false answer renders the error tone and the host's administrator-rights remedy", async () => {
    stubReset(DESKTOP, "idle", { status: 200, body: RESET_LEFTOVERS });
    const { view } = await renderAuthed();
    const checks = await openDiagnostics(view);

    await pressReset(checks);
    act(() => (view.container.querySelector("#confirm-ok") as HTMLButtonElement).click());
    await settle();
    const line = view.container.querySelector("#diag-reset-result") as HTMLElement;
    expect(line.textContent).toBe(RESET_LEFTOVERS.detail);
    expect(line.textContent).toContain("administrator rights");
    expect(line.className).toContain("error");
  });

  it("a host without the capability (the Android frame) renders no card at all", async () => {
    stubReset(ANDROID);
    const { view } = await renderAuthed();
    const checks = await openDiagnostics(view);

    expect(checks.querySelector("#diag-reset-panel")).toBeNull();
    expect(checks.querySelector("#diag-reset-network")).toBeNull();
    expect(checks.querySelector("#diag-reset-blocked")).toBeNull();
    expect(checks.querySelector("#diag-reset-result")).toBeNull();
  });
});
