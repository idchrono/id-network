// The TLS card of the Access page (spec #233): states (off-form, issuing, issued, error), the SSE-driven live
// refresh, client-side validation, the update-source follow-confirm (old → new, PUT /api/tls then
// PUT /api/downloads/source; cancel = TLS only), the disable off-mesh warning (touches nothing), and the read-only
// pinned card. Server contract: GET/PUT /api/tls + POST /api/tls/renew + the SSE `tls` event — faked by the
// fakeServer live mirror (same validation, same restart semantics, same error wording).
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { TlsStatus } from "../types";
import { createApi } from "../api";
import { getTls, putTls, renewTls } from "../api";
import { FakeEventSource, renderAuthed, setTlsState, settle, stubServer } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const future = (days: number): string => new Date(Date.now() + days * 86_400_000).toISOString();

const issued: TlsStatus = {
    enabled: true,
    domain: "vpn.example.com",
    email: "ops@example.com",
    pinnedByFlag: false,
    state: "issued",
    issuer: "R13 (Let's Encrypt)",
    notAfter: future(61),
    downloads: { enabled: true, pinned: false, effectiveBaseUrl: "http://10.77.0.1:8787/downloads/" },
};
const off: TlsStatus = {
    enabled: false,
    domain: "",
    email: null,
    pinnedByFlag: false,
    state: "disabled",
    downloads: { enabled: false, pinned: false, effectiveBaseUrl: null },
};

async function openTab(label: string): Promise<void> {
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === label);
    if (!btn) throw new Error(`the ${label} tab is missing from the tab bar`);
    fireEvent.click(btn);
    await settle(); // the card's mount GET lands before assertions run
}

const openAccess = async (tls: TlsStatus): Promise<ReturnType<typeof renderAuthed>> => {
    const view = await renderAuthed({ "/api/tls": tls });
    await openTab("Access");
    // the mount GET landed — the card paints its real state, never the "loading…" placeholder (no fixed-wait races)
    await waitFor(() => expect(document.querySelector("#tls-domain")).not.toBeNull());
    return view;
};

type FetchMockLike = { mock: { calls: [unknown, (RequestInit | undefined)?][] } };

const callsTo = (fetchMock: FetchMockLike, path: string, method: string): number[] =>
    fetchMock.mock.calls.map(([u, init], i) => (String(u) === path && (init?.method ?? "GET") === method ? i : -1)).filter((i) => i >= 0);

const bodyOf = (fetchMock: FetchMockLike, path: string, method: string): unknown[] =>
    callsTo(fetchMock, path, method).map((i) => JSON.parse(String(fetchMock.mock.calls[i][1]?.body)));

const text = (sel: string): string => document.querySelector(sel)?.textContent ?? "";

describe("tls api-client", () => {
    it("getTls / putTls / renewTls speak the endpoint contract (partial save merges; renew answers the view)", async () => {
        stubServer({ "/api/tls": issued });
        const api = createApi(() => "t", () => {});
        const view = await getTls(api);
        expect(view.domain).toBe("vpn.example.com");
        expect(view.state).toBe("issued");
        expect(view.downloads.effectiveBaseUrl).toBe("http://10.77.0.1:8787/downloads/");
        const saved = await putTls(api, { domain: "new.example.com" }); // partial: email/enabled stay
        expect(saved.domain).toBe("new.example.com");
        expect(saved.email).toBe("ops@example.com");
        const renew = await renewTls(api);
        expect(renew.domain).toBe("new.example.com");
    });

    it("renew on a stopped service throws the endpoint's 409 wording verbatim", async () => {
        stubServer({ "/api/tls": off });
        const api = createApi(() => "t", () => {});
        await expect(renewTls(api)).rejects.toThrow(/the built-in TLS is off — enable it first/);
    });
});

