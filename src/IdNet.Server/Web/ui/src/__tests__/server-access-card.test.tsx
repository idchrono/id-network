// Spec #236 task 04 — the "server access" card on the Overview tab: bind address (GET/PUT /api/settings/bind, a 204
// write whose restart notice surfaces on the re-GET), trusted proxies (PUT /api/settings/trust-proxy takes the RAW JSON
// ARRAY; IDNET_WEB_TRUST_PROXY pins the whole editor) and the public-IP pin (PUT /api/settings/public-ip answers the new
// state and swaps the effective /api/server/address live). Every failure path asserts the SERVER's own 400 wording —
// fakeServer.ts mirrors the endpoints verbatim, the card shows the text unedited.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

// The card lives on the landing tab, so renderAuthed already mounts it; settle lands the three section GETs.
const boot = async (overrides: Record<string, unknown> = {}) => {
    const { fetchMock, ...rest } = await renderAuthed(overrides);
    await settle();
    return { fetchMock, ...rest };
};

// Calls the stub recorded for one path+method, parsed. trust-proxy PUTs a bare array; the settings PUTs send objects.
type FetchMock = Awaited<ReturnType<typeof renderAuthed>>["fetchMock"];
const puts = (fetchMock: FetchMock, path: string): unknown[] =>
    fetchMock.mock.calls
        .filter(([p, init]) => String(p) === path && init?.method === "PUT")
        .map(([, init]) => JSON.parse(String(init?.body)));

describe("server access card — bind address", () => {
    it("renders the three sections with the loopback default: running host, empty trust list, no pin, save disabled while pristine", async () => {
        await boot();
        expect(document.querySelector("#server-access")).not.toBeNull();
        expect(document.querySelector("#bind-effective")?.textContent).toContain("running on");
        expect(document.querySelector("#bind-effective")?.textContent).toContain("127.0.0.1");
        expect(document.querySelector("#bind-restart")).toBeNull();
        expect(document.querySelector("#trust-none")).not.toBeNull();
        expect(document.querySelector("#pin-state")?.textContent).toContain("no pin — the address above comes from auto-detection");
        expect(document.querySelector<HTMLButtonElement>("#bind-save")?.disabled).toBe(true);
        expect(document.querySelector<HTMLButtonElement>("#trust-save")?.disabled).toBe(true);
        expect(document.querySelector<HTMLButtonElement>("#pin-save")?.disabled).toBe(true);
    });

    it("happy save: PUT {host} → 204, the re-GET answers the restart notice naming both addresses", async () => {
        const { fetchMock } = await boot();
        fireEvent.change(document.querySelector("#bind-input")!, { target: { value: "0.0.0.0" } });
        expect(document.querySelector<HTMLButtonElement>("#bind-save")?.disabled).toBe(false);
        fireEvent.click(document.querySelector("#bind-save")!);
        await settle();

        expect(puts(fetchMock, "/api/settings/bind")).toEqual([{ host: "0.0.0.0" }]);
        // The 204 cannot echo anything — the section re-GETs, and the saved-vs-running diff renders as the notice.
        expect(fetchMock.mock.calls.some(([p]) => String(p) === "/api/settings/bind")).toBe(true);
        const notice = document.querySelector("#bind-restart");
        expect(notice).not.toBeNull();
        expect(notice?.textContent).toContain("restart required");
        expect(notice?.textContent).toContain("0.0.0.0");
        expect(notice?.textContent).toContain("127.0.0.1");
        expect(document.querySelector("#bind-error")?.textContent).toBe("");
    });

    it("400 inline: a non-literal stays a 400 the server words — shown verbatim, the input not swallowed", async () => {
        const { fetchMock } = await boot();
        fireEvent.change(document.querySelector("#bind-input")!, { target: { value: "example.com" } });
        fireEvent.click(document.querySelector("#bind-save")!);
        await settle();

        expect(document.querySelector("#bind-error")?.textContent).toContain("bad 'host' — expected an IP literal");
        expect(document.querySelector<HTMLInputElement>("#bind-input")?.value).toBe("example.com"); // the text stays for the retry
        expect(document.querySelector("#bind-restart")).toBeNull(); // nothing was saved
        expect(fetchMock.mock.calls.some(([p, i]) => String(p) === "/api/settings/bind" && (i as RequestInit)?.method === "PUT")).toBe(true);
    });

    it("a seeded restart-required state renders the notice without any interaction", async () => {
        await boot({ "/api/settings/bind": { host: "0.0.0.0", effectiveHost: "127.0.0.1", restartRequired: true } });
        expect(document.querySelector("#bind-restart")?.textContent).toContain("restart required");
        expect(document.querySelector<HTMLInputElement>("#bind-input")?.value).toBe("0.0.0.0"); // the SAVED value seeds the field
    });

    it("a seeded bindError shows #bind-failed naming the saved address, reason and serving address, hiding #bind-restart (spec #409)", async () => {
        await boot({
            "/api/settings/bind": { host: "192.0.2.1", effectiveHost: "127.0.0.1", restartRequired: true, bindError: "Cannot assign requested address" },
        });
        const notice = document.querySelector("#bind-failed");
        expect(notice).not.toBeNull();
        expect(notice?.textContent).toContain("192.0.2.1");
        expect(notice?.textContent).toContain("Cannot assign requested address");
        expect(notice?.textContent).toContain("127.0.0.1");
        expect(document.querySelector("#bind-restart")).toBeNull();
        expect(document.querySelector<HTMLInputElement>("#bind-input")?.value).toBe("192.0.2.1");
    });
});

