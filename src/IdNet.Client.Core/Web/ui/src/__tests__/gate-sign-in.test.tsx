// Spec #321 item 20: the client's sign-in against a host that rejects the token. A 401 on the sign-in probe shows the
// gate's own wording ("token rejected — enter a valid token"), never the wrapper's raw "unauthorized", and a candidate
// token reaches localStorage only once the host accepted it — a bad ?token= link must not erase the token stored earlier.
import { cleanup, fireEvent, render, waitFor } from "@testing-library/react";
import { createElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import App from "../App";
import { TOKEN_KEY } from "../store";
import { settle, stubServer } from "./fakeServer";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  history.replaceState(null, "", "/");
  localStorage.clear();
});

const unauthorized = { status: 401, ok: false, statusText: "Unauthorized", json: async () => ({ error: "unauthorized" }) };

/** The fake host accepts only `good`: any other bearer gets 401 on every route, like the client's token middleware. */
function hostAccepting(good: string) {
  const fetchMock = stubServer();
  const real = fetchMock.getMockImplementation()!;
  fetchMock.mockImplementation(async (path: string, init?: RequestInit) => {
    const auth = (init?.headers as Record<string, string> | undefined)?.Authorization;
    return auth === "Bearer " + good ? real(path, init) : unauthorized;
  });
  return fetchMock;
}

describe("client sign-in against a rejected token", () => {
  it("a rejected token shows the gate's wording and stores nothing; an accepted one is stored", async () => {
    hostAccepting("good");
    localStorage.removeItem(TOKEN_KEY); // a first visit: nothing stored, the gate shows
    const view = render(createElement(App));
    const root = view.container;
    expect(root.querySelector("#gate")).not.toBeNull();

    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "bad" } });
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token"));
    expect(localStorage.getItem(TOKEN_KEY)).toBeNull(); // the rejected candidate never reached storage

    fireEvent.change(root.querySelector("#token-input")!, { target: { value: "good" } });
    fireEvent.submit(root.querySelector("#gate-form")!);
    await waitFor(() => expect(root.querySelector("#app")).not.toBeNull());
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good"); // stored once the host accepted it
  });

  it("a bad ?token= link leaves the stored token in place", async () => {
    hostAccepting("good");
    localStorage.setItem(TOKEN_KEY, "good");
    history.replaceState(null, "", "/?token=bad"); // the link's token wins over the stored one at boot
    const view = render(createElement(App));
    const root = view.container;
    await waitFor(() => expect(root.querySelector("#gate-error")?.textContent).toBe("token rejected — enter a valid token"));
    await settle();
    expect(localStorage.getItem(TOKEN_KEY)).toBe("good");
    expect(location.search).toBe(""); // the single-use query param is still dropped from the URL bar
  });
});
