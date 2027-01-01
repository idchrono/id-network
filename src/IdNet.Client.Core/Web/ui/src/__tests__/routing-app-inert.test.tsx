// Issue #662: GET /api/routing's `appRowsInertReason` rides the store and the Traffic page renders it as ONE dim
// hint line (#routing-app-inert) — the reason verbatim when present, nothing when null/absent. Mirrors
// routing-inert-banner.test.tsx: the #routing-inert banner (a host without per-destination routing) is a different
// surface and stays untouched by this one, and the save never sends the read-only key back.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { persistRoutingPuts, renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const GATEWAYS = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
const MACOS = { name: "macOS", apps: true, localExit: true, appLocal: false, appLocalReason: "this device for app groups on macOS is awaiting verification on macOS 26" };
const REASON = `under the "this device" target on macOS, an app → node row steers only traffic a domain or ip rule already routes into the tunnel — the app's own connections leave direct until app mode is verified`;
const RULES = [
  { id: "d1", kind: "ip", match: "192.168.1.0/24", action: "local", nodeId: null, enabled: true },
  { id: "a1", kind: "app", match: "ru.keepcoder.Telegram", action: "gateway", nodeId: "gw1", enabled: true },
];

const connected = (extra: Record<string, unknown> = {}) => ({ state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: MACOS, gateways: GATEWAYS, ...extra });

async function openRouting(rt: Record<string, unknown>) {
  stubServer({ "/api/state": connected(), "/api/routing": rt });
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
  await settle();
  return c;
}

describe("Traffic page: the app-rows-inert hint (issue #662)", () => {
  it("reason present — exactly ONE #routing-app-inert line carrying it verbatim", async () => {
    const c = await openRouting({ rules: RULES, default: "local", appRowsInertReason: REASON });
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelectorAll("#routing-app-inert")).toHaveLength(1);
    const hint = page.querySelector("#routing-app-inert")!;
    expect(hint.textContent).toBe(REASON);
    expect(hint.className).toContain("dim"); // the same dim-hint classes as #routing-inert — no page CSS of its own
    // the hint text occurs exactly once in the page — no section repeats it in any wording
    expect((page.textContent || "").split(REASON).length - 1).toBe(1);
  });

  it("reason null — no line", async () => {
    const c = await openRouting({ rules: RULES, default: "local", appRowsInertReason: null });
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelector("#routing-app-inert")).toBeNull();
  });

  it("key absent (a host that never answers it) — no line", async () => {
    const c = await openRouting({ rules: RULES });
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelector("#routing-app-inert")).toBeNull();
  });

  it("the #routing-inert banner is untouched — a capable host with the reason keeps only the new line", async () => {
    const c = await openRouting({ rules: RULES, default: "local", appRowsInertReason: REASON });
    const page = c.querySelector("#page-routing")!;
    expect(page.querySelector("#routing-inert")).toBeNull(); // localExit true: the per-destination banner stays away
    expect(page.querySelectorAll("#routing-app-inert")).toHaveLength(1);
  });

  it("the save never sends it — the PUT body carries the rows (and the Default), never the read-only key", async () => {
    const initial = { rules: RULES, default: "local", appRowsInertReason: REASON };
    const fetchMock = stubServer({ "/api/state": connected(), "/api/routing": initial });
    persistRoutingPuts(fetchMock, initial);
    const { view } = await renderAuthed();
    const c = view.container;
    act(() => (c.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    fireEvent.click(c.querySelector("#add-rule-domain")!); // dirty the draft so the Save bar arms
    await settle();
    act(() => (c.querySelector("#save-traffic-rules") as HTMLButtonElement).click());
    await settle();
    const puts = fetchMock.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));
    expect(puts).toHaveLength(1);
    expect(puts[0]).not.toHaveProperty("appRowsInertReason"); // read-only like appBlockReason — the editor never sends it
    expect(puts[0]).toHaveProperty("rules");
  });
});