describe("server access card — trusted proxies", () => {
    it("happy save: add → PUT the raw array, the rows and the toast follow the answer", async () => {
        const { fetchMock } = await boot();
        fireEvent.change(document.querySelector("#trust-add-input")!, { target: { value: "10.9.0.0/24" } });
        fireEvent.click(document.querySelector("#trust-add")!);
        await settle();
        expect(document.querySelector(".ordered-list")?.textContent).toContain("10.9.0.0/24"); // local add, not saved yet
        fireEvent.click(document.querySelector("#trust-save")!);
        await settle();

        expect(puts(fetchMock, "/api/settings/trust-proxy")).toEqual([["10.9.0.0/24"]]); // the RAW ARRAY body the endpoint parses
        expect(document.body.textContent).toContain("trust list saved — in effect from the next request");
        expect(document.querySelector("#trust-none")).toBeNull();
        expect(document.querySelector<HTMLButtonElement>("#trust-save")?.disabled).toBe(true); // the PUT answer is the new saved list (#427) — nothing left to save
    });

    it("remove drops the row and save PUTs the shorter list", async () => {
        await boot({ "/api/settings/trust-proxy": { entries: ["10.77.0.0/24", "127.0.0.1"], source: "settings" } });
        expect(document.querySelectorAll(".ordered-list-row")).toHaveLength(2);
        fireEvent.click(document.querySelector<HTMLButtonElement>('button[aria-label="remove"]')!);
        await settle();
        expect(document.querySelectorAll(".ordered-list-row")).toHaveLength(1);
        expect(document.querySelector(".ordered-list")?.textContent).toContain("127.0.0.1");
    });

    it("a saved list becomes the new baseline: save → remove → save PUTs []", async () => {
        const { fetchMock } = await boot();
        fireEvent.change(document.querySelector("#trust-add-input")!, { target: { value: "10.9.0.0/24" } });
        fireEvent.click(document.querySelector("#trust-add")!);
        fireEvent.click(document.querySelector("#trust-save")!);
        await settle();

        // #427: the PUT answer replaces the load-time snapshot, so the freshly saved row is NOT an unsaved change.
        expect(document.querySelector<HTMLButtonElement>("#trust-save")?.disabled).toBe(true);
        fireEvent.click(document.querySelector<HTMLButtonElement>('.ordered-list-row button[aria-label="remove"]')!);
        await settle();
        expect(document.querySelector<HTMLButtonElement>("#trust-save")?.disabled).toBe(false); // the editor diverged from the saved list again
        expect(document.querySelector("#trust-none")).not.toBeNull();
        fireEvent.click(document.querySelector("#trust-save")!);
        await settle();

        expect(puts(fetchMock, "/api/settings/trust-proxy")).toEqual([["10.9.0.0/24"], []]); // the removal really PUTs the empty list
        expect(document.querySelector<HTMLButtonElement>("#trust-save")?.disabled).toBe(true); // and the empty answer is the new baseline
    });

    it("400 inline: the endpoint's per-entry wording lands on the section's error line", async () => {
        await boot();
        fireEvent.change(document.querySelector("#trust-add-input")!, { target: { value: "not-an-ip/24" } });
        fireEvent.click(document.querySelector("#trust-add")!);
        fireEvent.click(document.querySelector("#trust-save")!);
        await settle();

        expect(document.querySelector("#trust-error")?.textContent).toContain("trust-proxy: 'not-an-ip/24' is neither an IP address nor an IP/CIDR network");
        expect(document.querySelector(".ordered-list")?.textContent).toContain("not-an-ip/24"); // the refused edit stays for the retry
        expect(document.querySelector<HTMLButtonElement>("#trust-save")?.disabled).toBe(false); // the saved list did not move (#427) — the edit is still unsaved
    });

    it("env-pinned: the notice names IDNET_WEB_TRUST_PROXY, the list has no remove buttons and the editor is disabled", async () => {
        await boot({ "/api/settings/trust-proxy": { entries: ["172.17.0.0/16"], source: "env" } });
        const notice = document.querySelector("#trust-env");
        expect(notice).not.toBeNull();
        expect(notice?.textContent).toContain("IDNET_WEB_TRUST_PROXY");
        expect(document.querySelector('.ordered-list-row button[aria-label="remove"]')).toBeNull(); // no remove while pinned
        expect(document.querySelector<HTMLInputElement>("#trust-add-input")?.disabled).toBe(true);
        expect(document.querySelector<HTMLButtonElement>("#trust-add")?.disabled).toBe(true);
        expect(document.querySelector(".ordered-list")?.textContent).toContain("172.17.0.0/16"); // the env entries are what is shown
    });
});

