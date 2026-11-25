// The reconnect banner's thunk: disconnect → wait for the session to drop → connect, under one overall deadline. Kept out
// of App.tsx (which binds it to its store/api/toast) so the sequence can be tested against a mocked api and a real store.
import type { ApiFn } from "./api";
import type { ClientStore } from "./store";
import type { StateFrame } from "./types";

export const RECONNECT_TIMEOUT_MS = 20000;
const STATE_POLL_MS = 1000; // the /api/state fallback cadence while SSE is down

export interface ReconnectDeps {
  store: ClientStore;
  api: ApiFn;
  doConnect: () => Promise<void>; // the Connect button's path (toasts its own failure)
  toast: (msg: string, isErr?: boolean) => void;
  timeoutMs?: number;
}

/** true = the new connect was issued; false = it failed or timed out (already toasted). */
export async function runReconnect({ store, api, doConnect, toast, timeoutMs = RECONNECT_TIMEOUT_MS }: ReconnectDeps): Promise<boolean> {
  const { getState, dispatch: d, subscribe } = store;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timedOut = new Promise<"timeout">((resolve) => {
    timer = setTimeout(() => resolve("timeout"), timeoutMs);
  });
  let stopWaiting = () => {};

  // Resolves once st.state is no longer "connected": the store subscription sees the SSE state frame; while SSE is down
  // (connLive !== "live") a 1 s /api/state poll feeds the same store instead.
  const dropped = new Promise<"down">((resolve) => {
    if (getState().st.state !== "connected") return resolve("down");
    const poll = setInterval(() => {
      if (getState().connLive === "live") return;
      api<StateFrame>("/api/state")
        .then((st) => d({ type: "state-frame", st }))
        .catch(() => {});
    }, STATE_POLL_MS);
    const unsub = subscribe(() => {
      if (getState().st.state !== "connected") finish();
    });
    const finish = () => {
      unsub();
      clearInterval(poll);
      resolve("down");
    };
    stopWaiting = finish;
  });

  try {
    // keepLeakGuard: this disconnect is not the user's "stop" — the leak guard must STAND through the whole gap
    // (desktop firewall block / Android stub), and the connect press below re-arms it over the standing block.
    await api("/api/disconnect", { method: "POST", body: JSON.stringify({ keepLeakGuard: true }) });
    if ((await Promise.race([dropped, timedOut])) === "timeout") {
      toast("reconnect timed out — the session did not disconnect; try Disconnect / Connect by hand", true);
      return false;
    }
    if ((await Promise.race([doConnect().then(() => "ok" as const), timedOut])) === "timeout") {
      toast("reconnect timed out — the connect request did not answer", true);
      return false;
    }
    return true;
  } catch (e) {
    toast((e as Error).message, true); // the disconnect itself failed — nothing changed
    return false;
  } finally {
    stopWaiting(); // a timeout or failure leaves no subscription / poll behind
    clearTimeout(timer);
  }
}
