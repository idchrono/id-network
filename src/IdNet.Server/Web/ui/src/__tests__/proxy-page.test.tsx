// Proxy tab on the admin SPA (plans server-socks5-proxy + server-http-proxy): the tab renders the GET /api/proxy settings
// plus one status line per protocol, a save PUTs only what changed (including the HTTP toggle/port), and a saved new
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
    httpEnabled: false, // the HTTP side is an independent toggle — off in this seed
    httpPort: 3128,
    username: "alice",
    hasPassword: true,
    allowMode: "selected",
    allowedDevices: ["aa01"],
    status: { state: "listening", listeners: [{ protocol: "socks5", endpoint: "100.64.0.1:1080", activeConnections: 2 }] },
};

const clients: ClientRow[] = [
    { clientId: "c-1", name: "laptop", nodeIdHex: "aa01" },
    { clientId: "c-2", name: "phone", nodeIdHex: "bb02" },
    { clientId: "c-3", name: "old-tablet", nodeIdHex: "cc03", revoked: true },
    { clientId: "c-4", name: "server", nodeIdHex: "ee00" }, // the server's own embedded member — hidden from the checklist
    { clientId: "c-5", name: "server-12345678", nodeIdHex: "ee01" }, // the suffixed self-name form — hidden too
    { clientId: "c-6", name: "server-room", nodeIdHex: "ee02" }, // a mere "server-" prefix: a user device, served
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
    it("the Proxy tab renders both status lines, the connection strings and a checklist without revoked devices or the server's own node (prefix look-alikes stay)", async () => {
        await renderAuthed(seed);
        await openTab("Access");

        expect(text("#proxy-status-socks5")).toBe("SOCKS5: listening on 100.64.0.1:1080 · 2 active");
        expect(text("#proxy-status-http")).toBe("HTTP: stopped"); // enabled=false and unbound → the protocol's own line says so
        // Plan #84: the overlay-only fact is its own statement at the status block, ahead of the listener lines it
        // qualifies — and nowhere else, the intro no longer buries it mid-sentence.
        const note = document.querySelector("#proxy-overlay-note")!;
        expect(text("#proxy-overlay-note")).toContain("available only inside the mesh (overlay address)");
        expect(document.querySelector("#proxy-status")!.contains(note)).toBe(true);
        expect(note.compareDocumentPosition(document.querySelector("#proxy-status-socks5")!) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
        expect(document.body.textContent!.match(/available only inside the mesh/g)!.length).toBe(1);
        expect(text("#proxy-conn")).toBe("socks5h://alice@100.64.0.1:1080"); // no password — it is write-only on the wire
        expect(text("#proxy-http-hint")).toContain(`HTTP_PROXY=http://alice@<server-mesh-ip>:3128`); // env-var hint, never a password
        // Plan #92: an endpoint is printed exactly twice — status line + connection string. The port captions are just
        // the label text again, so the bound socks5 ip:port appears only in its status line and the copyable string,
        // and the unbound HTTP placeholder only on its two env-var lines (a caption suffix would make it three).
        expect(document.body.textContent!.match(/100\.64\.0\.1:1080/g)!.length).toBe(2);
        expect(document.body.textContent!.match(/<server-mesh-ip>:3128/g)!.length).toBe(2);
        expect([...document.querySelectorAll(".field > label")].map((l) => l.textContent!).filter((t) => t.includes("port"))).toEqual(["SOCKS5 port", "HTTP port"]);
        expect(document.querySelector("#proxy-pw-set")).not.toBeNull(); // hasPassword → "password set"

        const rows = [...document.querySelectorAll("#proxy-devices label")];
        expect(rows.map((r) => r.textContent!.trim())).toEqual(["laptop", "phone", "server-room"]); // revoked + both self-name forms hidden, server-room served
        expect((rows[0].querySelector("input") as HTMLInputElement).checked).toBe(true); // aa01 is allowed
        expect((rows[1].querySelector("input") as HTMLInputElement).checked).toBe(false);
    });

    it("a bound HTTP listener gets its own status line and endpoint", async () => {
        await renderAuthed({
            ...seed,
            "/api/proxy": {
                ...proxy,
                httpEnabled: true,
                status: { state: "listening", listeners: [...proxy.status.listeners, { protocol: "http" as const, endpoint: "100.64.0.1:3128", activeConnections: 5 }] },
            },
        });
        await openTab("Access");

        expect(text("#proxy-status-http")).toBe("HTTP: listening on 100.64.0.1:3128 · 5 active");
        expect(text("#proxy-conn")).toContain("@100.64.0.1:1080"); // each protocol points at its own endpoint…
        expect(text("#proxy-http-hint")).toContain("http://alice@100.64.0.1:3128"); // …socks and http never mix lines
    });

    it("an unavailable listener shows the shared reason on both enabled protocols", async () => {
        await renderAuthed({ ...seed, "/api/proxy": { ...proxy, status: { state: "unavailable", reason: "port 1080 is taken", listeners: [] } } });
        await openTab("Access");

        expect(text("#proxy-status-socks5")).toBe("SOCKS5: unavailable — port 1080 is taken"); // enabled but unbound → the reason rides on its line…
        expect(text("#proxy-status-http")).toBe("HTTP: stopped"); // …while a disabled protocol still just says "stopped"
    });

    // Plan #81 task 07 — manual refresh. A switchable GET /api/proxy payload, the dashboard test's wirePollFailure
    // idiom turned to live status: until a test calls the setter the canned table row answers, afterwards every GET
    // answers the freshly installed object — a new reference, exactly what fresh JSON from the real server is.
    const wireProxyStatus = (fetchMock: ReturnType<typeof stubServer>): ((p: ProxySettings) => void) => {
        let swapped: ProxySettings | null = null;
        const real = fetchMock.getMockImplementation()!;
        fetchMock.mockImplementation(async (path: string | URL, init?: RequestInit) => {
            const payload = swapped;
            if (payload && String(path) === "/api/proxy" && !init?.method)
                return { status: 200, ok: true, statusText: "OK", json: async () => payload };
            return real(path, init);
        });
        return (p: ProxySettings) => {
            swapped = p;
        };
    };

    const gets = (fetchMock: ReturnType<typeof stubServer>): number =>
        fetchMock.mock.calls.filter(([u, init]) => String(u) === "/api/proxy" && !init?.method).length;

    it("refresh re-fetches GET /api/proxy and re-renders the status lines from the new payload", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");
        const setStatus = wireProxyStatus(fetchMock);
        expect(text("#proxy-status-socks5")).toBe("SOCKS5: listening on 100.64.0.1:1080 · 2 active");
        const before = gets(fetchMock);

        setStatus({ ...proxy, username: "bob", status: { state: "unavailable", reason: "port 1080 is taken", listeners: [] } });
        fireEvent.click(document.querySelector("#proxy-refresh")!);
        await settle();

        expect(gets(fetchMock)).toBe(before + 1); // one fresh GET /api/proxy
        expect(text("#proxy-status-socks5")).toBe("SOCKS5: unavailable — port 1080 is taken"); // the dead bind shows…
        expect(text("#proxy-status")).not.toContain("listening"); // …and the stale "listening on …" line is gone
        expect((document.querySelector("#proxy-username") as HTMLInputElement).value).toBe("bob"); // pristine form followed the new payload
    });

    it("refresh keeps an edited field and still updates the status lines", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");
        const setStatus = wireProxyStatus(fetchMock);

        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "1081" } }); // dirty the form
        setStatus({ ...proxy, status: { state: "listening", listeners: [{ protocol: "socks5", endpoint: "100.64.0.9:1080", activeConnections: 0 }] } }); // server restart, new overlay ip
        fireEvent.click(document.querySelector("#proxy-refresh")!);
        await settle();

        expect((document.querySelector("#proxy-port") as HTMLInputElement).value).toBe("1081"); // the edit is not clobbered
        expect(text("#proxy-status-socks5")).toBe("SOCKS5: listening on 100.64.0.9:1080 · 0 active"); // the status moved on anyway
    });

    it("a failing refresh says so in the error line and keeps the page usable", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");
        let fail = false;
        const real = fetchMock.getMockImplementation()!;
        fetchMock.mockImplementation(async (path: string | URL, init?: RequestInit) => {
            if (fail && String(path) === "/api/proxy" && !init?.method) throw new Error("proxy status fetch boom");
            return real(path, init);
        });

        fail = true;
        fireEvent.click(document.querySelector("#proxy-refresh")!);
        await settle();

        expect(document.querySelector("#proxy-save")?.closest(".btns")?.querySelector(".error")?.textContent).toBe("proxy status fetch boom"); // errText line — no silent no-op (scoped to the proxy card: Access stacks Security above Proxy)
        expect(text("#proxy-status-socks5")).toBe("SOCKS5: listening on 100.64.0.1:1080 · 2 active"); // last known status kept…
        expect((document.querySelector("#proxy-port") as HTMLInputElement).value).toBe("1080"); // …and the form intact

        fail = false;
        fireEvent.click(document.querySelector("#proxy-refresh")!);
        await settle();
        expect(document.querySelector("#proxy-save")?.closest(".btns")?.querySelector(".error")?.textContent).toBe(""); // a good refresh clears the line
    });

    it("save sends a partial PUT with only the changed fields", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");

        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "1081" } });
        const phone = [...document.querySelectorAll("#proxy-devices label")][1].querySelector("input")!;
        fireEvent.click(phone); // add bb02 to the allow-list
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();

        expect(puts(fetchMock)).toEqual([{ port: 1081, allowedDevices: ["aa01", "bb02"] }]); // enabled/httpEnabled/username/mode untouched → omitted
        expect(document.querySelector("#proxy-once")).toBeNull(); // no password was set — nothing to reveal
    });

    it("the HTTP toggle and port save as their own partial fields", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");

        fireEvent.click(document.querySelector("#proxy-http-enabled")!); // seed: off → on…
        fireEvent.change(document.querySelector("#proxy-http-port")!, { target: { value: "8080" } }); // …and a new port
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();

        expect(puts(fetchMock)).toEqual([{ httpEnabled: true, httpPort: 8080 }]); // nothing else changed → nothing else sent
    });

    it("a saved new password is shown once as socks5h://user:pass@ip:port, then never again", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");

        fireEvent.click(document.querySelector("#proxy-generate")!);
        const pw = (document.querySelector("#proxy-password") as HTMLInputElement).value;
        expect(pw).toMatch(/^[A-Za-z0-9_-]{20}$/);

        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(puts(fetchMock)).toEqual([{ password: pw }]);
        expect(text("#proxy-once-url")).toBe(`socks5h://alice:${pw}@100.64.0.1:1080`); // the SOCKS listener's endpoint only…
        expect(document.body.textContent).not.toContain(`${pw}@<server-mesh-ip>:3128`); // …the HTTP hint never carries a password
        expect((document.querySelector("#proxy-password") as HTMLInputElement).value).toBe(""); // the field does not keep it

        await openTab("Overview"); // navigating to another tab drops the draft — it was never in the store
        expect(document.querySelector("#proxy-once")).toBeNull();
    });

    it("the next save clears the one-time string", async () => {
        await renderAuthed(seed);
        await openTab("Access");
        fireEvent.change(document.querySelector("#proxy-password")!, { target: { value: "a-long-enough-pass" } });
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(document.querySelector("#proxy-once")).not.toBeNull();

        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "1082" } });
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(document.querySelector("#proxy-once")).toBeNull();
    });

    // Plan #82 task 03: the inline hints name the way out of each dead end. Plan #92 deduped the password-reset
    // sentence: #proxy-pw-hint stays the page's single render of it — the #proxy-once panel keeps only the hash fact.
    it("the reset sentence renders once on screen — the one-time reveal keeps only the hash sentence", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");

        expect(text("#proxy-pw-hint")).toContain("never asks for the previous password");

        fireEvent.click(document.querySelector("#proxy-generate")!);
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(puts(fetchMock).length).toBe(1);
        expect(text("#proxy-once")).toContain("this string cannot be shown again"); // the panel keeps the first sentence…
        expect(document.body.textContent!.match(/never asks for the previous password/g)!.length).toBe(1); // …and the reveal no longer repeats the reset hint
    });

    it("enabling a protocol without credentials warns inline under the switch, and saving still reaches the server", async () => {
        const { fetchMock } = await renderAuthed({ ...seed, "/api/proxy": { ...proxy, enabled: false, httpEnabled: false, username: "", hasPassword: false } });
        await openTab("Access");
        expect(document.querySelector("#proxy-credentials-warning")).toBeNull(); // nothing enabled → nothing to warn about

        // plan #156: the enable controls are ui/Switch buttons (the radio pair + device checklist below stay native inputs)
        for (const id of ["#proxy-enabled", "#proxy-http-enabled"]) {
            const sw = document.querySelector<HTMLElement>(id)!;
            expect(sw.tagName).toBe("BUTTON");
            expect(sw.getAttribute("role")).toBe("switch");
            expect(sw.getAttribute("aria-checked")).toBe("false");
        }
        expect(document.querySelectorAll("#proxy-devices input[type=\"checkbox\"], .field input[type=\"radio\"]").length).toBeGreaterThan(1);

        fireEvent.click(document.querySelector("#proxy-enabled")!); // SOCKS5 on: no username, no password set or typed
        expect(document.querySelector<HTMLElement>("#proxy-enabled")!.getAttribute("aria-checked")).toBe("true");
        expect(text("#proxy-credentials-warning")).toContain("will not start the proxy");
        fireEvent.click(document.querySelector("#proxy-http-enabled")!); // HTTP on too → its switch warns as well
        expect(text("#proxy-http-credentials-warning")).toContain("will not start the proxy");

        // the warning is pre-save advice only — the server stays the authority and still receives the save
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(puts(fetchMock)).toEqual([{ enabled: true, httpEnabled: true }]);
    });

    it("clearing the enabled SOCKS5 port warns inline instead of silently dropping out of the diff", async () => {
        const { fetchMock } = await renderAuthed(seed);
        await openTab("Access");
        expect(document.querySelector("#proxy-port-warning")).toBeNull(); // the seeded 1080 is fine

        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "" } }); // blank → parseInt NaN
        expect(text("#proxy-port-warning")).toContain("between 1024 and 65535");
        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "99" } }); // an integer below min is just as invalid
        expect(text("#proxy-port-warning")).not.toBe("");
        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "1081" } });
        expect(document.querySelector("#proxy-port-warning")).toBeNull(); // a good port clears the warning

        fireEvent.change(document.querySelector("#proxy-port")!, { target: { value: "" } });
        fireEvent.click(document.querySelector("#proxy-save")!);
        await settle();
        expect(puts(fetchMock)).toEqual([{ port: null }]); // NaN still crosses as null (the silent keep-old-port) — the warning is what surfaces it before the click
    });

    // Plan #103 (issue #103): one sentence, one owner — the intro says what the proxies are and how to point at them.
    // The shared-credentials Basic-auth fact reads once on its own line under the connection strings (#220), the
    // mesh-only fact once on #proxy-overlay-note (plan #84); the intro no longer repeats either.
    it("the intro carries neither the Basic-auth nor the mesh-IP fragment — each fact sits once on its dedicated line", async () => {
        await renderAuthed(seed);
        await openTab("Access");

        const intro = text("#proxy-intro");
        expect(intro).toContain("A SOCKS5 and an HTTP proxy"); // it still says what the proxies are
        expect(intro).toContain("Use socks5h:// so names resolve on the server"); // the usage guidance survives
        expect(intro).not.toContain("Basic auth");
        expect(intro).not.toMatch(/mesh IP/i); // the sentence #84 moved to #proxy-overlay-note left no copy here

        const body = document.body.textContent!;
        expect(body.match(/Basic auth/g)!.length).toBe(1); // exactly the line under the HTTP env-var hints
        expect(body.match(/available only inside the mesh/g)!.length).toBe(1); // exactly #proxy-overlay-note
    });

    it("generatePassword yields 20 url-safe characters that differ between calls", () => {
        const a = generatePassword();
        expect(a).toMatch(/^[A-Za-z0-9_-]{20}$/);
        expect(generatePassword()).not.toBe(a);
    });
});
