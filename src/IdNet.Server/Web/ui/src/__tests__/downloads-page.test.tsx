// Downloads tab on the admin SPA (plan #27): every artifact row carries exactly one ghost download anchor pointing at the
// public /downloads/{version}/{file} route with a download attribute named after the file — no query string or credential ever —
// and when the endpoint is off there are zero such anchors anywhere while the off-state explainer still renders.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DownloadsResponse } from "../types";
import { ADMIN_TOKEN, expireSession, renderAtGate, renderAuthed, settle, VALID_CODE } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const downloadsOn: DownloadsResponse = {
    enabled: true,
    dir: "/var/lib/idnet/downloads",
    versions: [
        {
            version: "2025.10.31.120000", // latest release first, like the server answers newest-first
            latest: true,
            artifacts: [
                { platform: "linux-x64", file: "idnet-client-linux-x64", sha256: "a".repeat(64), size: 8_388_608 },
                { platform: "windows", file: "idnet-client-win.exe", sha256: "b".repeat(64), size: 9_437_184 },
            ],
        },
        {
            version: "2025.10.28.091500",
            artifacts: [
                { platform: "macos", file: "idnet-client-mac", sha256: "c".repeat(64), size: 7_340_032 },
                { platform: "android", file: "idnet-client-android.apk", sha256: "d".repeat(64), size: 6_291_456 },
            ],
        },
    ],
};

const downloadsOff: DownloadsResponse = { enabled: false, dir: "/var/lib/idnet/downloads", versions: [] };

async function openTab(label: string): Promise<void> {
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === label);
    if (!btn) throw new Error(`the ${label} tab is missing from the tab bar`);
    fireEvent.click(btn);
    await settle(); // the page's mount-time GETs land before assertions run
}

describe("downloads page", () => {
    it("every artifact row carries one ghost download anchor with a plain /downloads/{version}/{file} href and no query string", async () => {
        await renderAuthed({ "/api/downloads": downloadsOn });
        await openTab("Maintenance");

        // rows render in seed order (versions outer, artifacts inner) — zip them against the expected pairs
        const expected = downloadsOn.versions.flatMap((v) => v.artifacts.map((a) => ({ version: v.version, file: a.file })));
        const rows = [...document.querySelectorAll("tbody tr")];
        expect(rows).toHaveLength(expected.length); // 2 releases × 2 artifacts → four rows

        for (let i = 0; i < rows.length; i++) {
            const { version, file } = expected[i];
            const anchors = [...rows[i].querySelectorAll<HTMLAnchorElement>("a.ghost")];
            expect(anchors).toHaveLength(1); // exactly one per artifact row…
            const [link] = anchors;
            expect(link.getAttribute("href")).toBe(window.location.origin + "/downloads/" + version + "/" + file); // …pointing at the public route
            expect(link.getAttribute("download")).toBe(file); // browser saves it under its own name
            expect(link.getAttribute("href") ?? "").not.toContain("?"); // no query string / credential ever on this public surface
            expect(rows[i].querySelector('[data-label="file"]')?.textContent).toContain(file); // the plain name is still shown next to it
        }

        expect(document.querySelectorAll("a.ghost")).toHaveLength(expected.length); // none of them live outside the table either
    });

    it("with the endpoint off there are zero download anchors while the off-state explainer stays", async () => {
        await renderAuthed({ "/api/downloads": downloadsOff });
        await openTab("Maintenance");

        expect(document.querySelectorAll("a[download]")).toHaveLength(0); // no download anchor anywhere in the document
        expect(document.querySelectorAll(".card.page a.ghost")).toHaveLength(0); // and none inside the page card itself
        expect(document.body.textContent).toContain("The download endpoint is off"); // the existing explainer paragraph renders instead
        expect(document.body.textContent).toContain("Flip the switch above"); // spec #236: the endpoint switch is the way to start it — no CLI flags anymore
    });

    // plan #92 — the sha-256 cell is the kit ShaCell: the 16-char prefix stands in for the hash, one click
    // puts the FULL hash on the clipboard, and the page's toast fires through ShaCell's onCopied hook (the
    // button itself never flips here — the admin pages report with the toast, the public page flips).
    it("the sha-256 cell shows the 16-char prefix, copies the full hash on click and toasts \"sha-256 copied\"", async () => {
        await renderAuthed({ "/api/downloads": downloadsOn });
        await openTab("Maintenance");

        const writeText = vi.fn(() => Promise.resolve());
        vi.stubGlobal("navigator", { userAgent: "jsdom", platform: "", clipboard: { writeText } });

        const cell = document.querySelector('[data-label="sha-256"]') as HTMLTableCellElement;
        expect(cell.textContent).toContain("aaaaaaaaaaaaaaaa…"); // 16 chars + ellipsis — not the 64-char wall
        expect(cell.textContent).not.toContain("a".repeat(64)); // the full hash is never rendered as text
        fireEvent.click(cell.querySelector("button") as HTMLButtonElement);

        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("sha-256 copied"));
        expect(writeText).toHaveBeenCalledWith("a".repeat(64)); // the complete hash, not the visible prefix
    });
});

