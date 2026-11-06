// The Security tab (plan server-web-2fa-totp task 06): status rendering both ways, the full enable walkthrough
// (setup → QR canvas + copyable base32 secret + the loud no-backup-codes/--web-totp-reset warning BEFORE confirming →
// confirm flips the status), the pending-unconfirmed state with re-generate, disable requiring a code, and error paths
// surfacing the fakeServer's verbatim {error} copy (the real endpoint's messages included). qrcode is mocked so the
// canvas survives jsdom (no 2d context there) and its call args are assertable.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { renderAuthed, SECURITY_SECRET, settle, stubServer, VALID_CODE } from "./fakeServer";

const { toCanvasMock } = vi.hoisted(() => ({ toCanvasMock: vi.fn(async (..._args: unknown[]): Promise<void> => undefined) }));
vi.mock("qrcode", () => ({ toCanvas: toCanvasMock }));

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const securityStatus = (enabled: boolean, hasPendingSetup = false) => ({ "/api/security/status": { enabled, hasPendingSetup } });

async function openSecurity(overrides: Record<string, unknown>) {
    const r = await renderAuthed(overrides);
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Security");
    if (!btn) throw new Error("the Security tab is missing from the tab bar");
    fireEvent.click(btn);
    await settle(); // the page's mount-time GET /api/security/status lands before assertions run
    return r;
}

const text = (sel: string): string => document.querySelector(sel)?.textContent ?? "";
const posts = (fetchMock: ReturnType<typeof stubServer>, path: string) =>
    fetchMock.mock.calls
        .filter(([u, init]) => String(u) === path && init?.method === "POST")
        .map(([, init]) => (init?.body ? JSON.parse(String(init.body)) : {})); // a POST with no body sends `{}` downstream

