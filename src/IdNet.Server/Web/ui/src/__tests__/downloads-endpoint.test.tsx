// Spec #236 task 04 — the Downloads card's live endpoint row (GET/PUT /api/downloads/config): the switch and the dir
// apply immediately — a disable closes the /downloads/ routes, empties the catalog and takes the upload + update-source
// sections with it (fakeServer re-answers /api/downloads from the live switch, like DownloadsRuntime does) — while the
// undeleted report renders in EVERY state and an unwired host parks the row as one dim line.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DownloadsResponse } from "../types";
import { renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

type FetchMock = Awaited<ReturnType<typeof renderAuthed>>["fetchMock"];
const puts = (fetchMock: FetchMock, path: string): unknown[] =>
    fetchMock.mock.calls
        .filter(([p, init]) => String(p) === path && init?.method === "PUT")
        .map(([, init]) => JSON.parse(String(init?.body)));

const catalog: DownloadsResponse = {
    enabled: true,
    dir: "/var/lib/idnet/downloads",
    versions: [
        {
            version: "2025.10.31.120000",
            latest: true,
            artifacts: [{ platform: "linux-x64", file: "idnet-client-linux-x64", sha256: "a".repeat(64), size: 8_388_608 }],
        },
    ],
};

async function openMaintenance(overrides: Record<string, unknown> = {}): Promise<FetchMock> {
    const { fetchMock } = await renderAuthed(overrides);
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Maintenance")!;
    fireEvent.click(btn);
    // The endpoint row answers either as the live row or as its dim "unwired" line — wait for EITHER, then one settle
    // lets the store's catalog GET land too (a second round-trip after the config one).
    await waitFor(() => expect(document.querySelector("#dl-endpoint, #dl-endpoint-na")).not.toBeNull());
    await settle();
    return fetchMock;
}

const toggle = () => document.querySelector<HTMLButtonElement>("#dl-enabled")!;
const dirInput = () => document.querySelector<HTMLInputElement>("#dl-dir")!;

describe("downloads page — live endpoint row", () => {
    it("renders the switch on and the dir seeded from GET /api/downloads/config", async () => {
        await openMaintenance({ "/api/downloads": catalog });
        expect(document.querySelector("#dl-endpoint")).not.toBeNull();
        expect(toggle().getAttribute("aria-checked")).toBe("true");
        expect(toggle().disabled).toBe(false);
        expect(dirInput().value).toBe("/var/lib/idnet/downloads");
    });

    it("toggle off + save: PUT {enabled:false}, the catalog empties and the upload/update-source sections vanish", async () => {
        const fetchMock = await openMaintenance({ "/api/downloads": catalog });
        fireEvent.click(toggle()); // local flip first — save commits
        fireEvent.click(document.querySelector("#dl-endpoint-save")!);
        await settle();

        expect(puts(fetchMock, "/api/downloads/config")).toEqual([{ enabled: false }]);
        expect(document.body.textContent).toContain("download endpoint off — the /downloads/ routes are closed");
        // The store re-GET answered a disabled runtime: off-state copy, no publish surface, no source section — the
        // endpoint row itself stays, because it is how the operator turns it back on.
        expect(document.body.textContent).toContain("The download endpoint is off");
        expect(document.body.textContent).not.toContain("upload release");
        expect(document.querySelector("#dl-source")).toBeNull();
        expect(toggle().getAttribute("aria-checked")).toBe("false");
    });

    it("the update-source route answers 503 while the endpoint is off — the same runtime couple the server runs", async () => {
        const fetchMock = await openMaintenance({ "/api/downloads": catalog });
        fireEvent.click(toggle());
        fireEvent.click(document.querySelector("#dl-endpoint-save")!);
        await settle();

        const res = (await fetchMock("/api/downloads/source")) as { status: number };
        expect(res.status).toBe(503);
        expect(document.querySelector("#dl-source")).toBeNull(); // and with it the whole update-source section
    });

    it("400 inline: a blanked dir is refused with the server's exact wording and stays unsaved", async () => {
        const fetchMock = await openMaintenance({ "/api/downloads": catalog });
        fireEvent.change(dirInput(), { target: { value: "" } });
        fireEvent.click(document.querySelector("#dl-endpoint-save")!);
        await settle();

        expect(puts(fetchMock, "/api/downloads/config")).toEqual([{ dir: "" }]); // sent as typed — the refusal is the server's, not ours
        expect(document.querySelector("#dl-endpoint-error")?.textContent).toContain("bad 'dir' — expected a non-empty path string");
        expect(toggle().getAttribute("aria-checked")).toBe("true"); // nothing moved
    });

    it("a 503 on the config route parks the row as one dim line naming the cause", async () => {
        await openMaintenance({ "/api/downloads": catalog, "/api/downloads/config": 503 });
        expect(document.querySelector("#dl-endpoint-na")?.textContent).toContain("downloads are not wired on this server");
        expect(document.querySelector("#dl-enabled")).toBeNull();
    });
});

describe("downloads page — undeleted report", () => {
    it("names every path a delete could not remove, in the enabled state", async () => {
        await openMaintenance({ "/api/downloads": { ...catalog, undeleted: ["/srv/dl/2025.09.01/idnet-client-linux-x64", "/srv/dl/.staging-2025.10.31.120000"] } });
        const line = document.querySelector("#dl-undeleted");
        expect(line).not.toBeNull();
        expect(line?.textContent).toContain("/srv/dl/2025.09.01/idnet-client-linux-x64");
        expect(line?.textContent).toContain("clean these paths up by hand");
    });

    it("renders even while the endpoint is off — cleanup debris is not a served-only concern", async () => {
        await openMaintenance({ "/api/downloads": { enabled: false, dir: "/var/lib/idnet/downloads", versions: [], undeleted: ["/srv/dl/stuck-release"] } });
        expect(document.querySelector("#dl-undeleted")?.textContent).toContain("/srv/dl/stuck-release");
    });

    it("absent when nothing lingers (the field is missing or empty)", async () => {
        await openMaintenance({ "/api/downloads": { ...catalog, undeleted: [] } });
        expect(document.querySelector("#dl-undeleted")).toBeNull();
    });
});
