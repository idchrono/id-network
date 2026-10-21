// Proxy tab on the admin SPA (plan server-socks5-proxy task 05): the tab renders the GET /api/proxy settings + status, the
// device checklist hides revoked rows and the server's own `exit-node`, a save PUTs only what changed, and a saved new
// password surfaces the full socks5h:// string exactly once (gone after dismiss, the next save, or leaving the tab).
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ClientRow, ProxySettings } from "../types";
import { generatePassword } from "../components/ProxyPage";
import { renderAuthed, settle, stubServer } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const proxy: ProxySettings = {
    enabled: true,
    port: 1080,
    username: "alice",
    hasPassword: true,
    allowMode: "selected",
    allowedDevices: ["aa01"],
    status: { state: "listening", endpoint: "100.64.0.1:1080", activeConnections: 2 },
};

const clients: ClientRow[] = [
    { clientId: "c-1", name: "laptop", nodeIdHex: "aa01" },
    { clientId: "c-2", name: "phone", nodeIdHex: "bb02" },
    { clientId: "c-3", name: "old-tablet", nodeIdHex: "cc03", revoked: true },
    { clientId: "c-4", name: "exit-node", nodeIdHex: "ee00", gateway: true },
];

const seed = { "/api/proxy": proxy, "/api/clients": { clients } };

async function openTab(label: string): Promise<void> {
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === label);
    if (!btn) throw new Error(`the ${label} tab is missing from the tab bar`);
    fireEvent.click(btn);
    await settle(); // the page's mount-time GETs land before assertions run
}

const puts = (fetchMock: ReturnType<typeof stubServer>): unknown[] =>
    fetchMock.mock.calls.filter(([u, init]) => String(u) === "/api/proxy" && init?.method === "PUT").map(([, init]) => JSON.parse(String(init!.body)));

const text = (sel: string): string => document.querySelector(sel)?.textContent ?? "";

describe("proxy page", () => {
    it("the Proxy tab renders status, the connection string and a checklist without revoked devices or exit-node", async () => {
        await renderAuthed(seed);
        await openTab("Proxy");

        expect(text("#proxy-status")).toBe("Listening on 100.64.0.1:1080 · 2 active");
        expect(text("#proxy-conn")).toBe("socks5h://alice@100.64.0.1:1080"); // no password — it is write-only on the wire
        expect(document.querySelector("#proxy-pw-set")).not.toBeNull(); // hasPassword → "password set"

        const rows = [...document.querySelectorAll("#proxy-devices label")];
        expect(rows.map((r) => r.textContent!.trim())).toEqual(["laptop", "phone"]); // revoked + exit-node hidden
        expect((rows[0].querySelector("input") as HTMLInputElement).checked).toBe(true); // aa01 is allowed
        expect((rows[1].querySelector("input") as HTMLInputElement).checked).toBe(false);
    });

    it("an unavailable listener shows its reason", async () => {
        await renderAuthed({ ...seed, "/api/proxy": { ...proxy, status: { state: "unavailable", reason: "port 1080 is taken", activeConnections: 0 } } });
        await openTab("Proxy");
        expect(text("#proxy-status")).toBe("Unavailable: port 1080 is taken");
    });

    it("save sends a partial PUT with only the changed fields", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Proxy");

        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "1081" } });
        const phone = [...document.querySelectorAll("#proxy-devices label")][1].querySelector("input")!;
        fireEvent.click(phone); // add bb02 to the allow-list
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();

        expect(puts(fetchMock)).toEqual([{ port: 1081, allowedDevices: ["aa01", "bb02"] }]); // enabled/username/mode untouched → omitted
        expect(document.querySelector("#proxy-once")).toBeNull(); // no password was set — nothing to reveal
    });

    it("a saved new password is shown once as socks5h://user:pass@ip:port, then never again", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Proxy");

        fireEvent.click(document.querySelector("#proxy-generate")!);
        const pw = (document.querySelector("#proxy-password") as HTMLInputElement).value;
        expect(pw).toMatch(/^[A-Za-z0-9_-]{20}$/);

        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(puts(fetchMock)).toEqual([{ password: pw }]);
        expect(text("#proxy-once-url")).toBe(`socks5h://alice:${pw}@100.64.0.1:1080`);
        expect((document.querySelector("#proxy-password") as HTMLInputElement).value).toBe(""); // the field does not keep it

        await openTab("Devices");
        await openTab("Proxy"); // leaving the tab drops it — it was never in the store
        expect(document.querySelector("#proxy-once")).toBeNull();
        expect(document.body.textContent).not.toContain(pw);
    });

    it("the next save clears the one-time string", async () => {
        await renderAuthed(seed);
        await openTab("Proxy");
        fireEvent.change(document.querySelector("#proxy-password")!, { target: { value: "a-long-enough-pass" } });
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(document.querySelector("#proxy-once")).not.toBeNull();

        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "1082" } });
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(document.querySelector("#proxy-once")).toBeNull();
    });

    it("generatePassword yields 20 url-safe characters that differ between calls", () => {
        const a = generatePassword();
        expect(a).toMatch(/^[A-Za-z0-9_-]{20}$/);
        expect(generatePassword()).not.toBe(a);
    });
});
