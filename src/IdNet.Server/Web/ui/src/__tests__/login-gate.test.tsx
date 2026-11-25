// The #gate login paths of plan server-web-2fa-totp task 05: no code field and today's token probe when
// GET /api/auth/status says totpRequired:false; a 6-digit code input beside the token when true; a successful session
// login persists ONLY the returned session token (never the raw admin token) and reaches the app view; a wrong code
// keeps the gate open with the uniform "invalid token or code" error that mirrors the server's uniform 401.
// Plan #81 task 11 adds the honesty cases: an expired 2FA session says "session expired — sign in again" instead of
// "token rejected"; bare-token rejection keeps its old copy; a failed boot auth-status probe re-probes on the token
// probe's 401 and re-renders the gate WITH the code field instead of rejecting a valid admin token; and the subtitle
// names where the token actually lives — the IDNET_WEB_TOKEN env or the data-directory web-token file (spec #236: the
// --web-token flag is gone). Spec #321 item 15: the gate stays mounted while hidden, so logout must not hand back the token
// (and code) typed for the previous sign-in — one click on "Sign in" would otherwise sign straight back in.
import { act, cleanup, fireEvent } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ADMIN_TOKEN, expireSession, FakeEventSource, renderAtGate, SESSION_TOKEN, settle, VALID_CODE } from "./fakeServer";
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

    it("an expired session lands the gate on a session-expired line, never a token rejection", async () => {
        const { view } = await renderAtGate({ requireTotp: true });
        const root = view.container;
        type(root.querySelector("#token-input"), ADMIN_TOKEN);
        type(root.querySelector("#code-input")!, VALID_CODE);
        submit(root);
        await settle(); // logged in: the SESSION credential is stored and SSE is connected
        expect(localStorage.getItem(TOKEN_KEY)).toBe(SESSION_TOKEN);
        expect(root.querySelector("#app")?.className).not.toContain("hidden");

        expireSession(); // the sliding TTL runs out while the operator browses
        FakeEventSource.last!.fire("presence", { joined: true, name: "laptop", nodeIdHex: "ab12" }); // routine event → refetch rides the dead session

        await settle();
        expect(root.querySelector("#app")?.className).toContain("hidden"); // bounced to the gate
        const err = root.querySelector("#gate-error")?.textContent ?? "";
        expect(err).toBe("session expired — sign in again");
        expect(err).not.toContain("token rejected"); // the admin token is fine — retyping it could never help
        expect(localStorage.getItem(TOKEN_KEY)).toBeNull(); // showGate forgot the dead credential
    });

    it("bare-token mode keeps rejecting a wrong token with the old copy", async () => {
        const { view } = await renderAtGate({ requireTotp: false, overrides: { "/api/clients": 401 } });
        const root = view.container;
        expect(root.querySelector("#code-input")).toBeNull(); // no probe failure → still the token-only layout

        type(root.querySelector("#token-input"), "wrong-admin-token");
        submit(root);
        await settle(); // probe GET /api/clients answers 401

        expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid admin token");
        expect(root.querySelector("#app")?.className).toContain("hidden"); // stayed at the gate
        expect(localStorage.getItem(TOKEN_KEY)).toBeNull(); // nothing persisted
    });

    it("a failed boot auth-status probe re-probes on the token 401 and asks for the code instead of rejecting", async () => {
        const { fetchMock, view } = await renderAtGate({ requireTotp: true, failAuthStatus: 1 });
        const root = view.container;
        expect(root.querySelector("#code-input")).toBeNull(); // the 500 probe said nothing: token-only layout

        type(root.querySelector("#token-input"), ADMIN_TOKEN); // a VALID admin token, no code the gate never asked for
        submit(root);
        await settle(); // probe GET /api/clients → session-gate 401 → re-probe says totpRequired

        expect(root.querySelector("#code-input")).not.toBeNull(); // the gate re-rendered WITH the code field
        const err = root.querySelector("#gate-error")?.textContent ?? "";
        expect(err).toContain("6-digit code"); // asks for the code…
        expect(err).not.toContain("token rejected"); // …instead of rejecting a token that is fine
        expect(localStorage.getItem(TOKEN_KEY)).toBeNull(); // still nothing persisted

        type(root.querySelector("#code-input")!, VALID_CODE);
        submit(root);
        await settle(); // POST /api/auth/login {token,code} → session → app view
        expect(fetchMock.mock.calls.some(([p]) => p === "/api/auth/login")).toBe(true);
        expect(localStorage.getItem(TOKEN_KEY)).toBe(SESSION_TOKEN);
        expect(root.querySelector("#app")?.className).not.toContain("hidden");
    });

    it("the gate subtitle names where the admin token actually lives and never claims it is printed", async () => {
        const { view } = await renderAtGate({ requireTotp: false });
        const sub = view.container.querySelector("#gate-form p")?.textContent ?? ""; // the subtitle line
        expect(sub).toContain("IDNET_WEB_TOKEN"); // spec #236: --web-token is gone — env or the file
        expect(sub).toContain("web-token"); // the data-directory file a generated token is persisted to (task 01)
        expect(sub.toLowerCase()).not.toContain("printed"); // the generated token is NEVER printed
    });

    it("logout reveals an empty gate: the token typed for the previous sign-in is not left in the field", async () => {
        const { view } = await renderAtGate({ requireTotp: false });
        const root = view.container;
        type(root.querySelector("#token-input"), "t");
        submit(root);
        await settle();
        expect(root.querySelector("#app")?.className).not.toContain("hidden"); // signed in

        act(() => (root.querySelector("#logout") as HTMLButtonElement).click());
        expect(root.querySelector("#gate")?.className).not.toContain("hidden"); // back at the gate…
        expect((root.querySelector("#token-input") as HTMLInputElement).value).toBe(""); // …with nothing to re-submit
    });

    it("logout from a 2FA session also clears the 6-digit code field", async () => {
        const { view } = await renderAtGate({ requireTotp: true });
        const root = view.container;
        type(root.querySelector("#token-input"), ADMIN_TOKEN);
        type(root.querySelector("#code-input"), VALID_CODE);
        submit(root);
        await settle();
        expect(root.querySelector("#app")?.className).not.toContain("hidden");

        act(() => (root.querySelector("#logout") as HTMLButtonElement).click());
        await settle(); // the auth-status re-probe on the gate flip lands
        expect((root.querySelector("#token-input") as HTMLInputElement).value).toBe("");
        expect((root.querySelector("#code-input") as HTMLInputElement).value).toBe("");
    });
});
