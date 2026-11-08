// The mobile markup conventions (plan mobile-responsive-web-ui task 04) that responsive.css's compact card tables rely on, swept over
// every tab with data that gives each table at least one row: (a) every <table> is a card table (`rt`) with explicit ARIA roles —
// display:block in compact drops native table semantics; (b) every td carries a data-label equal to the header text of its column
// (rowSpan-aware: the Downloads version cell spans its release's artifact rows; "" for header-less action columns); (c) a button with
// no visible text names itself through a .btn-label or an aria-label. Server tables also sit in a .table-wrap scroller for medium widths.
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BackupsResponse, ClientRow, DashboardResponse, DownloadsResponse, ProxySettings } from "../types";
import { renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const TABS = ["Dashboard", "Devices", "Logs", "Proxy", "Security", "Downloads", "Backups"]; // every tab the TabBar lists, in its #84 frequency-of-use order (NavBar.tsx owns the order; this sweep just follows the labels)

const clients: ClientRow[] = [
    { clientId: "c-1", name: "laptop", nodeIdHex: "aa01", online: true, overlayIp: "10.0.0.2", clientVersion: "1.0", gateway: true, transport: "tcp", exitTraffic: { aa01: { txBytes: 1, rxBytes: 2 } } },
    { clientId: "c-2", name: "phone", nodeIdHex: "bb02" },
];
const backups: BackupsResponse = {
    config: { enabled: true, intervalHours: 24, keep: 7, directory: "" },
    running: false,
    backups: [{ fileName: "b1.tar.gz", createdAtUtc: "2026-01-01T00:00:00Z", sizeBytes: 1024, sha256: "ab".repeat(32) }],
};
const downloads: DownloadsResponse = {
    enabled: true,
    dir: "/srv/dl",
    versions: [
        {
            version: "2026.01.01.000000",
            latest: true,
            artifacts: [
                { platform: "win-x64", file: "idnet.exe", sha256: "cd".repeat(32), size: 2048 },
                { platform: "linux-x64", file: "idnet", sha256: "ef".repeat(32), size: 4096 }, // a second row: its first td sits under the rowSpan'd version cell
            ],
        },
    ],
};
const proxy: ProxySettings = {
    enabled: true,
    port: 1080,
    httpEnabled: false,
    httpPort: 3128,
    username: "alice",
    hasPassword: true,
    allowMode: "selected",
    allowedDevices: ["aa01"],
    status: { state: "listening", listeners: [{ protocol: "socks5", endpoint: "100.64.0.1:1080", activeConnections: 0 }] },
};
// A full dashboard payload (plan sqlite-storage-and-server-dashboard task 10): host block with two history points so
// sparklines render, plus one named device with an exit sub-line and one unnamed id without — both month columns filled.
const dashboard: DashboardResponse = {
    generatedAtUtc: "2026-01-15T12:00:00.000Z",
    host: {
        cpuPct: 12.5, ramUsedBytes: 2_000_000_000, ramTotalBytes: 8_000_000_000,
        swapUsedBytes: 300_000_000, swapTotalBytes: 2_000_000_000,
        diskFreeBytes: 12_345_678, diskTotalBytes: 99_000_000_000, diskPath: "/var/lib/idnet",
        loadAvg: [0.12, 0.08, 0.03], rangeHours: 1, bucketSeconds: 60,
        history: [
            { tsUtc: "2026-01-15T11:55:00.000Z", cpuPct: 8, ramUsedBytes: 1_900_000_000, swapUsedBytes: 250_000_000 },
            { tsUtc: "2026-01-15T12:00:00.000Z", cpuPct: 12.5, ramUsedBytes: 2_000_000_000, swapUsedBytes: 300_000_000 },
        ],
    },
    traffic: {
        currentMonth: "2026-01", previousMonth: "2025-12",
        rows: [
            { nodeIdHex: "aa01bb02cc03dd04", name: "laptop", current: { txBytes: 100, rxBytes: 200, exitTxBytes: 40, exitRxBytes: 50 }, previous: { txBytes: 10, rxBytes: 20, exitTxBytes: 0, exitRxBytes: 0 } },
            { nodeIdHex: "bb02cc03dd04ee05", current: { txBytes: 1, rxBytes: 2, exitTxBytes: 0, exitRxBytes: 0 }, previous: { txBytes: 0, rxBytes: 0, exitTxBytes: 0, exitRxBytes: 0 } },
        ],
    },
};
const SEED = { "/api/clients": { clients }, "/api/backups": backups, "/api/downloads": downloads, "/api/proxy": proxy, "/api/dashboard": dashboard };

/** Each body td paired with its LOGICAL column index — earlier rowSpan/colSpan cells push later cells right, like the browser lays them out. */
function cellsWithColumns(table: HTMLTableElement): { tr: Element; td: HTMLTableCellElement; col: number }[] {
    const out: { tr: Element; td: HTMLTableCellElement; col: number }[] = [];
    let occupied: number[] = []; // per column: how many more rows a rowSpan above still covers
    for (const tr of table.querySelectorAll("tbody tr")) {
        const busy = occupied.map((n) => n > 0);
        occupied = occupied.map((n) => Math.max(0, n - 1));
        let col = 0;
        for (const td of tr.querySelectorAll<HTMLTableCellElement>(":scope > td")) {
            while (busy[col]) col++;
            out.push({ tr, td, col });
            for (let c = col; c < col + td.colSpan; c++) if (td.rowSpan > 1) occupied[c] = td.rowSpan - 1;
            col += td.colSpan;
        }
    }
    return out;
}

function checkRoles(where: string): void {
    for (const table of document.querySelectorAll("table")) {
        const name = `${where}: table#${table.id || "?"}`;
        expect(table.classList.contains("rt"), `${name} has class rt`).toBe(true); // (a)
        expect(table.getAttribute("role"), `${name} role`).toBe("table");
        expect(table.parentElement?.classList.contains("table-wrap"), `${name} sits in a .table-wrap`).toBe(true);
        for (const g of table.querySelectorAll("thead, tbody")) expect(g.getAttribute("role"), `${name} ${g.tagName} role`).toBe("rowgroup");
        for (const tr of table.querySelectorAll("tr")) expect(tr.getAttribute("role"), `${name} tr role`).toBe("row");
        for (const th of table.querySelectorAll("th")) expect(th.getAttribute("role"), `${name} th role`).toBe("columnheader");
        for (const td of table.querySelectorAll("td")) expect(td.getAttribute("role"), `${name} td role`).toBe("cell");
    }
}

function checkLabels(where: string): void {
    for (const table of document.querySelectorAll("table")) {
        const headers = [...table.querySelectorAll("thead th")].map((th) => (th.textContent ?? "").trim());
        for (const { tr, td, col } of cellsWithColumns(table)) {
            if (tr.classList.contains("rt-section")) continue; // section-header rows are exempt
            expect(td.getAttribute("data-label"), `${where}: table#${table.id || "?"} row "${(tr.textContent ?? "").trim()}" column ${col}`).toBe(headers[col]); // (b)
        }
    }
}

function checkButtons(where: string): void {
    for (const b of document.querySelectorAll("button")) {
        const clone = b.cloneNode(true) as HTMLElement;
        for (const l of clone.querySelectorAll(".btn-label")) l.remove();
        if ((clone.textContent ?? "").trim()) continue; // has visible text of its own
        const label = (b.querySelector(".btn-label")?.textContent ?? "").trim() || (b.getAttribute("aria-label") ?? "").trim();
        expect(label, `${where}: icon-only button ${b.outerHTML.slice(0, 120)} needs a .btn-label or aria-label`).not.toBe(""); // (c)
    }
}

/** Signs in on SEED and opens every tab (pages mount per tab), running `check` on each; returns how many table rows each tab showed. */
async function sweep(check: (where: string) => void): Promise<Record<string, number>> {
    await renderAuthed(SEED);
    const rows: Record<string, number> = {};
    for (const label of TABS) {
        const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === label);
        if (!btn) throw new Error(`the ${label} tab is missing from the tab bar`);
        fireEvent.click(btn);
        await settle(); // the page's mount-time GETs land before the checks run
        rows[label] = document.querySelectorAll("table tbody tr").length;
        check(label);
    }
    return rows;
}