describe("security page", () => {
    it("renders the disabled state with an Enable button and no disable prompt", async () => {
        await openSecurity(securityStatus(false));
        expect(text("#security-status")).toBe("Two-factor authentication: disabled");
        expect(document.querySelector("#security-enable")).not.toBeNull();
        expect(document.querySelector("#security-disable-code")).toBeNull();
        expect(document.querySelector("#security-disable-warning")).toBeNull(); // no disable form rendered → no warning either
        expect(document.querySelector("#security-setup")).toBeNull();
    });

    it("renders the enabled state with a code prompt for disabling and no Enable button", async () => {
        await openSecurity(securityStatus(true));
        expect(text("#security-status")).toBe("Two-factor authentication: enabled");
        expect(document.querySelector("#security-disable-code")).not.toBeNull();
        expect(document.querySelector("#security-enable")).toBeNull();
    });

    it("full enable walkthrough: setup renders QR + secret + lockout warning before confirming; confirm flips the status", async () => {
        const { fetchMock } = await openSecurity(securityStatus(false));
        fireEvent.click(document.querySelector("#security-enable")!);
        await settle(); // POST /api/security/totp/setup lands → the enrollment card mounts

        expect(posts(fetchMock, "/api/security/totp/setup")).toEqual([{}]);
        expect(document.querySelector("#security-qr")?.tagName).toBe("CANVAS"); // QR of the otpauth URI is on screen…
        expect(toCanvasMock.mock.calls.some(([, arg]) => String(arg).includes(SECURITY_SECRET))).toBe(true); // …from this exact URI
        expect(text("#security-secret")).toBe(SECURITY_SECRET); // …plus the manual-entry base32 secret

        // The self-lockout warning must be readable BEFORE the operator confirms (plan AC): no backup codes at all.
        const warning = text("#security-lockout-warning");
        expect(warning.toLowerCase()).toContain("no backup codes");
        expect(warning).toContain("--web-totp-reset");

        fireEvent.change(document.querySelector("#security-confirm-code")!, { target: { value: VALID_CODE } });
        fireEvent.click(document.querySelector("#security-confirm")!);
        await settle();

        expect(posts(fetchMock, "/api/security/totp/confirm")).toEqual([{ code: VALID_CODE }]);
        expect(text("#security-status")).toBe("Two-factor authentication: enabled"); // status flipped without a reload
        expect(document.querySelector("#security-setup")).toBeNull(); // enrollment card gone; disable prompt takes its place
        expect(document.querySelector("#security-disable-code")).not.toBeNull();
        expect(document.querySelector("#toasts")?.textContent).toContain("two-factor authentication enabled");
    });

    it("a wrong confirm code shows the server's clock-drift error verbatim and keeps the setup open", async () => {
        const { fetchMock } = await openSecurity(securityStatus(false));
        fireEvent.click(document.querySelector("#security-enable")!);
        await settle();

        fireEvent.change(document.querySelector("#security-confirm-code")!, { target: { value: "000000" } });
        fireEvent.click(document.querySelector("#security-confirm")!);
        await settle();

        expect(text("#security-error")).toContain("that code did not match"); // {error} text surfaced as-is…
        expect(text("#security-error")).toContain("clock drift"); // …including the retry hint about phone/server clocks
        expect(posts(fetchMock, "/api/security/totp/confirm")).toEqual([{ code: "000000" }]); // it really was sent once
        expect(text("#security-status")).toBe("Two-factor authentication: disabled"); // nothing changed server-side
        expect(document.querySelector("#security-setup")).not.toBeNull(); // still confirming — retry within the window is fine
    });

    it("an unconfirmed pending setup shows 'scan then confirm' and re-generates via a fresh setup call", async () => {
        const { fetchMock } = await openSecurity(securityStatus(false, true));
        expect(text("#security-pending").toLowerCase()).toContain("scan then confirm");
        expect(document.querySelector("#security-enable")).toBeNull(); // the pending card owns this state

        fireEvent.click(document.querySelector("#security-regenerate")!);
        await settle();
        expect(posts(fetchMock, "/api/security/totp/setup")).toEqual([{}]); // Setup replaces the pending secret server-side
        expect(document.querySelector("#security-qr")?.tagName).toBe("CANVAS");
        expect(document.querySelector("#security-pending")).toBeNull();
    });

    it("warns BEFORE any click that disabling signs out every session, including this one", async () => {
        const { fetchMock } = await openSecurity(securityStatus(true));
        // plan #81 item 11: the admin learns of the sign-out from the page, not from the gate bounce — so the
        // warning must already be readable with the form rendered and the Disable button untouched.
        const warn = document.querySelector("#security-disable-warning");
        expect(warn).toBeInstanceOf(HTMLParagraphElement); // a real rendered paragraph…
        expect(warn!.className).toBe("warn"); // …in the warn tone, per the #security-lockout-warning idiom
        expect(warn!.hasAttribute("hidden")).toBe(false); // …not a hidden template line
        const copy = warn!.textContent!.toLowerCase();
        expect(copy).toContain("every session");
        expect(copy).toContain("including this one");
        expect(copy).toMatch(/signs out|signed out/);
        expect((document.querySelector("#security-disable") as HTMLButtonElement).disabled).toBe(true); // still untouched…
        expect(posts(fetchMock, "/api/security/totp/disable")).toEqual([]); // …nothing reached the endpoint
    });

    it("disable requires a code: empty input never reaches the server; a wrong one errors; the valid one disables", async () => {
        const { fetchMock } = await openSecurity(securityStatus(true));
        const disableBtn = document.querySelector("#security-disable") as HTMLButtonElement;
        expect(disableBtn.disabled).toBe(true); // no code typed → not even submittable…
        fireEvent.click(disableBtn);
        await settle();
        expect(posts(fetchMock, "/api/security/totp/disable")).toEqual([]); // …and nothing hit the wire

        fireEvent.change(document.querySelector("#security-disable-code")!, { target: { value: "000000" } });
        fireEvent.click(disableBtn);
        await settle();
        expect(text("#security-error")).toContain("that code is not currently valid"); // server's {error} verbatim
        expect(text("#security-status")).toBe("Two-factor authentication: enabled"); // wrong codes change nothing

        fireEvent.change(document.querySelector("#security-disable-code")!, { target: { value: VALID_CODE } });
        fireEvent.click(disableBtn);
        await settle();
        expect(posts(fetchMock, "/api/security/totp/disable")).toEqual([{ code: "000000" }, { code: VALID_CODE }]); // the wrong attempt is on the wire too; only the valid one changed anything
        expect(text("#security-status")).toBe("Two-factor authentication: disabled");
        expect(document.querySelector("#toasts")?.textContent).toContain("two-factor authentication disabled");
    });
});
