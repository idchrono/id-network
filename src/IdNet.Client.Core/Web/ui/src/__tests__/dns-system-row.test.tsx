// The DNS page's detected System DNS row (plan system-dns #167): when the platform answers, the forwarders panel shows
// the machine's servers with the source and offers the `system` alias — exactly once per chain, the preset-dedupe rule.
// When it cannot (empty systemDns, missing key), the panel says so honestly and offers no button; a saved alias stays.
import { act, cleanup } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
});

/** Signs in and opens the DNS page on a dns-forwarding chain shaped by the caller. */
async function openDnsPage(routing: Record<string, unknown> = {}) {
  stubServer({
    "/api/routing": { localSubnets: [], exitNodes: { default: "", rules: [] }, dnsMode: "dns-forwarding", dnsProviders: ["cloudflare"], ...routing },
  });
  const { view } = await renderAuthed();
  const c = view.container;
  act(() => (c.querySelector('[data-page="dns"]') as HTMLButtonElement).click());
  await settle();
  return c;
}

it("detected servers show with their source, and add inserts the `system` alias into the chain", async () => {
  const c = await openDnsPage({ systemDns: [{ address: "192.168.1.1", source: "Wi-Fi" }] });
  const row = c.querySelector("#dns-system-row");
  expect(row).not.toBeNull();
  expect(row!.textContent).toContain("192.168.1.1");
  expect(row!.textContent).toContain("Wi-Fi");

  const add = c.querySelector("#dns-system-add") as HTMLButtonElement;
  expect(add.disabled).toBe(false);
  expect(add.textContent).toBe("add");
  act(() => add.click());

  const entries = Array.from(c.querySelectorAll("#dns-card .mono")).map((x) => x.textContent); // the chain rows, not the Select's options
  expect(entries).toContain("system"); // appended to the draft — save still takes the page's own button
  const after = c.querySelector("#dns-system-add") as HTMLButtonElement;
  expect(after.disabled).toBe(true); // once per chain, like any preset
  expect(after.textContent).toBe("added");
});

it("a chain that already carries the alias shows the button spent, detected servers and all", async () => {
  const c = await openDnsPage({ dnsProviders: ["system", "cloudflare"], systemDns: [{ address: "1.1.1.1", source: "Ethernet" }] });
  const add = c.querySelector("#dns-system-add") as HTMLButtonElement;
  expect(add.disabled).toBe(true);
  expect(add.textContent).toBe("added");
  expect(c.querySelector("#dns-system-row")!.textContent).toContain("1.1.1.1");
});

it("no detection is an honest notice without a button — a missing key reads the same as an empty list", async () => {
  const empty = await openDnsPage({ systemDns: [] });
  expect(empty.querySelector("#dns-system-add")).toBeNull();
  expect(empty.querySelector("#page-dns")!.textContent).toMatch(/Could not detect this machine's DNS/);

  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = "";
  const missing = await openDnsPage(); // no systemDns key at all — an older host
  expect(missing.querySelector("#dns-system-add")).toBeNull();
  expect(missing.querySelector("#page-dns")!.textContent).toMatch(/Could not detect/);
});