// Plan #38 task 09 — the "update source for clients" section: the operator sees the BaseUrl clients are announced, can fill
// this page's own /downloads/ address, save or clear it through PUT /api/downloads/source (fakeServer mirrors the route),
// cannot touch it while --public-url pins it, and is warned whenever clients would fetch updates over plain http.
describe("downloads page — update source for clients", () => {
    const urlInput = () => document.querySelector<HTMLInputElement>("#dl-source-url")!;
    const warning = () => document.querySelector("#dl-source-http-warning");
    const meshHint = () => document.querySelector("#dl-source-default");
    const button = (label: string) => {
        const btn = [...document.querySelectorAll<HTMLButtonElement>("#dl-source button")].find((b) => b.textContent?.trim() === label);
        if (!btn) throw new Error(`no "${label}" button in the update-source section`);
        return btn;
    };
    const sourcePuts = (fetchMock: ReturnType<typeof vi.fn>) =>
        fetchMock.mock.calls
            .filter(([path, init]) => String(path) === "/api/downloads/source" && (init as RequestInit | undefined)?.method === "PUT")
            .map(([, init]) => JSON.parse(String((init as RequestInit).body)) as unknown);
    // The section's GET only starts once the catalog GET rendered the enabled branch — wait for its answer, not a fixed tick.
    const openSource = async () => {
        await openTab("Maintenance");
        await waitFor(() => expect(document.querySelector('#dl-source[data-loaded="1"]')).not.toBeNull());
    };

    it("seeds the field from the stored value of an https source without the cleartext warning — and renders no effective-URL echo", async () => {
        const stored = "https://vpn.example.com/downloads/";
        await renderAuthed({ "/api/downloads": downloadsOn, "/api/downloads/source": { publicUrl: stored, effectiveBaseUrl: stored, pinned: false } });
        await openSource();

        expect(document.querySelector("#dl-source-effective")).toBeNull(); // the "clients get" line and its copy button are gone
        expect(urlInput().value).toBe(stored); // the field starts from the stored value
        expect(urlInput().disabled).toBe(false);
        expect(warning()).toBeNull(); // https → no warning
    });

    it("'use this page's address' fills origin + /downloads/, save PUTs it and clear reverts to the mesh default", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn }); // nothing stored yet → the http mesh root
        await openSource();
        expect(urlInput().value).toBe("");
        // plan #84 AC3 — unset source + cleartext mesh default: ONE combined hint carrying both halves, never dim hint + warn stacked
        expect(document.querySelectorAll("#dl-source-default, #dl-source-http-warning")).toHaveLength(1);
        expect(meshHint()).toBeNull();
        expect(warning()?.textContent).toContain("reachable only by clients that are already connected"); // the mesh caveat
        expect(warning()?.textContent).toContain("plain http"); // and the cleartext half, naming the consequence (AC4)
        expect(warning()?.textContent).toContain("clients could install binaries an attacker swapped on the way");

        fireEvent.click(button("use this page's address"));
        const pageRoot = `${window.location.origin}/downloads/`;
        expect(urlInput().value).toBe(pageRoot);

        fireEvent.click(button("save"));
        await settle();
        expect(sourcePuts(fetchMock)).toEqual([{ publicUrl: pageRoot }]); // exactly the filled value goes out
        expect(urlInput().value).toBe(pageRoot); // the server's normalized answer seeds the field again
        expect(document.querySelector("#dl-source-error")?.textContent).toBe("");
        expect(meshHint()).toBeNull(); // a stored source replaces the mesh default, so its caveat goes

        fireEvent.click(button("clear"));
        await settle();
        expect(sourcePuts(fetchMock)).toEqual([{ publicUrl: pageRoot }, { publicUrl: null }]); // clear sends an explicit null
        expect(urlInput().value).toBe("");
        expect(meshHint()).toBeNull(); // the mesh caveat no longer renders beside the warn — it merged into…
        expect(warning()).not.toBeNull(); // …the single combined hint again
    });

    it("an invalid URL is refused inline with the server's message and the announced source stays as it was", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn });
        await openSource();

        fireEvent.change(urlInput(), { target: { value: "ftp://files.example.com/downloads/" } });
        fireEvent.click(button("save"));
        await settle();

        expect(sourcePuts(fetchMock)).toEqual([{ publicUrl: "ftp://files.example.com/downloads/" }]);
        expect(document.querySelector("#dl-source-error")?.textContent).toContain("is not an absolute http(s) URL");
    });

    it("pinned by the server option: the field echoes nothing, sits disabled under the note, and nothing can be sent", async () => {
        const pin = "https://pinned.example.com/downloads/";
        const { fetchMock } = await renderAuthed({
            "/api/downloads": downloadsOn,
            "/api/downloads/source": { publicUrl: "https://stored.example.com/downloads/", effectiveBaseUrl: pin, pinned: true },
        });
        await openSource();

        expect(urlInput().value).toBe(""); // no read-only echo of the pin or of the overridden stored value
        expect(urlInput().disabled).toBe(true);
        expect(document.querySelector("#dl-source-effective")).toBeNull();
        expect(document.querySelector("#dl-source-pinned")?.textContent).toContain("pinned by the server option");
        for (const label of ["use this page's address", "save", "clear"]) expect(button(label).disabled).toBe(true);
        fireEvent.click(button("save"));
        await settle();
        expect(sourcePuts(fetchMock)).toEqual([]);
    });

    it("warns with a single hint — the mesh caveat merged into the warn for the unset cleartext default, standalone for a typed http value — naming the consequence, not for https", async () => {
        await renderAuthed({ "/api/downloads": downloadsOn }); // effective = the http://{overlayIp}:{web}/downloads/ mesh default
        await openSource();
        // AC3: exactly one of the two hints shows; AC4: the warning names the consequence, not just the mechanism
        expect(document.querySelectorAll("#dl-source-default, #dl-source-http-warning")).toHaveLength(1);
        expect(warning()?.textContent).toContain("plain http");
        expect(warning()?.textContent).toContain("binaries an attacker swapped on the way");

        fireEvent.change(urlInput(), { target: { value: "https://vpn.example.com/downloads/" } });
        expect(warning()).toBeNull();
        expect(meshHint()).not.toBeNull(); // still nothing stored — the dim mesh hint stands alone while an https value is typed

        fireEvent.change(urlInput(), { target: { value: "http://vpn.example.com/downloads/" } });
        expect(meshHint()).toBeNull(); // a typed cleartext value warns on its own — the two hints never stack
        expect(warning()?.textContent).toContain("plain http");
        expect(warning()?.textContent).toContain("binaries an attacker swapped on the way");
    });

    it("is absent while the download endpoint is off and its route is never called", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOff });
        await openTab("Maintenance"); // the off branch has no section, so nothing to wait for

        expect(document.querySelector("#dl-source")).toBeNull();
        expect(fetchMock.mock.calls.some(([path]) => String(path) === "/api/downloads/source")).toBe(false);
    });
});