describe("server access card — public address pin", () => {
    it("happy set: PUT {ip} → the state line, the effective host and its badge all flip to the pin", async () => {
        const { fetchMock } = await boot();
        expect(document.querySelector("#pin-effective")?.textContent).toContain("not detected");
        fireEvent.change(document.querySelector("#pin-input")!, { target: { value: "203.0.113.9" } });
        fireEvent.click(document.querySelector("#pin-save")!);
        await settle();

        expect(puts(fetchMock, "/api/settings/public-ip")).toEqual([{ ip: "203.0.113.9" }]);
        expect(document.querySelector("#pin-state")?.textContent).toContain("pinned by");
        expect(document.querySelector("#pin-state")?.textContent).toContain("source: settings");
        expect(document.querySelector("#pin-effective")?.textContent).toContain("203.0.113.9"); // the re-GET of /api/server/address
        expect(document.querySelector("#pin-effective")?.textContent).toContain("source: pin");
    });

    it("400 inline: a hostname is not an IPv4 — the server's wording, verbatim", async () => {
        await boot();
        fireEvent.change(document.querySelector("#pin-input")!, { target: { value: "vpn.example.com" } });
        fireEvent.click(document.querySelector("#pin-save")!);
        await settle();

        expect(document.querySelector("#pin-error")?.textContent).toContain("bad 'ip' — expected an IPv4 address (e.g. \"203.0.113.9\")");
        expect(document.querySelector("#pin-state")?.textContent).toContain("no pin"); // nothing moved
    });

    it("clear: an env-seeded pin says so, clear+save PUTs null and auto-detection resumes on both lines", async () => {
        const { fetchMock } = await boot({
            "/api/settings/public-ip": { ip: "198.51.100.7", source: "env" },
            "/api/server/address": { host: "198.51.100.7", source: "pin" },
        });
        expect(document.querySelector("#pin-state")?.textContent).toContain("pinned by");
        expect(document.querySelector("#pin-state")?.textContent).toContain("IDNET_PUBLIC_IP");
        fireEvent.click(document.querySelector("#pin-clear")!);
        fireEvent.click(document.querySelector("#pin-save")!);
        await settle();

        expect(puts(fetchMock, "/api/settings/public-ip")).toEqual([{ ip: null }]);
        expect(document.querySelector("#pin-state")?.textContent).toContain("no pin");
        expect(document.querySelector("#pin-effective")?.textContent).toContain("not detected"); // the fallback answer takes the line back
        expect(document.body.textContent).toContain("pin cleared — auto-detection resumes");
    });
});
