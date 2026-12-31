// The Access page's TLS card (spec #640): the built-in https status, the loaded certificate's subject + expiry (with
// the server's 14-day Warn mirrored), the resolved cert/key paths, and the restart-applied toggle — PUT {enabled}
// answers 204 and the re-GET surfaces the restart notice while the saved value and the served scheme disagree. The
// fake server mirrors GET/PUT /api/settings/tls live (src/__tests__/fakeServer.ts), the validation wording is the
// endpoint's own, and the card shows the server's text unedited.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, settle } from "./fakeServer";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const TLS_CERT = "/var/lib/idnet/tls/cert.pem";
const TLS_KEY = "/var/lib/idnet/tls/key.pem";
const SUBJECT = "CN=mesh-control.example-company-infrastructure.net";
const inDays = (days: number): string => new Date(Date.now() + days * 86_400_000).toISOString();

// The card lives on the Access tab — renderAuthed lands on Overview, so open Access and settle its mount GETs.
const boot = async (overrides: Record<string, unknown> = {}) => {
    const { fetchMock, ...rest } = await renderAuthed(overrides);
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Access");
    if (!btn) throw new Error("the Access tab is missing from the tab bar");
    fireEvent.click(btn);
    await settle();
    return { fetchMock, ...rest };
};

type FetchMock = Awaited<ReturnType<typeof renderAuthed>>["fetchMock"];
const puts = (fetchMock: FetchMock, path: string): unknown[] =>
    fetchMock.mock.calls
        .filter(([p, init]) => String(p) === path && init?.method === "PUT")
        .map(([, init]) => JSON.parse(String(init?.body)));

const text = (sel: string): string => document.querySelector(sel)?.textContent ?? "";
const tlsRow = (row: Record<string, unknown>) => ({ "/api/settings/tls": row });

describe("TLS card — status and certificate", () => {
    it("renders the off posture: plain http, the resolved paths, the toggle off, no certificate line", async () => {
        await boot(tlsRow({ enabled: false, serving: false, certPath: TLS_CERT, keyPath: TLS_KEY, restartRequired: false }));
        expect(document.querySelector("#tls")).not.toBeNull();
        expect(text("#tls-status")).toContain("plain http");
        expect(document.querySelector("#tls-cert")).toBeNull(); // nothing loaded — no certificate line
        expect(text("#tls-paths")).toContain(TLS_CERT);
        expect(text("#tls-paths")).toContain(TLS_KEY);
        expect(document.querySelector("#tls-enable")?.getAttribute("aria-checked")).toBe("false");
        expect(document.querySelector("#tls-restart")).toBeNull();
        expect(document.querySelector("#tls-expiry")).toBeNull();
    });

    it("renders the serving posture: https, the subject and a healthy expiry, no warn", async () => {
        await boot(tlsRow({ enabled: true, serving: true, certPath: TLS_CERT, keyPath: TLS_KEY, subject: SUBJECT, notAfterUtc: inDays(180), restartRequired: false }));
        expect(text("#tls-status")).toContain("https");
        expect(text("#tls-cert")).toContain(SUBJECT);
        expect(document.querySelector("#tls-expiry")).toBeNull(); // 180 days out — outside the 14-day Warn window
        expect(document.querySelector("#tls-enable")?.getAttribute("aria-checked")).toBe("true");
    });

    it("mirrors the server's 14-day Warn: a certificate expiring soon turns the expiry line + notice warn", async () => {
        await boot(tlsRow({ enabled: true, serving: true, certPath: TLS_CERT, keyPath: TLS_KEY, subject: SUBJECT, notAfterUtc: inDays(6), restartRequired: false }));
        const notice = document.querySelector("#tls-expiry");
        expect(notice).not.toBeNull();
        expect(notice?.className).toContain("warn");
        expect(text("#tls-cert")).toContain("expires in 6 day(s)");
    });

    it("renders an expired certificate as an err notice naming the lapse", async () => {
        await boot(tlsRow({ enabled: true, serving: true, certPath: TLS_CERT, keyPath: TLS_KEY, subject: SUBJECT, notAfterUtc: inDays(-2), restartRequired: false }));
        const notice = document.querySelector("#tls-expiry");
        expect(notice).not.toBeNull();
        expect(notice?.className).toContain("err");
        expect(notice?.textContent).toContain("certificate expired");
        expect(text("#tls-cert")).toContain("expired 2 day(s) ago");
    });
});

describe("TLS card — the restart-applied toggle", () => {
    it("enabling from off PUTs {enabled:true}, re-GETs, and surfaces the restart notice", async () => {
        const { fetchMock } = await boot(tlsRow({ enabled: false, serving: false, certPath: TLS_CERT, keyPath: TLS_KEY, restartRequired: false }));
        fireEvent.click(document.querySelector("#tls-enable")!);
        await settle();

        expect(puts(fetchMock, "/api/settings/tls")).toEqual([{ enabled: true }]);
        // The 204 cannot echo anything — the re-GET answers the saved state, and the saved-vs-serving diff is the notice.
        const notice = document.querySelector("#tls-restart");
        expect(notice).not.toBeNull();
        expect(notice?.textContent).toContain("restart required");
        expect(notice?.textContent).toContain("the next start serves https");
        expect(document.querySelector("#tls-error")?.textContent).toBe("");
    });

    it("disabling from serving PUTs {enabled:false} and says the process keeps https until the restart", async () => {
        const { fetchMock } = await boot(tlsRow({ enabled: true, serving: true, certPath: TLS_CERT, keyPath: TLS_KEY, subject: SUBJECT, notAfterUtc: inDays(180), restartRequired: false }));
        fireEvent.click(document.querySelector("#tls-enable")!);
        await settle();

        expect(puts(fetchMock, "/api/settings/tls")).toEqual([{ enabled: false }]);
        const notice = document.querySelector("#tls-restart");
        expect(notice).not.toBeNull();
        expect(notice?.textContent).toContain("this process keeps serving https until then");
    });
});