// The Security tab (plan server-web-2fa-totp task 06): status rendering both ways, the full enable walkthrough
// (setup → QR canvas + copyable base32 secret + the loud no-backup-codes/--web-totp-reset warning BEFORE confirming →
// confirm flips the status), the pending-unconfirmed state with re-generate, disable requiring a code, and error paths
// surfacing the fakeServer's verbatim {error} copy (the real endpoint's messages included). qrcode is mocked so the
// canvas survives jsdom (no 2d context there) and its call args are assertable. Plan #82 adds the dead-end exits:
// in-panel regenerate, the stale-QR hint on a failed confirm, and the Retry on a failed status GET.
import { cleanup, fireEvent, waitFor } from "@testing-library/react";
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
    const btn = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Access");
    if (!btn) throw new Error("the Access tab is missing from the tab bar");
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
        // plan #84 task 06: the state word rides the kit Badge — the password-state idiom, err on the negative.
        expect(document.querySelector("#security-status .badge")?.textContent).toBe("disabled");
        expect(document.querySelector("#security-status .badge")?.className).toContain("err");
        expect(document.querySelector("#security-enable")).not.toBeNull();
        expect(document.querySelector("#security-disable-code")).toBeNull();
        expect(document.querySelector("#security-disable-warning")).toBeNull(); // no disable form rendered → no warning either
        expect(document.querySelector("#security-setup")).toBeNull();
    });

    it("renders the enabled state with a code prompt for disabling and no Enable button", async () => {
        await openSecurity(securityStatus(true));
        expect(text("#security-status")).toBe("Two-factor authentication: enabled");
        // The positive state rides the Badge's neutral tone, like the password-set state.
        expect(document.querySelector("#security-status .badge")?.textContent).toBe("enabled");
        expect(document.querySelector("#security-status .badge.err")).toBeNull();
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
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("two-factor authentication enabled"));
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
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("two-factor authentication disabled"));
    });

    it("the open setup panel regenerates in place: a fresh setup POST, a redrawn QR, the error cleared", async () => {
        const { fetchMock } = await openSecurity(securityStatus(false));
        fireEvent.click(document.querySelector("#security-enable")!);
        await settle();
        const drawsAfterEnable = toCanvasMock.mock.calls.length;

        // Fail a confirm first so the same click also proves regenerating clears the error line.
        fireEvent.change(document.querySelector("#security-confirm-code")!, { target: { value: "000000" } });
        fireEvent.click(document.querySelector("#security-confirm")!);
        await settle();
        expect(text("#security-error")).toContain("that code did not match");

        fireEvent.click(document.querySelector("#security-setup-regenerate")!);
        await settle();

        expect(posts(fetchMock, "/api/security/totp/setup")).toEqual([{}, {}]); // re-minted over the pending secret…
        // the fake server re-mints the identical secret, so the URI is unchanged and the primitive keeps its canvas;
        // a changed URI is what redraws it (the QrCode effect keys on the value).
        expect(toCanvasMock.mock.calls.length).toBe(drawsAfterEnable);
        expect(document.querySelector("#security-qr")?.tagName).toBe("CANVAS");
        expect(text("#security-secret")).toBe(SECURITY_SECRET); // …from the (here identical) freshly minted secret
        expect(text("#security-error")).toBe(""); // …with the failed-confirm error gone
        expect(document.querySelector("#security-setup")).not.toBeNull(); // still in the panel — no trip back to Enable
    });

    it("a failed confirm keeps the server's line and hints at the stale QR, pointing at Generate new QR", async () => {
        await openSecurity(securityStatus(false));
        fireEvent.click(document.querySelector("#security-enable")!);
        await settle();
        expect(document.querySelector("#security-stale-hint")).toBeNull(); // nothing failed yet → no hint

        fireEvent.change(document.querySelector("#security-confirm-code")!, { target: { value: "000000" } });
        fireEvent.click(document.querySelector("#security-confirm")!);
        await settle();

        expect(text("#security-error")).toContain("that code did not match"); // the server's verbatim line stays…
        const hint = document.querySelector("#security-stale-hint");
        expect(hint).toBeInstanceOf(HTMLParagraphElement); // …and the hint is ADDED below the QR, in the warn tone
        expect(hint!.className).toContain("warn");
        const copy = hint!.textContent!.toLowerCase();
        expect(copy).toContain("older qr");
        expect(copy).toContain("re-paired");
        expect(copy).toContain("generate new qr"); // it names the in-panel action…
        expect(document.querySelector("#security-setup-regenerate")).not.toBeNull(); // …which is really there

        fireEvent.click(document.querySelector("#security-setup-regenerate")!);
        await settle();
        expect(document.querySelector("#security-stale-hint")).toBeNull(); // a fresh QR retires the hint
    });

    it("a failed status GET is no dead end: the error carries a Retry that lands the real page", async () => {
        // fakeServer answers /api/security/* from its live mirror before table rows (numeric overrides included) are
        // consulted, so the failing first GET is staged by wrapping the stub fetch with a latched 500 on this one path.
        const { fetchMock } = await renderAuthed(securityStatus(false));
        let failStatus = true;
        const failing = vi.fn(async (path: string | URL, init?: RequestInit) =>
            String(path) === "/api/security/status" && failStatus
                ? { status: 500, ok: false, statusText: "Error", json: async () => ({ error: "status unavailable" }) }
                : fetchMock(path, init),
        );
        vi.stubGlobal("fetch", failing);

        const tab = [...document.querySelectorAll<HTMLButtonElement>(".tab-bar .tab")].find((b) => b.textContent === "Access");
        if (!tab) throw new Error("the Access tab is missing from the tab bar");
        fireEvent.click(tab);
        await settle();

        expect(text("#security-status-error")).toContain("status unavailable"); // {error} verbatim…
        const retry = document.querySelector("#security-retry");
        expect(retry).toBeInstanceOf(HTMLButtonElement); // …with a way out

        failStatus = false; // the outage ends — the retry must land like a fresh mount
        fireEvent.click(retry!);
        await settle();

        expect(failing.mock.calls.filter(([u]) => String(u) === "/api/security/status").length).toBe(2); // GET ran again
        expect(text("#security-status")).toBe("Two-factor authentication: disabled"); // the real page, from the retry
        expect(document.querySelector("#security-enable")).not.toBeNull();
        expect(document.querySelector("#security-retry")).toBeNull(); // the error branch is gone
    });
});