describe("tls card", () => {
    it("the off state renders the domain + email form and the enable button, and no disable/renew", async () => {
        await openAccess(off);
        expect(document.querySelector("#tls-domain")).not.toBeNull();
        expect(document.querySelector("#tls-email")).not.toBeNull();
        expect(text("#tls-save")).toBe("enable https");
        expect(document.querySelector("#tls-disable")).toBeNull();
        expect(document.querySelector("#tls-renew")).toBeNull();
        expect(text("#tls-state")).toContain("off");
    });

    it("enable flow: save PUTs {enabled,domain,email}; the card rides issuing (server answer) to issued (SSE refetch) with issuer, expiry and the https link", async () => {
        const { fetchMock, view } = await openAccess(off);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "vpn.example.com" } });
        fireEvent.input(document.querySelector("#tls-email")!, { target: { value: "ops@example.com" } });
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        expect(bodyOf(fetchMock, "/api/tls", "PUT")).toEqual([{ enabled: true, domain: "vpn.example.com", email: "ops@example.com" }]);
        // the PUT answer already says issuing (the mirror restarts the order like TlsEndpoints.Start)
        expect(text("#tls-state")).toContain("issuing");
        // the service finishes: the SSE `tls` frame makes the card re-read; GET now answers issued
        setTlsState({ state: "issued", issuer: "R13 (Let's Encrypt)", notAfter: future(61) });
        FakeEventSource.last!.fire("tls", { state: "issued", domain: "vpn.example.com", issuer: "R13 (Let's Encrypt)", notAfter: future(61) });
        await settle();
        expect((document.querySelector("#tls-open-link") as HTMLAnchorElement).getAttribute("href")).toBe("https://vpn.example.com/");
        expect(text("#tls-issued-detail")).toContain("R13 (Let's Encrypt)");
        expect(text("#tls-issued-detail")).toMatch(/expires in (60|61) d/);
        expect(view.container).not.toBeNull();
    });

    it("client-side validation blocks a save the CA would reject — scheme/port in the domain, and no email on enable — without any request", async () => {
        const { fetchMock } = await openAccess(off);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "https://vpn.example.com/admin" } });
        expect(text("#tls-domain-warning")).toContain("no scheme, port, path or IP address"); // inline, before saving
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        expect(callsTo(fetchMock, "/api/tls", "PUT")).toHaveLength(0);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "vpn.example.com" } });
        fireEvent.click(document.querySelector("#tls-save")!); // enabling without the CA contact
        await settle();
        expect(text("#tls-error")).toContain("email is required to enable https");
        expect(callsTo(fetchMock, "/api/tls", "PUT")).toHaveLength(0);
    });

    it("an invalid email warns and blocks without a request; a 400 the client cannot pre-empt renders the endpoint's wording verbatim", async () => {
        const { fetchMock } = await openAccess(off);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "vpn.example.com" } });
        fireEvent.input(document.querySelector("#tls-email")!, { target: { value: "ops@bad_range" } });
        expect(text("#tls-email-warning")).toContain("a contact address like ops@example.com");
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        expect(callsTo(fetchMock, "/api/tls", "PUT")).toHaveLength(0); // the warn blocked the save — no silent attempt
        // the server-authority path: a unicode hostname the client accepts (punycode), which the fake's charset
        // refuses — the card must show the endpoint's 400 sentence, not a generic failure.
        fireEvent.input(document.querySelector("#tls-email")!, { target: { value: "ops@example.com" } });
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "café.example.com" } });
        await settle();
        expect(document.querySelector("#tls-domain-warning")).toBeNull(); // client-side validation passes it
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        expect(callsTo(fetchMock, "/api/tls", "PUT")).toHaveLength(1);
        expect(text("#tls-error")).toContain("domain must be a hostname like vpn.example.com");
        expect(text("#tls-error")).toContain("café.example.com"); // the rejected value, the server's wording
    });

    it("the error state renders the CA message and the remediation VERBATIM and offers retry through POST /api/tls/renew", async () => {
        const seed: TlsStatus = {
            ...off,
            enabled: true,
            domain: "vpn.example.com",
            email: "ops@example.com",
            state: "error",
            error: "order for vpn.example.com failed: DNS did not answer the HTTP-01 challenge",
            remediation: "the server could not bind the public :443/:80 that https and the ACME challenge need — re-run `idnet-server install-service` so the service unit grants CAP_NET_BIND_SERVICE",
        };
        const { fetchMock } = await openAccess(seed);
        expect(text("#tls-error-msg")).toBe(seed.error);
        expect(text("#tls-remediation")).toBe(seed.remediation);
        fireEvent.click(document.querySelector("#tls-renew")!);
        await settle();
        expect(callsTo(fetchMock, "/api/tls/renew", "POST")).toHaveLength(1);
    });

    it("follow-confirm: a domain change with downloads on, unpinned and stale names old → new; confirming PUTs /api/tls THEN /api/downloads/source with the new https root", async () => {
        const { fetchMock } = await openAccess(issued);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "new.example.com" } });
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        const message = text("#confirm-message");
        expect(message).toContain("http://10.77.0.1:8787/downloads/"); // old named
        expect(message).toContain("https://new.example.com/downloads/"); // …→ new named
        fireEvent.click(document.querySelector("#confirm-ok")!);
        // the confirm chains three fetches deep (PUT tls → PUT downloads/source → refresh GET) — wait on the last one
        await waitFor(() => expect(callsTo(fetchMock, "/api/downloads/source", "PUT").length).toBeGreaterThan(0));
        const tlsPut = callsTo(fetchMock, "/api/tls", "PUT")[0];
        const dlPut = callsTo(fetchMock, "/api/downloads/source", "PUT")[0];
        expect(tlsPut).toBeDefined();
        expect(dlPut).toBeGreaterThan(tlsPut); // tls saved FIRST, then the source moves
        expect(bodyOf(fetchMock, "/api/tls", "PUT")).toEqual([{ domain: "new.example.com" }]);
        expect(bodyOf(fetchMock, "/api/downloads/source", "PUT")).toEqual([{ publicUrl: "https://new.example.com/downloads/" }]);
    });

    it("follow-cancel: cancelling the warning still saves TLS — and only TLS", async () => {
        const { fetchMock } = await openAccess(issued);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "new.example.com" } });
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        expect(document.querySelector("#confirm-ok")).not.toBeNull();
        fireEvent.click(document.querySelector("#confirm-cancel")!);
        await settle();
        expect(callsTo(fetchMock, "/api/tls", "PUT")).toHaveLength(1);
        expect(callsTo(fetchMock, "/api/downloads/source", "PUT")).toHaveLength(0);
    });

    it("no follow dialog when the source already answers at the domain's https root or is pinned — the save is silent-free either way", async () => {
        const matching: TlsStatus = { ...issued, downloads: { enabled: true, pinned: false, effectiveBaseUrl: "https://new.example.com/downloads/" } };
        const a = await openAccess(matching);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "new.example.com" } });
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        expect(document.querySelector("#confirm-ok")).toBeNull(); // root matches — nothing to follow
        expect(callsTo(a.fetchMock, "/api/downloads/source", "PUT")).toHaveLength(0);
        cleanup();
        const pinnedDl: TlsStatus = { ...issued, downloads: { enabled: true, pinned: true, effectiveBaseUrl: "https://downloads.example.com/downloads/" } };
        const b = await openAccess(pinnedDl);
        fireEvent.input(document.querySelector("#tls-domain")!, { target: { value: "new.example.com" } });
        fireEvent.click(document.querySelector("#tls-save")!);
        await settle();
        expect(document.querySelector("#confirm-ok")).toBeNull(); // pinned — the source is not ours to move
        expect(callsTo(b.fetchMock, "/api/downloads/source", "PUT")).toHaveLength(0);
    });

    it("disable while the update source IS the domain's https root warns with the off-mesh sentence and touches no source; cancel changes nothing", async () => {
        const seed: TlsStatus = { ...issued, downloads: { enabled: true, pinned: false, effectiveBaseUrl: "https://vpn.example.com/downloads/" } };
        const { fetchMock } = await openAccess(seed);
        fireEvent.click(document.querySelector("#tls-disable")!);
        await settle();
        expect(text("#confirm-message")).toContain("clients can no longer update off-mesh until you set another update source");
        fireEvent.click(document.querySelector("#confirm-cancel")!);
        await settle();
        expect(callsTo(fetchMock, "/api/tls", "PUT")).toHaveLength(0);
        expect(callsTo(fetchMock, "/api/downloads/source", "PUT")).toHaveLength(0);
        fireEvent.click(document.querySelector("#tls-disable")!);
        await settle();
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await settle();
        expect(bodyOf(fetchMock, "/api/tls", "PUT")).toEqual([{ enabled: false }]); // only TLS flipped
        expect(callsTo(fetchMock, "/api/downloads/source", "PUT")).toHaveLength(0); // the source stays as it is
    });

    it("disable with the source elsewhere needs no dialog and stops the service directly", async () => {
        const { fetchMock } = await openAccess(issued); // the seed's source is the mesh default, not the domain's root
        fireEvent.click(document.querySelector("#tls-disable")!);
        await settle();
        expect(document.querySelector("#confirm-ok")).toBeNull();
        expect(bodyOf(fetchMock, "/api/tls", "PUT")).toEqual([{ enabled: false }]);
    });

    it("pinnedByFlag renders the read-only card: pin note, disabled fields, no save/disable — renew stays allowed", async () => {
        const seed: TlsStatus = { ...issued, pinnedByFlag: true, domain: "tls.pinned.example.com", email: null };
        const { fetchMock } = await openAccess(seed);
        expect(text("#tls-pin-note")).toContain("pinned by the server option --tls-domain / IDNET_TLS_DOMAIN");
        expect((document.querySelector("#tls-domain") as HTMLInputElement).disabled).toBe(true);
        expect((document.querySelector("#tls-email") as HTMLInputElement).disabled).toBe(true);
        expect(document.querySelector("#tls-save")).toBeNull();
        expect(document.querySelector("#tls-disable")).toBeNull();
        fireEvent.click(document.querySelector("#tls-renew")!); // renew acts on the running service, not its config
        await settle();
        expect(callsTo(fetchMock, "/api/tls/renew", "POST")).toHaveLength(1);
    });

    it("SSE live refresh: every `tls` frame re-reads GET /api/tls and repaints both the card and the state strip", async () => {
        const { fetchMock } = await openAccess(off);
        const gets = callsTo(fetchMock, "/api/tls", "GET").length;
        setTlsState({ enabled: true, state: "issuing", domain: "vpn.example.com", email: "ops@example.com" });
        FakeEventSource.last!.fire("tls", { state: "issuing", domain: "vpn.example.com" });
        await settle();
        expect(callsTo(fetchMock, "/api/tls", "GET").length).toBe(gets + 1);
        expect(text("#tls-state")).toContain("issuing");
        expect(text("#access-tls")).toContain("issuing");
    });
});
