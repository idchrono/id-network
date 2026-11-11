// plan #125 C3 (task 13, server half): the count + "show more" row under the clients table is the kit centered
// grid-toolbar — one cell per control, the button on its own max-content track. The contract is the markup:
// wrapper classes + direct cells, identical for two different count fixtures (the C3 claim: content length
// never reshuffles the tracks).
import { cleanup, fireEvent, render } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { AdminProvider } from "../store";
import { settle, stubServer } from "./fakeServer";
import type { BackupsResponse, ClientRow } from "../types";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const manyClients = (n: number): ClientRow[] =>
  Array.from({ length: n }, (_, i) => ({
    clientId: `c-${i}`, name: `device-${i}`, nodeIdHex: (i + 1).toString(16).padStart(4, "0"),
    online: i % 3 === 0, overlayIp: `100.64.0.${(i % 250) + 2}`, lastSeenUtc: "2026-01-15T11:59:00.000Z",
  }));

async function bootOverview(clients: ClientRow[]) {
  vi.stubGlobal("fetch", vi.fn(stubServer({ "/api/clients": { clients } })));
  const view = render(createElement(AdminProvider, null, createElement(App)));
  await settle();
  const tab = [...document.querySelectorAll<HTMLElement>(".tab-bar .tab")].find((b) => b.textContent === "Overview")!;
  fireEvent.click(tab);
  await settle();
  return view.container;
}

const shape = (bar: Element) => [...bar.children].map((el) => `${el.tagName}:${el.className.split(" ")[0] || "text"}`);

describe("clients-page row is a grid-toolbar (plan #125 C3)", () => {
  it("#clients-page renders its cells inside a centered grid-toolbar, unchanged across count fixtures", async () => {
    const c = await bootOverview(manyClients(25));
    const bar = c.querySelector("#clients-page");
    expect(bar, "the paging row renders past one page").not.toBeNull();
    expect(bar!.classList.contains("grid-toolbar"), "kit wrapper class").toBe(true);
    expect(bar!.classList.contains("gt-center"), "centered tracks (the row keeps its centered look)").toBe(true);
    const kids = [...bar!.children];
    expect(kids.map((k) => k.tagName)).toEqual(["SPAN", "BUTTON"]); // count cell | action cell — direct cells, no wrappers
    expect((kids[0] as HTMLElement).textContent).toBe("showing 20 of 25");

    const before = shape(bar!);
    cleanup();
    vi.unstubAllGlobals();
    const c2 = await bootOverview(manyClients(45)); // a longer count string…
    const bar2 = c2.querySelector("#clients-page")!;
    expect(shape(bar2)).toEqual(before); // …changes nothing about the cell structure
    expect(bar2.textContent).toContain("of 45");
  });
});

describe("server row-action cells share the kit track markup (plan #125 C4)", () => {
  it("#clients: every row's action controls are direct cells of the kit .row-actions td", async () => {
    const c = await bootOverview(manyClients(2));
    const table = c.querySelector<HTMLTableElement>("#clients")!;
    const cells = [...table.querySelectorAll("td.row-actions")];
    expect(cells.length).toBe(2);
    for (const cell of cells) {
      const controls = [...cell.querySelectorAll("button, a")];
      expect(controls.length).toBeGreaterThan(0); // details/rename/revoke — whatever the row allows
      for (const el of controls) expect(el.parentElement).toBe(cell); // direct grid cells — no wrapper spans
    }
  });

  it("Backups archives: the download LINK and the delete button are direct cells of the same row-actions grid", async () => {
    vi.stubGlobal("fetch", vi.fn(stubServer({
      "/api/clients": { clients: [] },
      "/api/backups": {
        config: { enabled: false, intervalHours: 24, keep: 7, directory: "" },
        running: false,
        backups: [
          { fileName: "config-2026-01-15-0300.zip", createdAtUtc: "2026-01-15T03:00:00.000Z", sizeBytes: 1024, sha256: "ab".repeat(32) },
          { fileName: "config-2026-01-16-0300.zip", createdAtUtc: "2026-01-16T03:00:00.000Z", sizeBytes: 1030, sha256: "cd".repeat(32) },
        ],
      } satisfies BackupsResponse,
    })));
    const view = render(createElement(AdminProvider, null, createElement(App)));
    await settle();
    const tab = [...document.querySelectorAll<HTMLElement>(".tab-bar .tab")].find((b) => b.textContent === "Maintenance")!;
    fireEvent.click(tab);
    await settle();
    const cells = [...view.container.querySelectorAll("td.row-actions")];
    expect(cells.length).toBe(2); // one per archive row
    for (const cell of cells) {
      const link = cell.querySelector("a");
      expect(link, "the download control is a real link in the cell").not.toBeNull();
      expect(link!.parentElement).toBe(cell);
      for (const el of cell.querySelectorAll("button")) expect(el.parentElement).toBe(cell);
    }
  });
});