// #460: the secret copy used to call navigator.clipboard.writeText raw — on a plain-http page (the mesh address, a LAN
// bind) that API does not exist and the click threw a TypeError with nothing copied and nothing shown; where the API
// existed but refused, the rejected promise was dropped by `void`. The kit copyText runs the execCommand fallback and
// never rejects; the page toasts either outcome and selects the secret when every copy path fails.
describe("secret copy rides the kit clipboard path and toasts the truth (#460)", () => {
    async function openSetup() {
        await openSecurity(securityStatus(false));
        fireEvent.click(document.querySelector("#security-enable")!);
        await settle(); // POST /api/security/totp/setup lands → the setup panel with the secret is on screen
        expect(document.querySelector("#security-copy")).not.toBeNull();
    }

    it("copy on a plain-http page uses the execCommand fallback and toasts \"secret copied\"", async () => {
        expect((navigator as Navigator & { clipboard?: unknown }).clipboard).toBeUndefined(); // jsdom default = plain-http context
        let copiedText = "";
        document.execCommand = vi.fn(() => {
            copiedText = document.querySelector("textarea")?.value ?? ""; // the fallback's off-screen textarea, selected at copy time
            return true;
        });
        await openSetup();
        fireEvent.click(document.querySelector("#security-copy")!);
        expect(document.execCommand).toHaveBeenCalledWith("copy");
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("secret copied"));
        expect(copiedText).toBe(SECURITY_SECRET); // the manual-entry secret really reached the clipboard
        expect(document.querySelector(".toast.err")).toBeNull(); // and success is not reported as a failure
    });

    it("with the clipboard API present and resolving the copy succeeds the same way (unchanged)", async () => {
        const writeText = vi.fn(async () => undefined);
        vi.stubGlobal("navigator", { ...navigator, clipboard: { writeText } });
        await openSetup();
        fireEvent.click(document.querySelector("#security-copy")!);
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("secret copied"));
        expect(writeText).toHaveBeenCalledWith(SECURITY_SECRET);
        expect(document.querySelector(".toast.err")).toBeNull();
    });

    it("when execCommand fails the error toast names the selected secret and the selection covers #security-secret", async () => {
        document.execCommand = vi.fn(() => false); // every copy path fails: no clipboard API, fallback refused
        await openSetup();
        fireEvent.click(document.querySelector("#security-copy")!);
        await waitFor(() => expect(document.querySelector(".toast.err")?.textContent).toContain("cannot copy to clipboard — the secret is selected, copy it manually"));
        const selection = document.getSelection();
        expect(selection?.toString()).toBe(SECURITY_SECRET); // the fallback selects the secret itself, not some other text
        expect(selection?.anchorNode && document.querySelector("#security-secret")?.contains(selection.anchorNode)).toBe(true);
    });

    it("a rejected clipboard API with a refused fallback reports the same honest failure, with no unhandled rejection", async () => {
        const writeText = vi.fn(async () => {
            throw new Error("denied"); // permission refused / unfocused document
        });
        vi.stubGlobal("navigator", { ...navigator, clipboard: { writeText } });
        document.execCommand = vi.fn(() => false);
        await openSetup();
        fireEvent.click(document.querySelector("#security-copy")!);
        await waitFor(() => expect(document.querySelector(".toast.err")?.textContent).toContain("cannot copy to clipboard — the secret is selected, copy it manually"));
        expect(document.querySelector("#toasts")?.textContent).not.toContain("secret copied");
        expect(document.getSelection()?.toString()).toBe(SECURITY_SECRET);
    });
});