// Plan #84 task 02 (finding 6) — the enabled tab ordered by frequency of use: intro and the shareable link on top, the
// frequent upload release next, the versions catalog after it, the set-once update source for clients last. Plan #114
// took the effective-URL line out of that section — it opens with its explanatory paragraph, the URL rides only the row.
describe("downloads page — enabled tab order: upload, versions, update source", () => {
    const precedes = (a: Element, b: Element): boolean =>
        (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
    const heading = (text: string): HTMLElement => {
        const h = [...document.querySelectorAll<HTMLElement>("h3")].find((e) => e.textContent === text);
        if (!h) throw new Error(`no "${text}" heading rendered`);
        return h;
    };

    it("upload release leads the catalog, update source sits last, and its section opens with the manifest explanation", async () => {
        const stored = "https://vpn.example.com/downloads/";
        await renderAuthed({ "/api/downloads": downloadsOn, "/api/downloads/source": { publicUrl: stored, effectiveBaseUrl: stored, pinned: false } });
        await openTab("Maintenance");
        await waitFor(() => expect(document.querySelector('#dl-source[data-loaded="1"]')).not.toBeNull());

        const upload = heading("upload release");
        const table = document.querySelector("table")!;
        const source = heading("update source for clients");
        expect(precedes(publishBtn(), table)).toBe(true); // the frequent action itself, not just its heading, above the read-only catalog
        expect(precedes(upload, table)).toBe(true);
        expect(precedes(table, source)).toBe(true); // set once → last
        expect(document.querySelector("#dl-source")?.firstElementChild?.textContent).toContain("manifest.json"); // #114 — the explanation opens it now, no clients-get line
        expect(document.querySelector("#dl-source-effective")).toBeNull();
    });
});

// Plan #81 task 09 — the upload section and the release delete stop being silent-state traps: a publish SUCCESS frees the
// folder picker and the staged state again (no reload, no remount), an in-flight DELETE disables its own button and admits
// no second request, compact artifact cards keep their release version on rows 2..n, and a 401 on the raw XHR upload path
// bounces with the store's honest copy — "session expired" when 2FA is on, never a wrong-token lie about a live session.
const STAMP_A = "2026.11.06.101010"; // folder picked in the publish test — not present in the seeded catalog
const STAMP_B = "2026.11.06.111111"; // the second pick, proving the section is usable without a reload
const LATEST = "2025.10.31.120000"; // the seeded latest release the delete tests remove

// jsdom's XMLHttpRequest would really hit the network; the raw PUT path needs a controllable transport that mirrors the
// server: record the PUT, answer with FakeXHR.status after a tick (putArtifact resolves the parsed body it ignores).
class FakeXHR {
    static requests: FakeXHR[] = [];
    static status = 200; // 401 flips the raw path into the gate-bounce case
    url = "";
    headers: Record<string, string> = {};
    status = 0;
    responseText = "";
    upload = { onprogress: null as ((ev: { lengthComputable: boolean; loaded: number }) => void) | null };
    onload: (() => void) | null = null;
    onerror: (() => void) | null = null;
    open(_method: string, url: string): void {
        this.url = url;
    }
    setRequestHeader(name: string, value: string): void {
        this.headers[name] = value;
    }
    send(_body: unknown): void {
        FakeXHR.requests.push(this);
        setTimeout(() => {
            this.status = FakeXHR.status;
            this.responseText = FakeXHR.status === 200 ? JSON.stringify({ ok: true }) : JSON.stringify({ error: "unauthorized" });
            this.onload?.();
        }, 0);
    }
}

/** An artifact File as a directory pick delivers it — webkitRelativePath is what the whitelist + stamp detection read. */
const artifactFile = (relPath: string): File => {
    const file = new File(["payload"], relPath.slice(relPath.lastIndexOf("/") + 1), { type: "application/octet-stream" });
    Object.defineProperty(file, "webkitRelativePath", { value: relPath, configurable: true });
    return file;
};

const filePick = () => {
    const input = document.querySelector<HTMLInputElement>('input[type="file"]');
    if (!input) throw new Error("the release folder picker is missing");
    return input;
};
const publishBtn = () => {
    const btn = [...document.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent?.includes("upload & publish"));
    if (!btn) throw new Error("the upload & publish button is missing");
    return btn;
};
const deleteBtn = () => {
    const btn = document.querySelector('td[data-label="version"] button');
    if (!btn) throw new Error("the first release's delete button is missing");
    return btn as HTMLButtonElement;
};
const pickFolder = (files: File[]): void => {
    fireEvent.change(filePick(), { target: { files } }); // RTL redefines the readonly .files with the array
};

describe("downloads page — publish frees the section, delete is busy", () => {
    beforeEach(() => {
        FakeXHR.requests = [];
        FakeXHR.status = 200;
        vi.stubGlobal("XMLHttpRequest", FakeXHR);
    });

    it("a successful publish re-arms the picker and the staged state — a second folder can be picked and published without a reload", async () => {
        const publishRow = { version: STAMP_A, latest: true, artifacts: downloadsOn.versions[0].artifacts };
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn, "/api/downloads/publish": publishRow });
        await openTab("Maintenance");

        pickFolder([artifactFile(`release-${STAMP_A}/idnet-client-linux-x64`), artifactFile(`release-${STAMP_A}/idnet-client-win.exe`)]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false)); // review armed on two whitelisted artifacts

        fireEvent.click(publishBtn());
        await waitFor(() => expect(FakeXHR.requests).toHaveLength(2)); // one raw PUT per artifact…
        expect(FakeXHR.requests.map((r) => r.url)).toEqual([
            `/api/downloads/artifact/${STAMP_A}/idnet-client-linux-x64`,
            `/api/downloads/artifact/${STAMP_A}/idnet-client-win.exe`,
        ]);
        expect(FakeXHR.requests[0].headers.Authorization).toBe("Bearer t"); // …with the same Bearer credential api() sends
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain(`published ${STAMP_A} — 2 artifact(s), now latest`));

        // the trap: running used to stay true on success — the picker stayed disabled until a full reload.
        expect(filePick().disabled).toBe(false);
        expect(document.body.textContent).not.toContain(`release ${STAMP_A} — 2 artifact(s):`); // staged review cleared
        expect([...document.querySelectorAll("p.mono")].some((p) => p.textContent?.includes("· staged"))).toBe(false); // progress cleared
        expect(publishBtn().disabled).toBe(true); // back to awaiting a pick — publish arms with the next folder

        // …and the state is clear enough to publish again right away: pick a second folder, publish, done.
        pickFolder([artifactFile(`release-${STAMP_B}/idnet-client-mac`)]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false));
        fireEvent.click(publishBtn());
        await waitFor(() => expect(FakeXHR.requests).toHaveLength(3));
        const publishes = fetchMock.mock.calls
            .filter(([p, init]) => String(p) === "/api/downloads/publish" && (init as RequestInit).method === "POST")
            .map(([, init]) => JSON.parse(String((init as RequestInit).body)) as { version: string });
        expect(publishes.map((b) => b.version)).toEqual([STAMP_A, STAMP_B]); // both publishes carried their own version
    });

    it("delete issues one DELETE, reads deleting… while it flies, and a second click during the flight issues nothing", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn });
        const net = armDeleteInterceptor(fetchMock);
        await openTab("Maintenance");

        fireEvent.click(deleteBtn());
        await waitFor(() => expect(document.querySelector("#confirm-message")).not.toBeNull());
        fireEvent.click(document.querySelector<HTMLElement>("#confirm-ok")!);

        await waitFor(() => expect(net.deletes).toEqual([`/api/downloads/${LATEST}`])); // exactly one DELETE after the confirm
        const btn = deleteBtn();
        expect(btn.disabled).toBe(true); // the row's button is spent until the response lands…
        expect(btn.textContent).toBe("deleting…");
        fireEvent.click(btn); // …and cannot be re-triggered mid-flight
        await settle();
        expect(net.deletes).toHaveLength(1);

        net.pending[0]({ status: 200, ok: true, statusText: "OK", json: async () => ({}) }); // the DELETE lands
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain(`deleted ${LATEST}`));
        await waitFor(() => expect(deleteBtn().disabled).toBe(false)); // catalog refetched — the button reads normal again
        expect(deleteBtn().textContent).toBe("delete");
        expect(net.deletes).toHaveLength(1); // still never a second DELETE
        expect(net.gets()).toBeGreaterThanOrEqual(2); // mount GET + the post-delete loadDownloads() refresh
    });

    it("a failed delete toasts the server's message and re-enables the button", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn });
        const net = armDeleteInterceptor(fetchMock);
        await openTab("Maintenance");

        fireEvent.click(deleteBtn());
        await waitFor(() => expect(document.querySelector("#confirm-message")).not.toBeNull());
        fireEvent.click(document.querySelector<HTMLElement>("#confirm-ok")!);
        await waitFor(() => expect(net.deletes).toHaveLength(1));
        expect(deleteBtn().disabled).toBe(true);

        net.pending[0]({ status: 404, ok: false, statusText: "Not Found", json: async () => ({ error: "no such release" }) });
        await waitFor(() => expect(document.querySelector(".toast.err")?.textContent).toContain("no such release")); // the server's own wording
        await waitFor(() => expect(deleteBtn().disabled).toBe(false)); // retry is allowed again…
        expect(deleteBtn().textContent).toBe("delete");
        expect(net.deletes).toHaveLength(1); // …but nothing went out while it was in flight
    });

    it("every artifact row carries its release version for the compact card layout, the desktop version cell stays the rowSpan one", async () => {
        await renderAuthed({ "/api/downloads": downloadsOn });
        await openTab("Maintenance");

        const expected = downloadsOn.versions.flatMap((v) => v.artifacts.map((_, i) => ({ version: v.version, count: v.artifacts.length, first: i === 0 })));
        const rows = [...document.querySelectorAll("tbody tr")];
        expect(rows).toHaveLength(expected.length);
        expected.forEach(({ version, count, first }, i) => {
            expect(rows[i].textContent, `row ${i} must name release ${version}`).toContain(version);
            if (first) {
                // row 1 of a release already carries the version through the spanning cell — desktop markup untouched, no duplicate line
                expect(rows[i].querySelector("td[data-label=\"version\"]")?.getAttribute("rowspan")).toBe(String(count));
                expect(rows[i].querySelector(".compact-only")).toBeNull();
            } else {
                // rows 2..n: style.css hides this line on desktop and shows it inside the compact media query, where the
                // shared card tables drop the rowSpan cell — the markup contract this file's sibling sweep pins.
                expect(rows[i].querySelector(".compact-only")?.textContent).toBe(`release ${version}`);
            }
        });
    });

    it("a 401 on the raw upload bounces an expired 2FA session as expired — not as a rejected token", async () => {
        const { fetchMock, view } = await renderAtGate({ requireTotp: true, overrides: { "/api/downloads": downloadsOn } });
        fireEvent.change(view.container.querySelector("#token-input")!, { target: { value: ADMIN_TOKEN } }); // sign in WITH 2FA:
        fireEvent.change(view.container.querySelector("#code-input")!, { target: { value: VALID_CODE } }); // the credential held
        fireEvent.submit(view.container.querySelector("#gate-form")!); // is a login SESSION from here on
        await settle();
        await openTab("Maintenance"); // catalog GETs while the session is still live
        expireSession(); // the sliding TTL runs out while the operator works

        pickFolder([artifactFile(`release-${STAMP_A}/idnet-client-linux-x64`)]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false));
        FakeXHR.status = 401; // the server no longer accepts the expired session — even on the raw XHR PUT
        fireEvent.click(publishBtn());

        await waitFor(() => expect(view.container.querySelector("#app")?.className).toContain("hidden")); // bounced to the gate…
        expect(view.container.querySelector("#gate-error")?.textContent).toBe("session expired — sign in again"); // …with the honest reason
        expect(fetchMock.mock.calls.some(([p, init]) => String(p) === "/api/downloads/publish" && (init as RequestInit).method === "POST")).toBe(false); // and the run aborted before publish
    });

    it("a 401 on the raw upload still names the rejected token when 2FA is off", async () => {
        const { view } = await renderAuthed({ "/api/downloads": downloadsOn }); // bare admin token — no session can expire
        await openTab("Maintenance");

        pickFolder([artifactFile(`release-${STAMP_A}/idnet-client-linux-x64`)]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false));
        FakeXHR.status = 401;
        fireEvent.click(publishBtn());

        await waitFor(() => expect(view.container.querySelector("#app")?.className).toContain("hidden"));
        expect(view.container.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid admin token");
    });
});

