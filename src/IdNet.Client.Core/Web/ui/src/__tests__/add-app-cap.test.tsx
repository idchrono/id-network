// Plan #74 AC 9 — the "+ add app" picker's render cap, driven through the real App with a realistic 500-app inventory
// (the audit measured ~1500 rendered <Button>s per keystroke on a full host). Since plan static-exit-node-groups the picker has no
// group picker at all: it opens from ONE static section header ("+ add app" = #add-app-<gateway>) and every pick joins that section.
// Pinned here:
// - the modal opens pinned to the section that opened it (its label is in the title and in the note);
// - an empty query renders AT MOST the cap (200) pick buttons plus the dim tail line "…and N more — refine the search";
// - the cap is on RENDER only: a query that narrows below it renders EVERY match, including apps sitting beyond the cap
//   in the inventory (the server-of-truth list is filtered whole before slicing);
// - a pick still adds to the draft ("added — press Save", the member row appears under its section, nothing is PUT), as before.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  document.body.innerHTML = ""; // modals rendered outside the container go too
});

const GATEWAYS = [{ nodeId: "gw1", name: "frankfurt", overlayIp: "10.0.0.11" }];
const LINUX = { name: "Linux", apps: true, localExit: true, appExitNodes: true };
// 500 AppEntry[]: 497 fillers ("Filler 000"…"Filler 496") and three "zebra" apps at the TAIL — zebra3 is inventory #500,
// far beyond the 200 render cap, so only the query can reach it.
const FILLERS = Array.from({ length: 497 }, (_, i) => ({ label: `Filler ${String(i).padStart(3, "0")}`, package: `com.filler${String(i).padStart(3, "0")}.desktop` }));
const ZEBRAS = [
  { label: "Zebra One", package: "com.animal.zebra1.desktop" },
  { label: "Zebra Two", package: "com.animal.zebra2.desktop" },
  { label: "Zebra Three", package: "com.animal.zebra3.desktop" },
];
const INVENTORY = [...FILLERS, ...ZEBRAS];
// Nothing assigned yet, so all 500 apps are candidates — the cap line then names exactly the 300 the query hides.
const ROUTING = {
  localSubnets: [],
  routeMode: "full",
  exitNodes: { default: "", rules: [], apps: [], domainOff: [], appOff: [] },
};

const dialog = () => document.querySelector('[role="dialog"]');
const puts = (fm: ReturnType<typeof stubServer>) => fm.mock.calls.filter(([p, init]) => p === "/api/routing" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));

async function openAddApp() {
  const fetchMock = stubServer({
    "/api/state": { state: "connected", status: "connected", peers: [], appVersion: "1.0", platform: LINUX, gateways: GATEWAYS, routeMode: "full" },
    "/api/routing": ROUTING,
    "/api/apps": { apps: INVENTORY },
  });
  history.replaceState(null, "", "/#/routing");
  const { view } = await renderAuthed();
  await settle();
  const c = view.container;
  act(() => (c.querySelector("#add-app-gw1") as HTMLButtonElement).click()); // the frankfurt section's own "+ add app"
  const dlg = dialog()!;
  const picks = () => [...dlg.querySelectorAll("[id^='add-app-pick-']")];
  return { c, dlg, fetchMock, picks };
}

describe("AddAppModal render cap (plan #74)", () => {
  it("opens pinned to the section whose header was clicked — its label in the title, no group picker", async () => {
    const { dlg } = await openAddApp();
    expect(dlg.textContent).toContain("Add an app — frankfurt");
    expect(dlg.querySelector("#add-app-group")).toBeNull(); // plan static-exit-node-groups: the picker is gone, the section is already picked
    expect(dlg.querySelector("#add-app-search")).not.toBeNull();
  });

  it("500 apps, empty query: 200 pick buttons + the '…and 300 more — refine the search' tail line; nothing beyond the cap is rendered", async () => {
    const { dlg, picks } = await openAddApp();
    expect(picks()).toHaveLength(200);
    expect(dlg.querySelector("#add-app-more")!.textContent).toBe("…and 300 more — refine the search");
    expect(dlg.querySelector("#add-app-more")!.classList.contains("dim")).toBe(true);
    // inventory #500 is not in the DOM while the cap line says so
    expect(dlg.querySelector('[id="add-app-pick-com.animal.zebra3.desktop"]')).toBeNull();
  });

  it("the query filters the WHOLE inventory: 'zebra' narrows below the cap and renders all three matches — incl. the one beyond it", async () => {
    const { dlg, picks } = await openAddApp();
    fireEvent.change(dlg.querySelector("#add-app-search")!, { target: { value: "zebra" } });
    expect(picks().map((b) => b.id.slice("add-app-pick-".length))).toEqual(["com.animal.zebra1.desktop", "com.animal.zebra2.desktop", "com.animal.zebra3.desktop"]);
    expect(dlg.querySelector("#add-app-more")).toBeNull(); // nothing hidden — the cap line is gone
    fireEvent.change(dlg.querySelector("#add-app-search")!, { target: { value: "zebraa" } }); // past the last match: the empty state, not the cap line
    expect(dlg.querySelector("#add-app-empty")!.textContent).toBe("no app matches the search");
  });

  it("a pick found past the cap by the query still adds to the draft — 'added — press Save', the member lands in that section, nothing is PUT", async () => {
    const { c, dlg, fetchMock } = await openAddApp();
    fireEvent.change(dlg.querySelector("#add-app-search")!, { target: { value: "zebra" } });
    act(() => (dlg.querySelector('[id="add-app-pick-com.animal.zebra3.desktop"]') as HTMLButtonElement).click());
    expect(dlg.querySelector("#add-app-added")!.textContent).toBe("Zebra Three added to “frankfurt” — press Save to keep it");
    act(() => (dlg.querySelector("#add-app-close") as HTMLButtonElement).click());
    expect(dialog()).toBeNull();
    const member = c.querySelector("#app-groups tr[data-app='com.animal.zebra3.desktop']")!; // the section unfolded to show it
    expect(member).not.toBeNull();
    expect(member.textContent).toContain("Zebra Three"); // label + id, not the bare package
    // its own header row is the one directly above every member of that section
    expect(member.previousElementSibling!.id).toBe("app-section-gw1");
    expect(document.getElementById("app-remove-com.animal.zebra3.desktop")!.getAttribute("title")).toBe("remove Zebra Three from the frankfurt section");
    expect(puts(fetchMock)).toEqual([]); // a draft — nothing sent
  });
});
