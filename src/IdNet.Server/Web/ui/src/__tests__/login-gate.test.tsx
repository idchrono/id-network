// The #gate login paths of plan server-web-2fa-totp task 05: no code field and today's token probe when
// GET /api/auth/status says totpRequired:false; a 6-digit code input beside the token when true; a successful session
// login persists ONLY the returned session token (never the raw admin token) and reaches the app view; a wrong code
// keeps the gate open with the uniform "invalid token or code" error that mirrors the server's uniform 401.
import { cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ADMIN_TOKEN, renderAtGate, SESSION_TOKEN, settle, VALID_CODE } from "./fakeServer";
import { TOKEN_KEY } from "../store";

afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
});

const submit = (root: HTMLElement) => fireEvent.submit(root.querySelector("#gate-form") as HTMLFormElement);
const type = (el: Element | null, value: string) => fireEvent.change(el as HTMLInputElement, { target: { value } });

describe("login gate", () => {
    it("with totpRequired false shows no code field and submits the token alone as before", async () => {
        const { fetchMock, view } = await renderAtGate({ requireTotp: false });
        const root = view.container;
        expect(root.querySelector("#app")?.className).toContain("hidden"); // boots at the gate
        expect(root.querySelector("#code-input")).toBeNull(); // today's single-field layout unchanged

        type(root.querySelector("#token-input"), "t");
        submit(root);
        await settle(); // probe GET /api/clients lands → persist + showApp

        expect(localStorage.getItem(TOKEN_KEY)).toBe("t"); // raw token persisted exactly like today
        expect(fetchMock.mock.calls.some(([p]) => p === "/api/auth/login")).toBe(false); // login route untouched
        expect(root.querySelector("#app")?.className).not.toContain("hidden");
    });

    it("with totpRequired true renders a 6-digit numeric one-time-code input beside the token", async () => {
        const { view } = await renderAtGate({ requireTotp: true });
        const code = view.container.querySelector("#code-input") as HTMLInputElement;
        expect(code).not.toBeNull();
        expect(code.getAttribute("inputmode")).toBe("numeric");
        expect(code.getAttribute("autocomplete")).toBe("one-time-code");
        expect(view.container.querySelector("#token-input")).not.toBeNull(); // still beside the token field
    });

    it("a successful TOTP login stores the session token — not the admin token — and reaches the app view", async () => {
        const { fetchMock, view } = await renderAtGate({ requireTotp: true });
        const root = view.container;
        type(root.querySelector("#token-input"), ADMIN_TOKEN);
        type(root.querySelector("#code-input"), VALID_CODE);
        submit(root);
        await settle(); // POST /api/auth/login → {session} persisted, showApp, loadClients GET sent with it

        expect(localStorage.getItem(TOKEN_KEY)).toBe(SESSION_TOKEN);
        expect(localStorage.getItem(TOKEN_KEY)).not.toBe(ADMIN_TOKEN);
        expect(root.querySelector("#app")?.className).not.toContain("hidden");
        const clientsCall = fetchMock.mock.calls.find(([p]) => p === "/api/clients");
        expect((clientsCall?.[1] as { headers?: Record<string, string> })?.headers?.Authorization).toBe("Bearer " + SESSION_TOKEN);
    });

    it("a wrong code keeps the gate open showing the uniform error, and a retry with the right code gets in", async () => {
        const { view } = await renderAtGate({ requireTotp: true });
        const root = view.container;
        type(root.querySelector("#token-input"), ADMIN_TOKEN);
        type(root.querySelector("#code-input")!, "000000");
        submit(root);
        await settle();

        expect(root.querySelector("#gate-error")?.textContent).toBe("invalid token or code"); // never says which half failed
        expect(root.querySelector("#app")?.className).toContain("hidden"); // still at the gate
        expect(localStorage.getItem(TOKEN_KEY)).toBeNull(); // nothing persisted on failure

        type(root.querySelector("#code-input")!, VALID_CODE); // same session, corrected code → in on the retry
        submit(root);
        await settle();
        expect(localStorage.getItem(TOKEN_KEY)).toBe(SESSION_TOKEN);
        expect(root.querySelector("#app")?.className).not.toContain("hidden");
    });
});