// Plan #83 task 10 — interrupted uploads leave .staging-* dirs the catalog never shows; GET /api/downloads answers them as
// an additive `staging` array (task 02) and the enabled downloads tab reports each of them with a human-readable size,
// explaining that stale ones are pruned on restart. Spec #237 S4 aligned the wording: a dir the server still holds a
// staged release for waits for its publish (not "abandoned") — abandoned ones are the temporary-files card's rows.
// An empty array — or an older answer without the field at all — renders no line.
describe("downloads page — staged uploads line", () => {
    const line = () => document.querySelector("#dl-staging")?.textContent ?? null;

    it("answers staging entries: the line names every version with its human-readable size and the restart prune", async () => {
        await renderAuthed({
            "/api/downloads": {
                ...downloadsOn,
                staging: [
                    { version: "2026.11.06.101010", sizeBytes: 1_572_864 }, // fmtBytes → "1.5 MB"
                    { version: "stray-suffix", sizeBytes: 209_715_200 }, // fmtBytes → "200 MB" — raw suffix, still bytes
                ],
            },
        });
        await openTab("Maintenance");

        const text = line();
        expect(text).not.toBeNull();
        expect(text).toContain("staged uploads:");
        expect(text).toContain("2026.11.06.101010 (1.5 MB)");
        expect(text).toContain("stray-suffix (200 MB)");
        expect(text?.indexOf("2026.11.06.101010")).toBeLessThan(text?.indexOf("stray-suffix") ?? -1); // reported in the server's order, joined
        expect(text).toContain("kept for a publish in progress"); // spec #237 S4: not everything listed is abandoned debris
        expect(text).toContain("temporary-files card below"); // …and the card that reclaims abandoned ones is named
        expect(text).toContain("pruned automatically on restart");
    });

    it("an empty staging array renders no line", async () => {
        await renderAuthed({ "/api/downloads": { ...downloadsOn, staging: [] } });
        await openTab("Maintenance");
        expect(line()).toBeNull();
    });

    it("an older answer without the staging field at all renders no line", async () => {
        await renderAuthed({ "/api/downloads": downloadsOn }); // the seeded fixture predates the field
        await openTab("Maintenance");
        expect(line()).toBeNull();
    });
});

