// Downloads tab on the admin SPA (plan #27): every artifact row carries exactly one ghost download anchor pointing at the
// public /downloads/{version}/{file} route with a download attribute named after the file — no query string or credential ever —
// and when the endpoint is off there are zero such anchors anywhere while the off-state explainer still renders.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DownloadsResponse } from "../types";
import { DL_DEFAULT_BASE, renderAuthed, settle } from "./fakeServer";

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
                { platform: "android", file: "idnet-android.apk", sha256: "d".repeat(64), size: 6_291_456 },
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
        await openTab("Downloads");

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
        await openTab("Downloads");

        expect(document.querySelectorAll("a[download]")).toHaveLength(0); // no download anchor anywhere in the document
        expect(document.querySelectorAll(".card.page a.ghost")).toHaveLength(0); // and none inside the page card itself
        expect(document.body.textContent).toContain("The download endpoint is off"); // the existing explainer paragraph renders instead
        expect(document.body.textContent).toContain("--dl together with --web"); // it is switched on with the web host, no port of its own
    });
});

// Plan #38 task 09 — the "update source for clients" section: the operator sees the BaseUrl clients are announced, can fill
// this page's own /downloads/ address, save or clear it through PUT /api/downloads/source (fakeServer mirrors the route),
// cannot touch it while --public-downloads-url pins it, and is warned whenever clients would fetch updates over plain http.
describe("downloads page — update source for clients", () => {
    const urlInput = () => document.querySelector<HTMLInputElement>("#dl-source-url")!;
    const effective = () => document.querySelector("#dl-source-effective")?.textContent;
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
        await openTab("Downloads");
        await waitFor(() => expect(effective()).toMatch(/^https?:\/\//));
    };

    it("shows the effective BaseUrl and the stored value of an https source, without the cleartext warning", async () => {
        const stored = "https://vpn.example.com/downloads/";
        await renderAuthed({ "/api/downloads": downloadsOn, "/api/downloads/source": { publicUrl: stored, effectiveBaseUrl: stored, pinned: false } });
        await openSource();

        expect(effective()).toBe(stored); // what clients are announced
        expect(urlInput().value).toBe(stored); // the field starts from the stored value
        expect(urlInput().disabled).toBe(false);
        expect(warning()).toBeNull(); // https → no warning
    });

    it("'use this page's address' fills origin + /downloads/, save PUTs it and clear reverts to the mesh default", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn }); // nothing stored yet → the http mesh root
        await openSource();
        expect(effective()).toBe(DL_DEFAULT_BASE);
        expect(urlInput().value).toBe("");
        expect(meshHint()?.textContent).toContain("reachable only by clients that are already connected"); // why to set a public one

        fireEvent.click(button("use this page's address"));
        const pageRoot = `${window.location.origin}/downloads/`;
        expect(urlInput().value).toBe(pageRoot);

        fireEvent.click(button("save"));
        await settle();
        expect(sourcePuts(fetchMock)).toEqual([{ publicUrl: pageRoot }]); // exactly the filled value goes out
        expect(effective()).toBe(pageRoot); // the server's answer becomes what the section shows clients get
        expect(document.querySelector("#dl-source-error")?.textContent).toBe("");
        expect(meshHint()).toBeNull(); // a stored source replaces the mesh default, so its caveat goes

        fireEvent.click(button("clear"));
        await settle();
        expect(sourcePuts(fetchMock)).toEqual([{ publicUrl: pageRoot }, { publicUrl: null }]); // clear sends an explicit null
        expect(effective()).toBe(DL_DEFAULT_BASE);
        expect(urlInput().value).toBe("");
        expect(meshHint()).not.toBeNull();
    });

    it("an invalid URL is refused inline with the server's message and the announced source stays as it was", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOn });
        await openSource();

        fireEvent.change(urlInput(), { target: { value: "ftp://files.example.com/downloads/" } });
        fireEvent.click(button("save"));
        await settle();

        expect(sourcePuts(fetchMock)).toEqual([{ publicUrl: "ftp://files.example.com/downloads/" }]);
        expect(document.querySelector("#dl-source-error")?.textContent).toContain("is not an absolute http(s) URL");
        expect(effective()).toBe(DL_DEFAULT_BASE);
    });

    it("pinned by the server option: the field shows the pin read-only with the note and nothing can be sent", async () => {
        const pin = "https://pinned.example.com/downloads/";
        const { fetchMock } = await renderAuthed({
            "/api/downloads": downloadsOn,
            "/api/downloads/source": { publicUrl: "https://stored.example.com/downloads/", effectiveBaseUrl: pin, pinned: true },
        });
        await openSource();

        expect(effective()).toBe(pin);
        expect(urlInput().value).toBe(pin); // the pin, not the overridden stored value
        expect(urlInput().disabled).toBe(true);
        expect(document.querySelector("#dl-source-pinned")?.textContent).toContain("pinned by the server option");
        for (const label of ["use this page's address", "save", "clear"]) expect(button(label).disabled).toBe(true);
        fireEvent.click(button("save"));
        await settle();
        expect(sourcePuts(fetchMock)).toEqual([]);
    });

    it("warns while clients would fetch over plain http — the effective default or a typed http value — and not for https", async () => {
        await renderAuthed({ "/api/downloads": downloadsOn }); // effective = the http://{overlayIp}:{web}/downloads/ mesh default
        await openSource();
        expect(warning()?.textContent).toContain("plain http");

        fireEvent.change(urlInput(), { target: { value: "https://vpn.example.com/downloads/" } });
        expect(warning()).toBeNull();

        fireEvent.change(urlInput(), { target: { value: "http://vpn.example.com/downloads/" } });
        expect(warning()?.textContent).toContain("plain http");
    });

    it("is absent while the download endpoint is off and its route is never called", async () => {
        const { fetchMock } = await renderAuthed({ "/api/downloads": downloadsOff });
        await openTab("Downloads"); // the off branch has no section, so nothing to wait for

        expect(document.querySelector("#dl-source")).toBeNull();
        expect(fetchMock.mock.calls.some(([path]) => String(path) === "/api/downloads/source")).toBe(false);
    });
});
