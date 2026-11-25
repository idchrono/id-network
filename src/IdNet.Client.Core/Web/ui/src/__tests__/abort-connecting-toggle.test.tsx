// plan #196 task 01 — aborting a live connect. While a connect attempt is in flight (frame state "connecting") the hero's
// #toggle is an ACTIVE "Disconnect", not a dead "Connecting…": the click rides the same POST /api/disconnect a connected
// session uses (the engine tears the attempt down to idle — guard lifted, nothing retries). While that abort executes (the
// engine's "disconnecting…" status on a still-connecting frame) the button says "Disconnecting…" and cannot be pressed
// again. A settled abort reads as a plain idle baseline — label "Connect", no error skin, no toast. The connected frame and
// its "Disconnect" press are pinned as regression.
import { act, cleanup } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { primaryToggle } from "../utils";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const CONNECTING = { state: "connecting", status: "connecting to 203.0.113.9:7098 (control :443, data udp :51820)…", peers: [], appVersion: "1.0" };
const DISCONNECTING = { ...CONNECTING, status: "disconnecting…" };
const IDLE_SETTLED = { state: "idle", status: "disconnected", peers: [], appVersion: "1.0" };
const CONNECTED = { state: "connected", status: "connected — 100.64.0.9", peers: [], appVersion: "1.0" };

async function render(state: Record<string, unknown>) {
  const fetchMock = stubServer({ "/api/state": state });
  const { view, es } = await renderAuthed();
  const hero = () => view.container.querySelector("#status-hero") as HTMLElement;
  const toggle = () => hero().querySelector("#toggle") as HTMLButtonElement;
  const posts = (path: string) => fetchMock.mock.calls.filter(([p, init]) => p === path && (init as RequestInit | undefined)?.method === "POST").length;
  return { view, es, hero, toggle, posts };
}

describe("abort a live connect (the #toggle while Connecting)", () => {
  it("connecting frame: an active 'Disconnect' — the click POSTs /api/disconnect exactly once and no /api/connect", async () => {
    const { toggle, posts } = await render(CONNECTING);
    expect(toggle().textContent).toBe("Disconnect");
    expect(toggle().disabled).toBe(false);

    act(() => toggle().click());
    await settle();
    expect(posts("/api/disconnect")).toBe(1);
    expect(posts("/api/connect")).toBe(0);
  });

  it("abort in flight ('disconnecting…' on a connecting frame): 'Disconnecting…', disabled", async () => {
    const { es, toggle, posts } = await render(CONNECTING);
    act(() => es.emit("state", DISCONNECTING));
    expect(toggle().textContent).toBe("Disconnecting…");
    expect(toggle().disabled).toBe(true);

    act(() => toggle().click()); // a disabled button: no second disconnect
    await settle();
    expect(posts("/api/disconnect")).toBe(0);
  });

  it("settled abort: the plain idle baseline — 'Connect', no error skin, no toast", async () => {
    const { view, es, hero, toggle } = await render(CONNECTING);
    act(() => es.emit("state", IDLE_SETTLED));
    expect(toggle().textContent).toBe("Connect");
    expect(hero().classList.contains("is-error")).toBe(false);
    expect(hero().querySelector("#hero-facts")).toBeNull(); // no error sentence — an aborted attempt is a plain stop
    expect(view.container.querySelector("#toasts")?.textContent ?? "").toBe("");
  });

  it("regression: the connected frame keeps its 'Disconnect' — the click POSTs /api/disconnect", async () => {
    const { toggle, posts } = await render(CONNECTED);
    expect(toggle().textContent).toBe("Disconnect");
    act(() => toggle().click());
    await settle();
    expect(posts("/api/disconnect")).toBe(1);
  });
});

describe("primaryToggle — the one contract both toggle surfaces read", () => {
  const base = { busy: false, none: false };
  it("labels by state: connected / connecting / disconnecting / retry / connect / switch", () => {
    expect(primaryToggle({ state: "connected", status: "connected" }, base)).toEqual({ label: "Disconnect", disabled: false, action: "disconnect" });
    expect(primaryToggle({ state: "connecting", status: "connecting to h…" }, base)).toEqual({ label: "Disconnect", disabled: false, action: "disconnect" });
    expect(primaryToggle({ state: "connecting", status: "disconnecting…" }, base)).toEqual({ label: "Disconnecting…", disabled: true, action: "disconnect" });
    expect(primaryToggle({ state: "idle", status: "error: refused" }, { ...base, error: true })).toEqual({ label: "Retry now", disabled: false, action: "connect" });
    expect(primaryToggle({ state: "idle", status: "idle" }, base)).toEqual({ label: "Connect", disabled: false, action: "connect" });
    expect(primaryToggle({ state: "connected", status: "connected" }, { ...base, switchName: "lab" })).toEqual({ label: "Connect with lab", disabled: false, action: "connect" });
  });
  it("no profile disables the connect side only — an in-flight session is always abortable", () => {
    expect(primaryToggle({ state: "idle", status: "idle" }, { busy: false, none: true }).disabled).toBe(true);
    expect(primaryToggle({ state: "connecting", status: "connecting to h…" }, { busy: false, none: true }).disabled).toBe(false);
    expect(primaryToggle({ state: "connecting", status: "connecting to h…" }, { busy: true, none: false }).disabled).toBe(true); // a request already in flight
  });
});
