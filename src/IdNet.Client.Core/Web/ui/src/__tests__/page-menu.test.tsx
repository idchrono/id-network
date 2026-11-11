// The compact ☰ form of the shared kit NavBar (@idnet/ui, plan #60 — this file predates it as the PageMenu test it was merged into): a ☰ toggle
// in the header (the portal target) that opens a panel of page buttons. Covered here: open/close via the toggle, item select (onSelect + close), backdrop / Escape / `current` change
// closing it, aria-expanded + aria-current, focus to the current item on open and back to the toggle on close, the toggle's dirty dot and
// an item's badge, and the guarantee that the ☰ form never renders [data-page] / .tab elements (the real navbar's test hooks — the strip beside it
// is exactly where those live). The last block checks the client App wiring: the toggle sits in the header, an item switches the page, the footer carries version + change token.
import { act, cleanup, fireEvent, render } from "@testing-library/react";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { NavBar } from "@idnet/ui";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
});

const ITEMS = [
  { id: "a", label: "Alpha" },
  { id: "b", label: "Beta", badge: <span className="test-badge">!</span> },
  { id: "c", label: "Gamma" },
];

/** A host that owns `current` like the apps do: onSelect is recorded and (optionally) applied, so the menu sees the change. */
function Host({ onSelect, apply = true, dirty }: { onSelect: (id: string) => void; apply?: boolean; dirty?: boolean }) {
  const [current, setCurrent] = useState("a");
  const [headerEl, setHeaderEl] = useState<HTMLElement | null>(null); // the ☰ portal target, like the apps' <header>
  return (
    <>
      <header ref={setHeaderEl} />
      <NavBar
        items={ITEMS}
        current={current}
        menu={{ dirty, footer: <span className="test-footer">v1.2.3</span> }}
        menuInto={headerEl}
        onSelect={(id) => {
          onSelect(id);
          if (apply) setCurrent(id);
        }}
      />
      {/* an outside control that changes the page without the menu (the client's Back / hashchange path) */}
      <button className="outside" onClick={() => setCurrent("c")}>
        go c
      </button>
    </>
  );
}

const toggle = (c: HTMLElement) => c.querySelector(".page-menu-toggle") as HTMLButtonElement;
const panel = (c: HTMLElement) => c.querySelector("#page-menu");
const item = (c: HTMLElement, id: string) => c.querySelector(`[data-menu-page="${id}"]`) as HTMLButtonElement;