/** Routes DELETE /api/downloads/* through a test-held promise (everything else keeps fakeServer), counting calls + catalog GETs. */
function armDeleteInterceptor(fetchMock: ReturnType<typeof vi.fn>): { deletes: string[]; pending: ((res: unknown) => void)[]; gets(): number } {
    const deletes: string[] = [];
    const pending: ((res: unknown) => void)[] = [];
    let gets = 0;
    const wrapper = vi.fn(async (path: string | URL, init?: RequestInit): Promise<unknown> => {
        const p = String(path);
        if (init?.method === "DELETE" && p.startsWith("/api/downloads/")) {
            deletes.push(p);
            return await new Promise<unknown>((resolve) => pending.push(resolve));
        }
        if (!init?.method && p === "/api/downloads") gets += 1;
        return fetchMock(path, init);
    });
    vi.stubGlobal("fetch", wrapper);
    return { deletes, pending, gets: () => gets };
}

// Plan #103 (issue #103): the enabled tab names the artifacts dir once — the intro owns it and the empty-catalog line
// no longer echoes it — and the "update source for clients" paragraph opens with the new fact (the manifest clients
// read), not a paraphrase of its own heading.
describe("downloads page — copy dedupe (plan #103)", () => {
    it("empty catalog: the artifacts dir is named once and the update-source paragraph adds instead of restating", async () => {
        await renderAuthed({ "/api/downloads": { enabled: true, dir: "/var/lib/idnet/downloads", versions: [] } });
        await openTab("Maintenance");

        const body = document.body.textContent!;
        expect(body).toContain("client artifacts from /var/lib/idnet/downloads"); // the panel subtitle keeps the path
        expect(body.match(/\/var\/lib\/idnet\/downloads/g)!.length).toBe(1); // the empty state no longer repeats it

        const paragraph = document.querySelectorAll("#dl-source p")[0]; // #114 removed the "clients get:" line — the explanation is now the section's first paragraph
        expect(paragraph.textContent).toContain("manifest.json"); // the paragraph leads with new information
        expect(paragraph.textContent).not.toContain("update source"); // the h3 paraphrase is gone
        expect([...document.querySelectorAll("h3")].some((h) => h.textContent === "update source for clients")).toBe(true); // the heading owns the phrase
    });
});

