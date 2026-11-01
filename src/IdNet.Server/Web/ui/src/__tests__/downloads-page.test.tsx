// Downloads tab on the admin SPA (plan #27): every artifact row carries exactly one ghost download anchor pointing at the
// public /downloads/{version}/{file} route with a download attribute named after the file — no query string or credential ever —
// and when the endpoint is off there are zero such anchors anywhere while the off-state explainer still renders.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DownloadsResponse } from "../types";
import { renderAuthed, settle } from "./fakeServer";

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
    });
});