describe("NavBar compact ☰ form", () => {
  it("the toggle names the menu, shows the current page and opens/closes the panel; items render only while open", () => {
    const { container: c } = render(<Host onSelect={() => {}} />);
    const t = toggle(c);
    expect(t.getAttribute("aria-label")).toBe("pages");
    expect(t.getAttribute("aria-controls")).toBe("page-menu");
    expect(t.getAttribute("aria-expanded")).toBe("false");
    expect(t.textContent).toContain("Alpha");
    expect(panel(c)).toBeNull();
    expect(c.querySelector("[data-menu-page]")).toBeNull();

    fireEvent.click(t);
    expect(t.getAttribute("aria-expanded")).toBe("true");
    const nav = panel(c)!;
    expect(nav.tagName).toBe("NAV");
    expect(nav.getAttribute("aria-label")).toBe("pages");
    expect([...nav.querySelectorAll("ul > li > button")].map((b) => b.getAttribute("data-menu-page"))).toEqual(["a", "b", "c"]);
    expect(nav.querySelector(".test-footer")?.textContent).toBe("v1.2.3"); // the footer follows the list inside the panel
    expect(c.querySelector(".page-menu-backdrop")).not.toBeNull();

    fireEvent.click(t);
    expect(t.getAttribute("aria-expanded")).toBe("false");
    expect(panel(c)).toBeNull();
    expect(c.querySelector(".page-menu-backdrop")).toBeNull();
  });

  it("selecting an item calls onSelect with its id and closes the menu", () => {
    const onSelect = vi.fn();
    const { container: c } = render(<Host onSelect={onSelect} />);
    fireEvent.click(toggle(c));
    fireEvent.click(item(c, "b"));
    expect(onSelect).toHaveBeenCalledTimes(1);
    expect(onSelect).toHaveBeenCalledWith("b");
    expect(panel(c)).toBeNull();
    expect(toggle(c).getAttribute("aria-expanded")).toBe("false");
    expect(toggle(c).textContent).toContain("Beta"); // the toggle follows the new current page
  });

  it("selecting the CURRENT item closes it too (no page change to piggyback on)", () => {
    const onSelect = vi.fn();
    const { container: c } = render(<Host onSelect={onSelect} apply={false} />);
    fireEvent.click(toggle(c));
    fireEvent.click(item(c, "a"));
    expect(onSelect).toHaveBeenCalledWith("a");
    expect(panel(c)).toBeNull();
  });

  it("a backdrop click closes it without selecting", () => {
    const onSelect = vi.fn();
    const { container: c } = render(<Host onSelect={onSelect} />);
    fireEvent.click(toggle(c));
    fireEvent.click(c.querySelector(".page-menu-backdrop") as HTMLElement);
    expect(panel(c)).toBeNull();
    expect(onSelect).not.toHaveBeenCalled();
  });

  it("Escape closes it", () => {
    const { container: c } = render(<Host onSelect={() => {}} />);
    fireEvent.click(toggle(c));
    fireEvent.keyDown(document.activeElement ?? document.body, { key: "Escape" });
    expect(panel(c)).toBeNull();
    // and a stray Escape while closed is harmless
    fireEvent.keyDown(document.body, { key: "Escape" });
    expect(panel(c)).toBeNull();
  });

  it("a `current` change from outside the menu (Back / hashchange) closes it", () => {
    const { container: c } = render(<Host onSelect={() => {}} />);
    fireEvent.click(toggle(c));
    expect(panel(c)).not.toBeNull();
    fireEvent.click(c.querySelector(".outside") as HTMLElement);
    expect(panel(c)).toBeNull();
    expect(toggle(c).textContent).toContain("Gamma");
  });

  it("aria-current='page' sits on the current item only", () => {
    const { container: c } = render(<Host onSelect={() => {}} />);
    fireEvent.click(toggle(c));
    expect(item(c, "a").getAttribute("aria-current")).toBe("page");
    expect(item(c, "b").hasAttribute("aria-current")).toBe(false);
    expect(item(c, "c").hasAttribute("aria-current")).toBe(false);
  });

  it("focus moves to the current item on open and back to the toggle on close (Escape, backdrop, select)", () => {
    const { container: c } = render(<Host onSelect={() => {}} />);
    fireEvent.click(toggle(c));
    expect(document.activeElement).toBe(item(c, "a"));
    fireEvent.keyDown(document.activeElement!, { key: "Escape" });
    expect(document.activeElement).toBe(toggle(c));

    fireEvent.click(toggle(c));
    fireEvent.click(c.querySelector(".page-menu-backdrop") as HTMLElement);
    expect(document.activeElement).toBe(toggle(c));

    fireEvent.click(toggle(c));
    fireEvent.click(item(c, "c"));
    expect(document.activeElement).toBe(toggle(c));
    fireEvent.click(toggle(c));
    expect(document.activeElement).toBe(item(c, "c")); // the NEW current item
  });

  it("the dirty dot shows on the toggle only when dirty; an item's badge renders inside its button", () => {
    const { container: c, rerender } = render(<Host onSelect={() => {}} />);
    expect(toggle(c).querySelector(".page-menu-dot")).toBeNull();
    rerender(<Host onSelect={() => {}} dirty />);
    expect(toggle(c).querySelector(".page-menu-dot")).not.toBeNull();
    fireEvent.click(toggle(c));
    expect(item(c, "b").querySelector(".test-badge")).not.toBeNull();
    expect(item(c, "a").querySelector(".test-badge")).toBeNull();
  });

  it("never renders [data-page] or .tab elements and pushes no history entries", () => {
    const before = history.length;
    const { container: c } = render(<Host onSelect={() => {}} />);
    const sheet = () => c.querySelector("header") as HTMLElement; // the ☰ portal target — the strip beside it is .tab by design, the sheet must stay clean
    const none = () => expect(sheet().querySelectorAll("[data-page], .tab").length).toBe(0);
    none();
    fireEvent.click(toggle(c));
    none();
    fireEvent.click(item(c, "b"));
    fireEvent.click(toggle(c));
    fireEvent.keyDown(document.body, { key: "Escape" });
    none();
    expect(history.length).toBe(before);
  });
});