describe("responsive conventions", () => {
    it("every table is an rt card table with explicit ARIA roles inside a .table-wrap (a)", async () => {
        await sweep(checkRoles);
    });

    it("every td carries data-label = its column header text (b)", async () => {
        await sweep(checkLabels);
    });

    it("every icon-only button has a .btn-label or aria-label (c)", async () => {
        await sweep(checkButtons);
    });

    it("the seed renders each table-bearing tab with rows", async () => {
        const rows = await sweep(() => {});
        // The sweep is only meaningful if the tables had rows to check. Plan #84 task 07 moved the traffic table
        // from Dashboard to Devices: the Dashboard renders no table at all now (host tiles + mesh card), Devices
        // counts 2 client rows + 2 traffic rows with this seed.
        expect(rows).toMatchObject({ Dashboard: 0, Devices: 4, Backups: 1, Downloads: 2 });
    });

    it("aria-current=\"page\" sits on exactly the active .tab-bar .tab and follows a click (plan #60)", async () => {
        await renderAuthed(SEED); // renders through the fakeServer harness, Dashboard being the landing tab
        const check = (active: string): void => {
            const tabs = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")];
            const marked = tabs.filter((b) => b.hasAttribute("aria-current")); // exactly one aria-current in the whole strip…
            expect(marked.map((b) => [b.textContent, b.getAttribute("aria-current")])).toEqual([[active, "page"]]); // …on the active tab, with value "page" — every other .tab has none
        };
        check("Dashboard");
        const devices = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Devices");
        if (!devices) throw new Error("the Devices tab is missing from the tab bar");
        fireEvent.click(devices); // the real entry point: switching through the strip
        await settle();
        check("Devices");
    });

    it("the wide-table convention (plan #100): #clients carries .wide and responsive.css keeps what .wide triggers (jsdom has no layout, so the rule text is pinned; physical sweep: demo fixture at 601/768/900 px)", async () => {
        await renderAuthed(SEED); // the Dashboard is the landing tab — the audited table lives on Devices, so click there
        const devices = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Devices");
        if (!devices) throw new Error("the Devices tab is missing from the tab bar");
        fireEvent.click(devices);
        await settle();
        expect(document.querySelector("#clients")?.classList.contains("wide"), "#clients is marked .wide — its actions clipped at 768 px").toBe(true);
        expect(document.querySelector("#traffic")?.classList.contains("wide"), "#traffic has no action column — it stays a plain table").toBe(false);

        let dir = process.cwd(); // vitest runs from the server workspace; walk up to the repo root, then the kit
        let css = "";
        for (let up = 0; up < 8 && !css; up++) {
            const p = join(dir, "packages/ui/src/responsive.css");
            if (existsSync(p)) css = readFileSync(p, "utf8");
            else dir = join(dir, "..");
        }
        expect(css.length, "packages/ui/src/responsive.css located").toBeGreaterThan(0);
        // up to < 840 px a .wide table renders as the compact cards (the mirror of the < 600 block, which keeps converting all .rt tables)
        const cards = /@media \(max-width: 839\.98px\) \{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "";
        expect(cards.length, "(max-width: 839.98px) block located").toBeGreaterThan(0);
        expect(cards, "the .wide table becomes a block of row-cards").toContain("table.rt.wide { display: block");
        expect(cards, "the card lines keep the td[data-label] caption contract").toContain('table.rt.wide td[data-label]:not([data-label=""])::before');
        expect(cards, "the row actions land in a wrapping action bar").toContain("table.rt.wide td.row-actions { justify-content: flex-end");
        // 840–1199.98 the table stays a table — its actions column pins to the scroller's right edge behind an edge shadow
        const pin = /@media \(min-width: 840px\) and \(max-width: 1199\.98px\) \{([\s\S]*?)\n\}/.exec(css)?.[1] ?? "";
        expect(pin.length, "(min-width: 840px) and (max-width: 1199.98px) block located").toBeGreaterThan(0);
        expect(pin, "the pinned column = head cell + actions cell").toContain("table.rt.wide th:last-child, table.rt.wide td.row-actions");
        expect(pin, "pinned to the right edge of the .table-wrap scroller").toContain("position: sticky; right: 0");
        expect(pin, "opaque over the content sliding under it").toContain("background: var(--panel)");
        expect(pin, "the edge shadow that announces the hidden columns").toContain("box-shadow:");
    });
});