// Spec #234 — `idnet-server-linux-x64` / `idnet-server-linux-arm64` joined ReleasePublisher.ArtifactNames and the card's
// mirror (utils.ts ARTIFACT_NAMES), so the folder review must accept them instead of silently skipping them: a folder
// carrying ONLY server files reviews, uploads every one of them and publishes as a server-only release. Strays stay
// skipped, and the refusal copy now names both halves of the whitelist.
describe("downloads page — the server artifacts are whitelisted (spec #234)", () => {
    const STAMP_S = "2026.11.07.093000"; // the staged server-release folder picked below

    beforeEach(() => {
        FakeXHR.requests = [];
        FakeXHR.status = 200;
        vi.stubGlobal("XMLHttpRequest", FakeXHR);
    });

    it("a folder carrying only the server names reviews, uploads both files and publishes a server-only release", async () => {
        const published = {
            version: STAMP_S,
            latest: true,
            artifacts: [
                { platform: "server-linux-x64", file: "idnet-server-linux-x64", sha256: "e".repeat(64), size: 64_000_000 },
                { platform: "server-linux-arm64", file: "idnet-server-linux-arm64", sha256: "f".repeat(64), size: 61_000_000 },
            ],
        };
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn, "/api/downloads/publish": published });
        await openTab("Maintenance");

        pickFolder([artifactFile(`release-${STAMP_S}/idnet-server-linux-x64`), artifactFile(`release-${STAMP_S}/idnet-server-linux-arm64`)]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false)); // the server names alone arm the review — nothing gets skipped any more

        expect(document.body.textContent).toContain(`release ${STAMP_S} — 2 artifact(s):`);
        const review = [...document.querySelectorAll("p.mono.dim")].map((p) => p.textContent ?? "");
        expect(review).toHaveLength(2);
        expect(review[0]).toContain("idnet-server-linux-x64");
        expect(review[1]).toContain("idnet-server-linux-arm64");

        fireEvent.click(publishBtn());
        await waitFor(() => expect(FakeXHR.requests).toHaveLength(2)); // one raw PUT per server file, same route as the client files
        expect(FakeXHR.requests.map((r) => r.url)).toEqual([
            `/api/downloads/artifact/${STAMP_S}/idnet-server-linux-x64`,
            `/api/downloads/artifact/${STAMP_S}/idnet-server-linux-arm64`,
        ]);
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain(`published ${STAMP_S} — 2 artifact(s), now latest`));
        const publishes = fetchMock.mock.calls
            .filter(([p, init]) => String(p) === "/api/downloads/publish" && (init as RequestInit).method === "POST")
            .map(([, init]) => JSON.parse(String((init as RequestInit).body)) as { version: string });
        expect(publishes).toEqual([{ version: STAMP_S }]); // the all-server folder publishes as its own release
    });

    it("a mixed folder uploads the client and the server files, still skips the strays, and the refusal copy names both families", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn });
        await openTab("Maintenance");

        pickFolder([
            artifactFile(`release-${STAMP_S}/idnet-client-linux-x64`),
            artifactFile(`release-${STAMP_S}/idnet-server-linux-arm64`),
            artifactFile(`release-${STAMP_S}/manifest.json`),
            artifactFile(`release-${STAMP_S}/.stamped`),
            artifactFile(`release-${STAMP_S}/idnet-server-windows-x64`), // no Windows server binary ships — the name stays a stray
        ]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false));
        const review = [...document.querySelectorAll("p.mono.dim")].map((p) => (p.textContent ?? "").split(" · ")[0]);
        expect(review).toEqual(["idnet-client-linux-x64", "idnet-server-linux-arm64"]); // the whitelist admits both families and nothing else

        pickFolder([artifactFile(`release-${STAMP_S}/notes.txt`), artifactFile(`release-${STAMP_S}/idnet-server-windows-x64`)]);
        await waitFor(() => expect(publishBtn().disabled).toBe(true));
        expect(document.body.textContent).toContain("no whitelisted client or server artifacts in that folder"); // #234: the copy covers server files too
        expect(fetchMock.mock.calls.some(([p, init]) => String(p) === "/api/downloads/publish" && (init as RequestInit).method === "POST")).toBe(false);
    });
});