describe("NavBar in the client App", () => {
  it("sits in the header, switches pages through the store (hash follows), and its footer carries version + change token", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const root = view.container;
    const t = root.querySelector("header .page-menu-toggle") as HTMLButtonElement;
    expect(t).not.toBeNull();
    expect(t.textContent).toContain("Connection");
    expect(root.querySelector(".tab-bar .page-menu-toggle, .tab-bar [data-menu-page]")).toBeNull();

    act(() => t.click());
    // plan #124 collapsed the eight tabs into four — Traffic keeps the routing id, Devices the firewall one
    expect([...root.querySelectorAll("#page-menu [data-menu-page]")].map((b) => b.getAttribute("data-menu-page"))).toEqual([
      "connection",
      "routing",
      "firewall",
      "diagnostics",
    ]);
    expect([...root.querySelectorAll("#page-menu li > button")].map((b) => b.textContent?.replace(/•|new/g, "").trim())).toEqual([
      "Connection",
      "Traffic",
      "Devices",
      "Diagnostics",
    ]);
    const footer = root.querySelector("#page-menu .page-menu-footer") as HTMLElement;
    expect(footer.textContent).toMatch(/^v/); // the version string, same text as the header's #ver
    expect(footer.textContent).toContain((root.querySelector("#ver") as HTMLElement).textContent);
    expect(footer.querySelector("#ver, #logout")).toBeNull(); // copies, not duplicate ids
    expect([...footer.querySelectorAll("button")].map((b) => b.textContent)).toEqual(["change token"]);

    act(() => (root.querySelector('[data-menu-page="routing"]') as HTMLButtonElement).click());
    await settle();
    expect(location.hash).toBe("#/routing");
    expect(root.querySelector("#page-menu")).toBeNull();
    expect(t.textContent).toContain("Traffic");
    expect(root.querySelector('[data-page="routing"]')?.getAttribute("aria-current")).toBe("page"); // the real navbar agrees

    act(() => t.click());
    act(() => (root.querySelector("#page-menu .page-menu-footer button") as HTMLButtonElement).click());
    await settle();
    expect(root.querySelector("#app")).toBeNull(); // change token → back to the gate, like #logout
  });

  it("the desktop strip renders the same four items with their labels (plan #124)", async () => {
    stubServer();
    const { view } = await renderAuthed();
    const strip = view.container.querySelector(".tab-bar") as HTMLElement;
    expect([...strip.querySelectorAll("button")].map((b) => [b.getAttribute("data-page"), b.textContent?.replace(/•|new/g, "").trim()])).toEqual([
      ["connection", "Connection"],
      ["routing", "Traffic"],
      ["firewall", "Devices"],
      ["diagnostics", "Diagnostics"],
    ]);
  });

  it("badges ride the page their card lives on: update chip + DNS draft dot on Connection, in both nav forms (plan #124)", async () => {
    stubServer({ "/api/update": { state: "update-available", version: "2.0", currentVersion: "1.0", latestVersion: "2.0", autoUpdate: false } });
    const { view } = await renderAuthed();
    const root = view.container;
    expect(root.querySelector('[data-page="connection"] .badge')?.textContent).toBe("new");
    expect(root.querySelector('[data-page="connection"] .dirty-dot')).toBeNull(); // clean until a DNS draft stands
    expect(root.querySelector('[data-page="routing"] .badge')).toBeNull(); // Traffic carries only its unsaved dot, when drafts stand

    fireEvent.change(root.querySelector("#dns-mode") as HTMLSelectElement, { target: { value: "dns-forwarding" } });
    expect(root.querySelector('[data-page="connection"] .dirty-dot')?.getAttribute("aria-label")).toBe("unsaved DNS settings");

    act(() => (root.querySelector("header .page-menu-toggle") as HTMLButtonElement).click());
    expect(root.querySelector('[data-menu-page="connection"] .badge')?.textContent).toBe("new"); // the ☰ sheet carries the same badges
    expect(root.querySelector('[data-menu-page="connection"] .dirty-dot')).not.toBeNull();
  });

  it("unsaved Traffic edits: the Traffic item carries the dot; the toggle shows it only while another page is open", async () => {
    stubServer({
      "/api/routing": {
        localSubnets: [],
        exitNodes: { default: "", rules: [{ id: "r1", pattern: "a\\.com", gateway: "gw1" }], apps: [], domainOff: [], appOff: [] },
      },
    });
    const { view } = await renderAuthed();
    const root = view.container;
    const t = root.querySelector("header .page-menu-toggle") as HTMLButtonElement;
    act(() => (root.querySelector('[data-page="routing"]') as HTMLButtonElement).click());
    await settle();
    act(() => (root.querySelector("#domain-section-gw1 button[aria-expanded]") as HTMLButtonElement).click());
    fireEvent.change(root.querySelector<HTMLInputElement>("#exit-rules .er-pattern")!, { target: { value: "x\\.com" } });
    expect(root.querySelector('[data-page="routing"] .dirty-dot')).not.toBeNull(); // the real navbar's dot, untouched
    expect(t.querySelector(".page-menu-dot")).toBeNull(); // on Routing itself the toggle stays clean

    act(() => t.click());
    expect(root.querySelector('[data-menu-page="routing"] .dirty-dot')).not.toBeNull(); // the item badge
    act(() => (root.querySelector('[data-menu-page="connection"]') as HTMLButtonElement).click());
    await settle();
    expect(t.querySelector(".page-menu-dot")).not.toBeNull(); // elsewhere, the toggle warns
  });
});
