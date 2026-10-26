// The environment + live-event-transport seam (plan android-web-ui-parity task 08).
//
// The Android shell injects `window.__IDNET_NATIVE__ = true` at document start; everywhere else (desktop Kestrel,
// vitest) the flag is absent and behavior is EXACTLY as it always was: plain EventSource with its native reconnect.
// On the phone Chromium buffers an intercepted response body until close, so SSE cannot stream through the WebView's
// request interception — events ride a JS bridge instead (task-04 device verdict): open/close are tiny GETs onto
// /__idnet/es-open|es-close that the shell intercepts, frames arrive pushed via window.__idnetEsDeliver(id, name, data),
// and the "__open"/"__closed" pseudo-frames map to open/error exactly like a socket opening and a server-side EOF —
// including the 3 s auto-reconnect after a close (Chromium's own SSE retry cadence). Everything above this module
// keeps speaking one EventSource-shaped interface chosen by the environment.

/** True inside the native (Android WebView) shell — set once per page load by the injected document-start script. */
export function isNativeMode(): boolean {
  return typeof window !== "undefined" && (window as unknown as { __IDNET_NATIVE__?: boolean }).__IDNET_NATIVE__ === true;
}

/** The slice of EventSource the app uses; both transports implement it. */
export interface EventStream {
  addEventListener(type: string, listener: (e: MessageEvent) => void): void;
  close(): void;
  onopen?: (() => void) | null; // real EventSource handler properties — kept settable so every consumer pattern works on either transport
  onerror?: (() => void) | null;
}

/** Opens the live-event stream over the transport THIS environment has: the JS bridge in the native shell,
 *  the real EventSource everywhere else. */
export function openEventStream(url: string): EventStream {
  if (isNativeMode()) return new BridgeEventStream(url);
  // The DOM EventSource is structurally an EventStream except its onopen/onerror slots type their Event parameter as
  // required while every consumer here assigns zero-arg callbacks — widened once at this boundary instead of noisy casts per call site.
  return new EventSource(url) as unknown as EventStream;
}

const OPEN_PATH = "/__idnet/es-open";
const CLOSE_PATH = "/__idnet/es-close?id="; // + id (relative like every other SPA fetch)
const RECONNECT_MS = 3000; // mirrors Chromium's SSE auto-reconnect delay (task-04 contract)

type Listener = (e: MessageEvent) => void;

let seq = 0;
const streams = new Map<number, BridgeEventStream>();
let deliverInstalled = false;

// The native side evaluates window.__idnetEsDeliver(id, name, data) per frame on the page — installed lazily so a
// desktop tab never grows the global. Registered once; frames route to their stream by id.
function installDeliverHook() {
  if (deliverInstalled || typeof window === "undefined") return;
  deliverInstalled = true;
  (window as unknown as Record<string, unknown>).__idnetEsDeliver = (id: number, name: string, data: string) => {
    const s = streams.get(id);
    if (!s) return;
    if (name === "__open") {
      s.fire("open", "");
      return;
    }
    if (name === "__closed") {
      streams.delete(id); // this id is done; a reconnect gets a fresh one
      s.fire("error", ""); // server-side EOF == an EventSource error; App flips its conn indicator on it
      if (!s.userClosed) setTimeout(() => void (s.userClosed || s.start()), RECONNECT_MS);
      return;
    }
    s.fire(name, data);
  };
}

class BridgeEventStream implements EventStream {
  userClosed = false;
  private id = 0;
  private listeners = new Map<string, Set<Listener>>();
  private _onopen: (() => void) | null = null;
  private _onerror: (() => void) | null = null;

  constructor(public url: string) {
    installDeliverHook();
    this.start();
  }

  addEventListener(type: string, listener: Listener) {
    let set = this.listeners.get(type);
    if (!set) this.listeners.set(type, (set = new Set()));
    set.add(listener);
  }

  // EventSource-style handler properties (App assigns onopen/onerror just like it always did).
  get onopen() {
    return this._onopen;
  }
  set onopen(fn: (() => void) | null) {
    this._onopen = fn;
  }
  get onerror() {
    return this._onerror;
  }
  set onerror(fn: (() => void) | null) {
    this._onerror = fn;
  }

  close() {
    this.userClosed = true;
    if (this.id && streams.delete(this.id)) void fetch(CLOSE_PATH + this.id).catch(() => {});
  }

  start() {
    const id = ++seq;
    this.id = id;
    streams.set(id, this);
    void fetch(`${OPEN_PATH}?id=${id}&url=${encodeURIComponent(this.url)}`).catch(() => {}); // native notices the gone page via es-close / a failed open
  }

  fire(type: string, data: string) {
    for (const l of this.listeners.get(type) || []) l({ data } as MessageEvent);
    if (type === "open") this._onopen?.();
    if (type === "error") this._onerror?.();
  }
}
