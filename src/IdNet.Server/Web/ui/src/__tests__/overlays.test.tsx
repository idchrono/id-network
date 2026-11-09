// Plan #66 P5 (task 16) — the server hosts now sit on the kit overlay primitives, and this file guards exactly that
// swap through the real entry points: the add-device modal mounted by App where ModalHost sat carries the kit a11y
// set (role/aria-modal, first-input focus, Tab/Shift+Tab wrap, Escape + backdrop close, focus restore to the opener);
// the store's toast() is the kit stack (identical info folds ×N, info clears at 4.2 s, errors stay until × is
// clicked); destructive deletes ask through the kit Confirm dialog — a native confirm() is stubbed to prove it is
// never called, cancel means no DELETE, ok issues it and toasts.
import { act, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { FakeEventSource, renderAuthed, settle } from "./fakeServer";
import type { ClientRow } from "../types";

const DEVICE = "device name — DNS label: a-z, 0-9, '-' (e.g. alice-phone)";

afterEach(() => {
    vi.useRealTimers(); // the toast-timing tests switch to fake timers
    vi.restoreAllMocks();
    cleanup();
    vi.unstubAllGlobals();
});

const openTab = async (name: string): Promise<void> => {
    const btn = [...document.querySelectorAll<HTMLElement>(".tab-bar .tab")].find((b) => b.textContent === name);
    if (!btn) throw new Error(`the ${name} tab is missing from the tab bar`);
    fireEvent.click(btn);
    await settle();
};

// The focusables the kit Modal sees, in DOM order (its FOCUSABLE set, scoped to the open card — to walk Tab).
const cardFocusables = (): HTMLElement[] =>
    [...document.querySelectorAll<HTMLElement>('#modal-card a[href], #modal-card button:not([disabled]), #modal-card input:not([disabled]):not([type="hidden"]), #modal-card select:not([disabled]), #modal-card textarea:not([disabled])')];

describe("add-device modal on the kit Modal (AC1 in jsdom; dev:demo walkthrough in .tmp/smoke16)", () => {
    // Plan #103: at zero devices (fakeServer's default table) the Devices tab offers exactly one "+ add device"
    // CTA — ClientsTable's empty-state button, the head button is hidden — so the tests find their opener there.
    const deviceCta = (): HTMLButtonElement => {
        const b = [...document.querySelectorAll<HTMLButtonElement>("button")].find((x) => x.textContent === "+ add device");
        if (!b) throw new Error("the tab offers no + add device CTA");
        return b;
    };

    it("role/aria set, focus lands on the device-name input, Tab/Shift+Tab wrap inside the card, Escape closes and returns focus", async () => {
        await renderAuthed();
        await openTab("Overview");
        const opener = deviceCta(); // plan #103: at zero devices the empty state holds the tab's one CTA
        opener.focus();
        fireEvent.click(opener);

        const card = document.querySelector<HTMLElement>("#modal-card")!;
        expect(card.getAttribute("role")).toBe("dialog");
        expect(card.getAttribute("aria-modal")).toBe("true");
        const labelId = card.getAttribute("aria-labelledby")!;
        expect(document.getElementById(labelId)?.textContent).toBe("add device"); // labelled by its own h2
        await waitFor(() => expect(document.activeElement?.getAttribute("placeholder")).toBe(DEVICE)); // the card's first focusable

        const els = cardFocusables();
        expect(els.length).toBeGreaterThanOrEqual(3); // input + OK + cancel
        els[els.length - 1].focus();
        fireEvent.keyDown(document, { key: "Tab" }); // from the last control Tab wraps to the first
        expect(document.activeElement).toBe(els[0]);
        fireEvent.keyDown(document, { key: "Tab", shiftKey: true }); // and Shift+Tab wraps back
        expect(document.activeElement).toBe(els[els.length - 1]);

        fireEvent.keyDown(document, { key: "Escape" });
        await waitFor(() => expect(document.querySelector("#modal")).toBeNull());
        expect(document.activeElement).toBe(opener); // focus returns to the opener
    });

    it("a click on the backdrop itself closes (a click on the card does not) and focus returns to the button", async () => {
        await renderAuthed();
        await openTab("Overview");
        const opener = deviceCta(); // plan #103: the zero-device empty state's CTA (see above)
        opener.focus();
        fireEvent.click(opener);
        fireEvent.click(document.querySelector<HTMLElement>("#modal-card")!.querySelector("p")!); // inside the card — stays open
        expect(document.querySelector("#modal")).not.toBeNull();
        fireEvent.click(document.querySelector<HTMLElement>("#modal")!); // the backdrop
        await waitFor(() => expect(document.querySelector("#modal")).toBeNull());
        expect(document.activeElement).toBe(opener);
    });
});

describe("store toasts delegate to the kit useToasts (AC2 in jsdom; dev:demo proof in .tmp/smoke16)", () => {
    const fire = (payload: unknown): void => {
        act(() => FakeEventSource.last!.fire("presence", payload));
    };

    it("an identical info message folds into ×N instead of stacking, and the toast clears at the 4.2 s info timeout", async () => {
        await renderAuthed();
        vi.useFakeTimers(); // armed by fire() below — only fake timers can restart/verify the kit countdown
        const joined = { joined: true, name: "alice", nodeIdHex: "aa" };
        fire(joined);
        fire(joined);

        const stack = document.querySelector("#toasts")!;
        expect(stack.getAttribute("aria-live")).toBe("polite");
        expect(stack.querySelectorAll(".toast")).toHaveLength(1); // folded, not duplicated
        expect(stack.textContent).toContain("joined: alice");
        expect(stack.querySelector(".toast-count")?.textContent).toBe("×2");

        await act(async () => void (await vi.advanceTimersByTimeAsync(4100)));
        expect(document.querySelectorAll(".toast")).toHaveLength(1); // still up before the 4.2 s mark
        await act(async () => void (await vi.advanceTimersByTimeAsync(200)));
        expect(document.querySelectorAll(".toast")).toHaveLength(0); // the repeat restarted, then info hid at TOAST_MS
    });

    it("an error toast is sticky past 4.2 s with its × and dismisses on click", async () => {
        await renderAuthed();
        vi.useFakeTimers(); // the presence toast timers are armed with fire() — fake from here on, like the fold test
        // The failing-request path for real: SSE presence refetches clients (events are cache invalidation),
        // that GET answers 500 → the store surfaces it through toast(msg, true), like every failed request.
        vi.stubGlobal("fetch", vi.fn(async (p: string | URL) => {
            if (String(p).startsWith("/api/clients")) throw new Error("HTTP 500");
            return { status: 200, ok: true, statusText: "OK", json: async () => ({}) };
        }));
        fire({ joined: true, name: "bob", nodeIdHex: "bb" });
        await act(async () => void (await vi.advanceTimersByTimeAsync(10))); // let the rejected refetch's toast land

        const err = document.querySelector(".toast.err") as HTMLElement;
        expect(err).not.toBeNull();
        expect(err.textContent).toContain("load clients: HTTP 500");

        // past the 4.2 s info timeout (the info toast of the same presence event is gone), stopping before the
        // dashboard's 5 s poll tick; the error toast survives the whole window — sticky until dismissed
        await act(async () => void (await vi.advanceTimersByTimeAsync(4300)));
        expect(document.querySelector(".toast.err")).toBe(err);
        expect(document.querySelectorAll(".toast")).toHaveLength(1);
        const close = err.querySelector<HTMLButtonElement>(".toast-close")!;
        expect(close.getAttribute("aria-label")).toBe("dismiss");
        vi.useRealTimers(); // waitFor polls with timers — real ones again for the dismiss check
        fireEvent.click(close);
        await waitFor(() => expect(document.querySelector(".toast.err")).toBeNull());
    });
});

describe("destructive flows ask through the kit Confirm — never window.confirm", () => {
    const BACKUPS = {
        config: { enabled: false, intervalHours: 24, keep: 5, directory: "" },
        running: false,
        backups: [{ fileName: "idnet-backup-2026.zip", createdAtUtc: "2026-01-15T12:00:00.000Z", sizeBytes: 51_234, sha256: "ab".repeat(32) }],
    };
    const deletes = (fetchMock: { mock: { calls: unknown[][] } }): string[] =>
        fetchMock.mock.calls.filter((c) => (c[1] as RequestInit | undefined)?.method === "DELETE").map(([u]) => String(u));

    it("backup delete: dialog shows the warning, cancel means no DELETE, ok issues DELETE and toasts; native confirm never runs", async () => {
        const confirmSpy = vi.fn(() => true);
        vi.stubGlobal("confirm", confirmSpy); // a stray native confirm() would delete unasked — it must never be called
        const { fetchMock } = await renderAuthed({ "/api/backups": BACKUPS });
        await openTab("Maintenance");

        fireEvent.click(document.querySelector<HTMLButtonElement>(".row-actions button.danger")!);
        const message = document.querySelector("#confirm-message")!;
        expect(message.textContent).toContain("delete idnet-backup-2026.zip? this cannot be undone.");
        expect(document.querySelector("#confirm-ok")).not.toBeNull(); // the kit dialog, not the native one
        expect(deletes(fetchMock)).toEqual([]);

        fireEvent.click(document.querySelector("#confirm-cancel")!);
        await settle();
        expect(document.querySelector("#confirm-message")).toBeNull();
        expect(deletes(fetchMock)).toEqual([]); // cancel answered the promise with false — no request

        fireEvent.click(document.querySelector<HTMLButtonElement>(".row-actions button.danger")!);
        fireEvent.click(document.querySelector("#confirm-ok")!);
        await waitFor(() => expect(deletes(fetchMock)).toEqual(["/api/backups/idnet-backup-2026.zip"]));
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("backup deleted"));
        expect(confirmSpy).not.toHaveBeenCalled();
    });

    it("revoke: the former ActionCard opens the kit Confirm (danger), cancel never issues DELETE", async () => {
        const phone: ClientRow = { clientId: "c001", name: "phone", overlayIp: "10.77.0.2", online: false };
        const { fetchMock } = await renderAuthed({ "/api/clients": { clients: [phone] } });
        await openTab("Overview");

        fireEvent.click(document.querySelector<HTMLButtonElement>(".row-actions button.danger")!);
        expect(document.querySelector("#confirm-message")!.textContent).toContain("stops working immediately");
        expect(document.querySelector<HTMLElement>("#confirm-ok")!.className).toContain("danger"); // destructive → red confirm
        fireEvent.keyDown(document, { key: "Escape" }); // Escape answers false, like cancel
        await settle();
        expect(document.querySelector("#confirm-message")).toBeNull();
        expect(deletes(fetchMock)).toEqual([]);
    });
});
