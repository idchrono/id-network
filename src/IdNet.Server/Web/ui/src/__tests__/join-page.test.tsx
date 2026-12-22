// The join page (plan #81 item 3): it asks GET <url>/status before offering anything — a live link renders today's
// kit shell (deep link, download, copy), a dead link renders the shell WITH the server-stated reason (expired /
// already used / replaced / unknown) and NO control that could only fail, and a link that died between the probe
// and the click surfaces the server's error visibly instead of saving the 404 body as a .json file. Self-contained:
// fetch, URL.createObjectURL and anchor navigation are stubbed here, no shared fake server.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { render } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { Join } from "../join";

const TOKEN = "Zm9yLXBob25lLW9ubHkxMjM0NTY"; // 22 base64url chars, like NewToken() mints

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    window.history.pushState({}, "", "/");
});

interface StubResponse {
    ok: boolean;
    status: number;
    body: unknown;
    headers?: Record<string, string>;
}

const jsonResponse = (body: unknown, ok = true, status = ok ? 200 : 404, headers: Record<string, string> = {}): StubResponse =>
    ({ ok, status, body, headers });

/** Routes by absolute url; returns a fetch mock. Every call records its { url, init } for contract asserts. */
function stubFetch(routes: Record<string, StubResponse | ((url: string) => StubResponse)>) {
    const calls: Array<{ url: string; init?: RequestInit }> = [];
    const fetchMock = vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        calls.push({ url, init });
        const route = routes[url];
        const res = typeof route === "function" ? route(url) : route;
        if (!res) return Promise.reject(new Error("no stub for " + url));
        const headers = new Headers(res.headers);
        return Promise.resolve({
            ok: res.ok,
            status: res.status,
            headers: { get: (k: string) => headers.get(k) },
            json: async () => res.body,
            blob: async () => new Blob([JSON.stringify(res.body)], { type: "application/json" }),
        });
    });
    vi.stubGlobal("fetch", fetchMock);
    return { calls };
}

const open = (name: string) => window.history.pushState({}, "", "/join/" + name + "-" + TOKEN);
const statusUrl = () => window.location.origin + "/join/" + "qr-phone-" + TOKEN + "/status";
const cfgUrl = () => window.location.origin + "/join/" + "qr-phone-" + TOKEN + "/config";

describe("join page", () => {
    it("a live link probes /status no-store and renders the kit shell unchanged", async () => {
        open("qr-phone");
        const { calls } = stubFetch({ [statusUrl()]: jsonResponse({ live: true }) });
        const view = render(<Join />);
        await waitFor(() => expect(view.container.querySelector("#download")).not.toBeNull());

        const probe = calls.find((c) => c.url === statusUrl());
        expect(probe).toBeDefined();
        expect(probe?.init?.cache).toBe("no-store"); // the probe is public and must never be cached
        expect(view.container.querySelector("#open-app")?.getAttribute("href"))
            .toBe("idnet://join?url=" + encodeURIComponent(cfgUrl())); // the deep link still hands over the config url
        expect(view.container.textContent).toContain("one-time");
        expect(view.container.querySelector("#copy")).not.toBeNull();
    });

    it("a visitor whose device has no app is pointed to INSTALL.md in a new tab (plan #83 item 6, spec #461)", async () => {
        open("qr-phone");
        stubFetch({ [statusUrl()]: jsonResponse({ live: true }) });
        const view = render(<Join />);
        await waitFor(() => expect(view.container.querySelector("#download")).not.toBeNull());

        const link = view.container.querySelector("#get-app");
        expect(link?.getAttribute("href")).toBe("https://github.com/idchrono/id-network/blob/master/INSTALL.md"); // the server hosts no downloads any more
        expect(link?.getAttribute("target")).toBe("_blank"); // a new tab keeps this one-time link open to finish the join
        expect(link?.getAttribute("rel")).toContain("noopener");
        expect(link?.parentElement?.textContent).toContain("Don't have the idnet app"); // wording frames it as the not-installed path
    });

    it("renders the stated reason for a dead link and offers no controls that could only fail", async () => {
        const cases: Array<[string, string]> = [
            ["expired", "This join link has expired."],
            ["already used", "This join link has already been used"],
            ["replaced", "This join link was replaced"],
            ["unknown", "This join link is unknown to this server"],
        ];
        for (const [reason, expected] of cases) {
            open("qr-phone");
            stubFetch({ [statusUrl()]: jsonResponse({ live: false, reason }) });
            const view = render(<Join />);
            await waitFor(() => expect(view.container.querySelector("#join-reason")).not.toBeNull());

            expect(view.container.querySelector("#join-reason")?.textContent).toContain(expected);
            expect(view.container.querySelector("#download")).toBeNull(); // no download control on a spent link…
            expect(view.container.querySelector("#open-app")).toBeNull(); // …and no deep link to a config that 404s
            cleanup();
        }
    });

    it("a link spent between the probe and the click shows the server's error instead of saving a 404 body", async () => {
        open("qr-phone");
        stubFetch({
            [statusUrl()]: jsonResponse({ live: true }),
            [cfgUrl()]: jsonResponse({ error: "the join link has expired" }, false),
        });
        const createUrl = vi.fn(() => "blob:never");
        URL.createObjectURL = createUrl as unknown as typeof URL.createObjectURL; // jsdom ships neither — the handler must not touch either on failure
        URL.revokeObjectURL = vi.fn() as unknown as typeof URL.revokeObjectURL;
        const view = render(<Join />);
        await waitFor(() => expect(view.container.querySelector("#download")).not.toBeNull());

        fireEvent.click(view.container.querySelector("#download") as HTMLButtonElement);
        await waitFor(() => expect(view.container.querySelector("#download-error")?.textContent)
            .toContain("the join link has expired")); // reason surfaced on the page, not saved as a file
        expect(createUrl).not.toHaveBeenCalled(); // nothing was handed to the browser to save
    });

    it("a live config download saves the file named by the server, through an object url", async () => {
        open("qr-phone");
        stubFetch({
            [statusUrl()]: jsonResponse({ live: true }),
            [cfgUrl()]: jsonResponse({ server: "203.0.113.7" }, true, 200, { "content-disposition": 'attachment; filename="idnet-qr-phone.json"' }),
        });
        const createUrl = vi.fn(() => "blob:saved");
        const revoke = vi.fn();
        URL.createObjectURL = createUrl as unknown as typeof URL.createObjectURL;
        URL.revokeObjectURL = revoke as unknown as typeof URL.revokeObjectURL;
        const clickSpy = vi.spyOn(window.HTMLAnchorElement.prototype, "click").mockImplementation(() => undefined);
        const view = render(<Join />);
        await waitFor(() => expect(view.container.querySelector("#download")).not.toBeNull());

        fireEvent.click(view.container.querySelector("#download") as HTMLButtonElement);
        await waitFor(() => expect(createUrl).toHaveBeenCalledTimes(1)); // the config blob was wrapped as a download…
        expect(clickSpy).toHaveBeenCalledTimes(1); // …and the save fired — with no error surfaced
        expect(view.container.querySelector("#download-error")).toBeNull();
        expect(revoke).toHaveBeenCalledTimes(1); // the object url is freed after the click
    });

    it("a server that cannot answer the probe says so instead of hanging or lying", async () => {
        open("qr-phone");
        stubFetch({ [statusUrl()]: jsonResponse({ error: "join links are not wired on this server" }, false, 503) });
        const view = render(<Join />);
        await waitFor(() => expect(view.container.textContent).toContain("Could not reach the server"));
        expect(view.container.querySelector("#download")).toBeNull();
    });
});