// Spec #380 follow-up — `idnet-client-openwrt-arm64` / `idnet-client-openwrt-x64` joined ReleasePublisher.ArtifactNames and
// the card's mirror (utils.ts ARTIFACT_NAMES) in lockstep, so the folder review must accept them instead of silently
// skipping them: a folder carrying ONLY the router files reviews, uploads every one of them and publishes as an
// OpenWrt-only release. Strays stay skipped.
describe("downloads page — the OpenWrt artifacts are whitelisted (spec #380)", () => {
    const STAMP_W = "2026.11.08.101500"; // the staged OpenWrt-release folder picked below

    beforeEach(() => {
        FakeXHR.requests = [];
        FakeXHR.status = 200;
        vi.stubGlobal("XMLHttpRequest", FakeXHR);
    });

    it("a folder carrying only the OpenWrt names reviews, uploads both files and publishes an OpenWrt-only release", async () => {
        const published = {
            version: STAMP_W,
            latest: true,
            artifacts: [
                { platform: "openwrt-arm64", file: "idnet-client-openwrt-arm64", sha256: "a".repeat(64), size: 95_000_000 },
                { platform: "openwrt-x64", file: "idnet-client-openwrt-x64", sha256: "b".repeat(64), size: 97_000_000 },
            ],
        };
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn, "/api/downloads/publish": published });
        await openTab("Maintenance");

        pickFolder([artifactFile(`release-${STAMP_W}/idnet-client-openwrt-arm64`), artifactFile(`release-${STAMP_W}/idnet-client-openwrt-x64`)]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false)); // the OpenWrt names alone arm the review — nothing gets skipped any more

        expect(document.body.textContent).toContain(`release ${STAMP_W} — 2 artifact(s):`);
        const review = [...document.querySelectorAll("p.mono.dim")].map((p) => p.textContent ?? "");
        expect(review).toHaveLength(2);
        expect(review[0]).toContain("idnet-client-openwrt-arm64");
        expect(review[1]).toContain("idnet-client-openwrt-x64");

        fireEvent.click(publishBtn());
        await waitFor(() => expect(FakeXHR.requests).toHaveLength(2)); // one raw PUT per router file, same route as every other artifact
        expect(FakeXHR.requests.map((r) => r.url)).toEqual([
            `/api/downloads/artifact/${STAMP_W}/idnet-client-openwrt-arm64`,
            `/api/downloads/artifact/${STAMP_W}/idnet-client-openwrt-x64`,
        ]);
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain(`published ${STAMP_W} — 2 artifact(s), now latest`));
        const publishes = fetchMock.mock.calls
            .filter(([p, init]) => String(p) === "/api/downloads/publish" && (init as RequestInit).method === "POST")
            .map(([, init]) => JSON.parse(String((init as RequestInit).body)) as { version: string });
        expect(publishes).toEqual([{ version: STAMP_W }]); // the all-OpenWrt folder publishes as its own release
    });

    it("a mixed folder uploads the OpenWrt files beside the client ones and still skips the strays", async () => {
        await renderAuthed({ "/api/downloads": downloadsOn });
        await openTab("Maintenance");

        pickFolder([
            artifactFile(`release-${STAMP_W}/idnet-client-linux-x64`),
            artifactFile(`release-${STAMP_W}/idnet-client-openwrt-arm64`),
            artifactFile(`release-${STAMP_W}/idnet-client-openwrt-x64`),
            artifactFile(`release-${STAMP_W}/manifest.json`),
            artifactFile(`release-${STAMP_W}/.stamped`),
            artifactFile(`release-${STAMP_W}/idnet-client-openwrt-mips`), // no MIPS router binary ships — the name stays a stray
        ]);
        await waitFor(() => expect(publishBtn().disabled).toBe(false));
        const review = [...document.querySelectorAll("p.mono.dim")].map((p) => (p.textContent ?? "").split(" · ")[0]);
        expect(review).toEqual(["idnet-client-linux-x64", "idnet-client-openwrt-arm64", "idnet-client-openwrt-x64"]); // the whitelist admits the router pair and nothing else
    });
});
