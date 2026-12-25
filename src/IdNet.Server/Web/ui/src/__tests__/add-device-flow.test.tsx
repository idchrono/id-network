// Plan #81 task 04 — the add-device flow's honest-state guards, driven through the real cards and the real
// AdminProvider: while a POST /api/clients is in flight two rapid OK clicks mint exactly ONE device and OK reads
// "creating…" disabled (a failed POST re-enables it); closing a live DeviceAddedCard — close button, Escape or
// backdrop — asks through the kit Confirm (cancel keeps the link on screen, ok closes) while an expired countdown
// closes unwarned; and "copy link" is the kit CopyButton path — with no clipboard API (jsdom default, the
// plain-http context) the execCommand fallback carries the link and the toast tells the truth about the outcome
// both ways. Plan #82 task 02 adds the form half: the card is a <form> whose Enter submit posts exactly one
// POST /api/clients and lands the link card (mashing Enter in flight still mints one), and an EXPIRED link card
// replaces the dead "add the device again" hint with a regenerate join link button that posts the plan #81
// re-issue endpoint and swaps in a fresh live link.
import { act, cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { ConfirmProvider } from "@idnet/ui";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { AdminProvider } from "../store";
import { settle, stubServer } from "./fakeServer";
import { DeviceAddedCard } from "../components/AddDeviceFlow";
import type { AddClientResponse } from "../types";

const JOIN_LINK = "http://10.0.0.9:8787/join/Ab12Cd34Ef56Gh78Ij90Kl12Mn34Op56";
const ADDED: AddClientResponse = {
    client: { clientId: "c001", name: "phone", online: false },
    joinLink: JOIN_LINK,
    joinExpiresAtUtc: new Date(Date.now() + 600_000).toISOString(), // a live 10-minute link
};
const EXPIRED: AddClientResponse = { ...ADDED, joinExpiresAtUtc: new Date(Date.now() - 1_000).toISOString() };
// POST /api/clients/c001/join-link's answer (plan #81): the same client, a fresh token, a live TTL.
const REISSUED: AddClientResponse = { ...ADDED, joinLink: "http://10.0.0.9:8787/join/Zx9Wy8Vu7Ts6Rq5Po4Nm3Lk2Ji1Hg0Fe" };

afterEach(() => {
    vi.restoreAllMocks();
    cleanup();
    vi.unstubAllGlobals();
});

const modalButton = (label: string): HTMLButtonElement => {
    const b = [...document.querySelectorAll<HTMLButtonElement>("#modal-card button")].find((x) => x.textContent === label);
    if (!b) throw new Error(`the ${label} button is missing from the open card`);
    return b;
};
const cardTitle = (): string => document.querySelector("#modal-card h2")?.textContent ?? "";

// Boots the signed-in app on fakeServer's canned table (plus the address row the card GETs and any `extra` rows —
// e.g. the join-link re-issue answer) with POST /api/clients intercepted: every POST is recorded and held pending
// until resolveNext() lands it — exactly the race the saving flag exists for. Then it is the admin's own clicks:
// Devices tab → + add device → type a name. `fetch` is the underlying stub mock — its calls also prove the
// join-link POST went to the exact endpoint (the clients-table test's idiom).
async function openAddDeviceCard(
    extra: Record<string, unknown> = {},
): Promise<{ posts: { body: string }[]; resolveNext: (resp: unknown, status?: number) => void; fetch: ReturnType<typeof stubServer> }> {
    const base = stubServer({ "/api/server/address": { host: "10.0.0.9", source: "pin" }, ...extra });
    const posts: { body: string }[] = [];
    const waiting: ((v: unknown) => void)[] = [];
    vi.stubGlobal("fetch", vi.fn(async (p: string | URL, init?: RequestInit) => {
        if (String(p) === "/api/clients" && init?.method === "POST") {
            posts.push({ body: String(init.body) });
            return new Promise((resolve) => waiting.push(resolve as (v: unknown) => void));
        }
        return base(p, init);
    }));
    // The held POST lands as a real response — status 200 with `resp` as the AddClientResponse body by default,
    // and api() turns any non-ok status into the thrown {error} the card shows.
    const resolveNext = (resp: unknown, status = 200): void => {
        waiting.shift()?.({ status, ok: status < 400, statusText: status === 200 ? "OK" : "Error", json: async () => resp });
    };
    render(createElement(AdminProvider, null, createElement(App)));
    await settle();
    const tab = [...document.querySelectorAll<HTMLElement>(".tab-bar .tab")].find((b) => b.textContent === "Overview");
    if (!tab) throw new Error("the Overview tab is missing from the tab bar");
    fireEvent.click(tab);
    // Plan #103: with the default zero-device table the tab's one "+ add device" CTA is the empty state's;
    // the head button appears only once the network has a device.
    const cta = [...document.querySelectorAll<HTMLButtonElement>("button")].find((b) => b.textContent === "+ add device");
    if (!cta) throw new Error("the zero-device empty state offers no + add device CTA");
    fireEvent.click(cta);
    fireEvent.change(document.querySelector<HTMLInputElement>("#modal-card input")!, { target: { value: "phone" } });
    return { posts, resolveNext, fetch: base };
}

// The full happy path up to the link card: OK once, land the held POST, wait for the modal swap.
async function addDevice(resp: AddClientResponse = ADDED): Promise<void> {
    const { resolveNext } = await openAddDeviceCard();
    fireEvent.click(modalButton("OK"));
    await act(async () => resolveNext(resp));
    await waitFor(() => expect(cardTitle()).toBe("device added — phone"));
}

describe("add-device OK has a pending state (plan #81 item 3)", () => {
    it("two rapid clicks with the POST pending mint exactly one device while OK reads creating…", async () => {
        const { posts, resolveNext } = await openAddDeviceCard();
        fireEvent.click(modalButton("OK")); // first click — the request goes out and stays in flight
        expect(posts).toHaveLength(1);
        expect(JSON.parse(posts[0].body)).toEqual({ name: "phone" }); // the typed name, on the wire as before

        const busy = modalButton("creating…"); // the same OK, relabelled…
        expect(busy.disabled).toBe(true); // …and disabled while the request is in flight
        fireEvent.click(busy); // rapid second click — a disabled button never re-fires the POST
        await settle();
        expect(posts).toHaveLength(1);

        await act(async () => resolveNext(ADDED)); // and the flow still lands: the modal swaps to the link card
        await waitFor(() => expect(cardTitle()).toBe("device added — phone"));
    });

    it("a failed POST surfaces the error line and re-enables OK for a retry", async () => {
        const { posts, resolveNext } = await openAddDeviceCard();
        fireEvent.click(modalButton("OK"));
        await act(async () => resolveNext({ error: "client 'phone' already exists" }, 409));
        await waitFor(() => expect(document.querySelector("#modal-card p.error")?.textContent).toContain("already exists"));
        expect(cardTitle()).toBe("add device"); // still the add card — no swap on failure
        expect(modalButton("OK").disabled).toBe(false); // re-enabled: the admin can fix the name and try again
        fireEvent.click(modalButton("OK"));
        await settle();
        expect(posts).toHaveLength(2); // the retry after a failure is allowed through
    });
});

describe("the add-device card is a form — Enter submits (plan #82 task 02)", () => {
    it("Enter in the name field submits: one POST /api/clients, then the link card lands", async () => {
        const { posts, resolveNext } = await openAddDeviceCard();
        fireEvent.keyDown(document.querySelector<HTMLInputElement>("#modal-card input")!, { key: "Enter", code: "Enter" });
        expect(posts).toHaveLength(1); // the same path the OK click takes…
        expect(JSON.parse(posts[0].body)).toEqual({ name: "phone" }); // …with the same body: the typed name on the wire
        await act(async () => resolveNext(ADDED));
        await waitFor(() => expect(cardTitle()).toBe("device added — phone"));
    });

    it("mashing Enter while the POST is in flight still mints exactly one device", async () => {
        const { posts, resolveNext } = await openAddDeviceCard();
        const input = document.querySelector<HTMLInputElement>("#modal-card input")!;
        fireEvent.keyDown(input, { key: "Enter", code: "Enter" });
        fireEvent.keyDown(input, { key: "Enter", code: "Enter" });
        fireEvent.keyDown(input, { key: "Enter", code: "Enter" }); // the keyboard bypasses the disabled button — the saving flag is what holds
        expect(posts).toHaveLength(1);
        await act(async () => resolveNext(ADDED));
        await waitFor(() => expect(cardTitle()).toBe("device added — phone"));
    });
});

describe("closing the link card goes through the kit Confirm (plan #81 item 5)", () => {
    it("close button and Escape ask first — cancel keeps the link on screen", async () => {
        await addDevice();
        const linkShown = () => document.querySelector("#modal-card pre.cfg")?.textContent === JOIN_LINK;
        expect(linkShown()).toBe(true);

        fireEvent.click(modalButton("close")); // the footer button
        expect(document.querySelector("#confirm-message")?.textContent).toContain("Regenerate the link on the device row");
        expect(document.querySelectorAll("#modal-card")).toHaveLength(2); // the confirm opens OVER the link card
        fireEvent.click(document.querySelector<HTMLElement>("#confirm-cancel")!);
        await settle();
        expect(document.querySelector("#confirm-message")).toBeNull();
        expect(cardTitle()).toBe("device added — phone");
        expect(linkShown()).toBe(true); // cancel answered false — the link is still here

        fireEvent.keyDown(document, { key: "Escape" }); // Escape goes through the same gate, not straight to closeModal
        expect(document.querySelector("#confirm-message")).not.toBeNull();
        expect(cardTitle()).toBe("device added — phone");
        fireEvent.keyDown(document, { key: "Escape" }); // Escape AT the confirm answers cancel — the card must survive it
        await settle();
        expect(document.querySelector("#confirm-message")).toBeNull();
        expect(cardTitle()).toBe("device added — phone");
        expect(linkShown()).toBe(true);
    });

    it("a backdrop click asks too, and ok closes the card", async () => {
        await addDevice();
        fireEvent.click(document.querySelector<HTMLElement>("#modal")!); // the backdrop itself
        const message = document.querySelector("#confirm-message")!; // Escape/backdrop no longer silently burn the link
        expect(message.textContent).toContain("join link");
        expect(cardTitle()).toBe("device added — phone");
        fireEvent.click(document.querySelector<HTMLElement>("#confirm-ok")!); // the warning was heard — close for real
        await waitFor(() => expect(document.querySelector("#modal")).toBeNull());
    });

    it("an expired countdown closes unwarned — the link is already dead", async () => {
        await addDevice(EXPIRED);
        expect(document.querySelector("#modal-card p.error")?.textContent).toBe("expired — regenerate the join link for a fresh one");
        fireEvent.keyDown(document, { key: "Escape" });
        await waitFor(() => expect(document.querySelector("#modal")).toBeNull());
        expect(document.querySelector("#confirm-message")).toBeNull(); // no nag over a worthless link
    });
});

describe("copy link rides the kit clipboard path and toasts the truth (plan #81 item 5)", () => {
    it("with no clipboard API the execCommand fallback carries the link and the toast says copied", async () => {
        expect((navigator as Navigator & { clipboard?: unknown }).clipboard).toBeUndefined(); // jsdom default = plain-http context
        let copiedText = "";
        document.execCommand = vi.fn(() => {
            copiedText = document.querySelector("textarea")?.value ?? ""; // the fallback's off-screen textarea, selected at copy time
            return true;
        });
        await addDevice();
        fireEvent.click(document.querySelector<HTMLButtonElement>("#copy-link")!);
        expect(document.execCommand).toHaveBeenCalledWith("copy");
        await waitFor(() => expect(document.querySelector("#toasts")?.textContent).toContain("copied to clipboard"));
        expect(copiedText).toBe(JOIN_LINK);
        expect(document.querySelector(".toast.err")).toBeNull(); // and success is not reported as a failure
    });

    it("a copy that never reaches the clipboard reports failure instead of silence", async () => {
        document.execCommand = vi.fn(() => false);
        await addDevice();
        fireEvent.click(document.querySelector<HTMLButtonElement>("#copy-link")!);
        await waitFor(() => expect(document.querySelector(".toast.err")?.textContent).toContain("cannot copy to clipboard"));
        expect(document.querySelector("#toasts")?.textContent).not.toContain("copied to clipboard");
    });
});

describe("the expired link card offers the re-issue CTA (plan #82 task 02)", () => {
    it("the expired card trades its dead hint for regenerate join link — clicking it posts the re-issue and lands a fresh live link", async () => {
        // The stub row answers any method on the path, like the real POST /api/clients/{id}/join-link (plan #81 task 02).
        const { fetch: net, resolveNext } = await openAddDeviceCard({ "/api/clients/c001/join-link": REISSUED });
        fireEvent.click(modalButton("OK"));
        await act(async () => resolveNext(EXPIRED));
        await waitFor(() => expect(cardTitle()).toBe("device added — phone"));
        const hint = document.querySelector("#modal-card p.error")?.textContent ?? "";
        expect(hint).toContain("expired");
        expect(hint).not.toContain("add the device again"); // the dead end is gone…
        fireEvent.click(modalButton("regenerate join link")); // …replaced by the concrete action
        await settle();
        const post = net.mock.calls.find(([p, init]) => String(p) === "/api/clients/c001/join-link" && (init as RequestInit | undefined)?.method === "POST");
        expect(post).toBeDefined(); // the exact endpoint, authorized through the shared api() wrapper
        await waitFor(() => expect(document.querySelector("#modal-card pre.cfg")?.textContent).toBe(REISSUED.joinLink));
        expect(cardTitle()).toBe("device added — phone");
        expect(document.querySelector("#modal-card p.error")).toBeNull(); // the answer is a LIVE link: no error line…
        expect(document.querySelector("#modal-card p.dim")?.textContent).toContain("expires in"); // …and the countdown ticks again
        const buttons = [...document.querySelectorAll<HTMLButtonElement>("#modal-card button")].map((b) => b.textContent);
        expect(buttons).not.toContain("regenerate join link"); // a live card keeps its buttons — the CTA belongs to the dead one
    });
});

describe("the link card copy is honest (plan #84 finding 2)", () => {
    it("explains the one-time join link without narrating private-key internals", async () => {
        await addDevice();
        const copy = document.querySelector("#modal-card")?.textContent ?? "";
        expect(copy).toContain("One-time join link"); // the honest explanation of the link stays on screen…
        expect(copy.toLowerCase()).not.toContain("private key"); // …no sentence about what the ui does or does not show
    });
});

describe("a replacement card states the consequence (plan #197)", () => {
    it("the replaced variant names the dead previous config; the plain card does not", async () => {
        stubServer();
        render(createElement(AdminProvider, null, createElement(ConfirmProvider, null,
            createElement(DeviceAddedCard, { resp: ADDED, replaced: true }))));
        await settle();
        expect(cardTitle()).toBe("device added — phone");
        const replacedCopy = document.querySelector("#modal-card")?.textContent ?? "";
        expect(replacedCopy).toContain("The previous config for phone no longer works");
        expect(replacedCopy).toContain("offline until it imports this link");

        cleanup();
        render(createElement(AdminProvider, null, createElement(ConfirmProvider, null,
            createElement(DeviceAddedCard, { resp: ADDED }))));
        await settle();
        expect(document.querySelector("#modal-card")?.textContent ?? "").not.toContain("previous config");
    });

    it("an expired replacement card points at the device row and offers no regenerate", async () => {
        // #457: the re-issue endpoint refuses a joined device without the explicit replace intent, and a
        // replacement keeps its overlay IP — so the button the plan #82 test drives could only ever toast the
        // 409. The expired replacement card names the row's confirmed path instead and carries no button.
        const net = stubServer();
        render(createElement(AdminProvider, null, createElement(ConfirmProvider, null,
            createElement(DeviceAddedCard, { resp: EXPIRED, replaced: true }))));
        await settle();
        expect(cardTitle()).toBe("device added — phone");
        expect(document.querySelector("#modal-card p.error")?.textContent).toBe("expired — regenerate the join link from the device row");
        const labels = [...document.querySelectorAll<HTMLButtonElement>("#modal-card button")].map((b) => b.textContent);
        expect(labels).not.toContain("regenerate join link"); // the plan #82 test's idiom: no CTA on this card
        expect(net.mock.calls.some(([p, init]) => String(p) === "/api/clients/c001/join-link" && (init as RequestInit | undefined)?.method === "POST")).toBe(false);
        // #457: the dead link's close gate asks nothing — the countdown already says it is worthless (the
        // unmount itself is the store's expired-close path, proven by the plain card's full-app test above).
        fireEvent.keyDown(document, { key: "Escape" });
        await settle();
        expect(document.querySelector("#confirm-message")).toBeNull();
    });
});
