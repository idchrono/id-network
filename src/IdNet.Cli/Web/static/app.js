"use strict";

// idnet web control — vanilla JS, no build step (plan T5). Talks to the REST/SSE surface
// pinned in knowledge-base/web-api-contract.md. All DOM writes go through textContent,
// so untrusted device names can never inject markup.

const state = {
  token: localStorage.getItem("idnet.token") || null,
  networks: [],
  netId: localStorage.getItem("idnet.netId") || null,
  devices: [],
  es: null,
};

const $ = (s) => document.querySelector(s);

function el(tag, cls, child) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (child != null) e.append(child); // strings become text nodes (XSS-safe), elements append as-is
  return e;
}

function p(text) { return el("p", null, text); }

function field(labelText, input) {
  const wrap = el("div", "field");
  wrap.append(el("label", null, labelText), input);
  return wrap;
}

// ---- api ---------------------------------------------------------------------------

async function api(path, opts = {}) {
  const res = await fetch(path, {
    ...opts,
    headers: {
      Authorization: "Bearer " + state.token,
      ...(opts.body ? { "Content-Type": "application/json" } : {}),
    },
  });
  if (res.status === 401) { showGate("token rejected — enter a valid admin token"); throw new Error("unauthorized"); }
  let data = null;
  if (res.status !== 204) { try { data = await res.json(); } catch { data = null; } }
  if (!res.ok) throw new Error(data && data.error ? data.error : "HTTP " + res.status);
  return data;
}

// ---- views ---------------------------------------------------------------------------

function showGate(error) {
  state.token = null;
  localStorage.removeItem("idnet.token");
  closeSse();
  $("#app").classList.add("hidden");
  $("#gate").classList.remove("hidden");
  $("#gate-error").textContent = error || "";
  setTimeout(() => $("#token-input").focus(), 0);
}

function showApp() {
  $("#gate").classList.add("hidden");
  $("#app").classList.remove("hidden");
  loadAll();
}

async function loadAll() {
  try {
    state.networks = (await api("/api/networks")).networks;
    if (!state.netId || !state.networks.some((n) => n.networkId === state.netId)) {
      const def = state.networks.find((n) => n.networkId === "default");
      state.netId = (def || state.networks[0] || {}).networkId || null;
      localStorage.setItem("idnet.netId", state.netId || "");
    }
    renderNetworks();
    if (state.netId) await loadDevices(state.netId);
    connectSse();
  } catch (e) {
    if (String(e.message).includes("unauthorized")) return; // showGate already ran
    showGate(e.message);
  }
}

async function loadDevices(netId) {
  try {
    const data = await api(`/api/networks/${encodeURIComponent(netId)}/devices`);
    if (state.netId === netId) { state.devices = data.devices; renderDevices(); }
  } catch (e) {
    if (!String(e.message).includes("unauthorized")) toast("load devices: " + e.message, true);
  }
}

function renderNetworks() {
  const ul = $("#networks");
  ul.replaceChildren();
  for (const n of state.networks) {
    const li = el("li", n.networkId === state.netId ? "sel" : null, n.name);
    li.append(el("span", "dim sub", n.networkId + " · " + n.subnet));
    li.onclick = () => {
      state.netId = n.networkId;
      localStorage.setItem("idnet.netId", n.networkId);
      renderNetworks();
      loadDevices(n.networkId);
    };
    ul.append(li);
  }
  renderNetHead();
}

function renderNetHead() {
  const net = state.networks.find((n) => n.networkId === state.netId);
  $("#net-title").textContent = net ? net.name : "";
  $("#net-subnet").textContent = net ? net.networkId + " · " + net.subnet : "";
}

function relTime(iso) {
  if (!iso) return "—";
  const s = Math.max(0, (Date.now() - Date.parse(iso)) / 1000);
  if (s < 5) return "just now";
  if (s < 60) return Math.floor(s) + "s ago";
  if (s < 3600) return Math.floor(s / 60) + "m ago";
  if (s < 86400) return Math.floor(s / 3600) + "h ago";
  return new Date(iso).toLocaleDateString();
}

function renderDevices() {
  renderNetHead();
  const tb = $("#devices tbody");
  tb.replaceChildren();
  $("#devices-empty").classList.toggle("hidden", state.devices.length > 0);
  for (const d of state.devices) {
    const tr = document.createElement("tr");
    tr.append(
      el("td", "name", d.name || d.nodeIdHex.slice(0, 8)),
      el("td", "mono", d.overlayIp || "—"),
      (() => {
        const t = el("td");
        t.append(el("span", "dot " + (d.online ? "on" : "off"), d.online ? "● online" : "○ offline"));
        return t;
      })(),
      el("td", null, d.gateway ? el("span", "badge", "gw") : "—"),
      el("td", "mono dim", d.clientVersion || "—"),
      el("td", "mono dim", d.publicEndpoint || "—"),
      el("td", "dim", relTime(d.lastSeenUtc)),
    );
    tb.append(tr);
  }
}

// refresh relative "last seen" without refetching
setInterval(() => { if (state.devices.length) renderDevices(); }, 30_000);

// ---- SSE presence stream ------------------------------------------------------------

function setConn(ok) {
  const c = $("#conn");
  c.textContent = ok ? "● live" : "○ reconnecting";
  c.className = "conn " + (ok ? "ok" : "bad");
}

function connectSse() {
  closeSse();
  const es = new EventSource(`/api/events?token=${encodeURIComponent(state.token)}`);
  state.es = es;
  es.addEventListener("presence", (ev) => {
    let d;
    try { d = JSON.parse(ev.data); } catch { return; }
    toast(`${d.joined ? "joined" : "left"}: ${d.name || d.nodeIdHex} (${d.networkId})`);
    loadDevices(d.networkId); // contract: events are cache invalidation — refetch for truth
  });
  es.onopen = () => { setConn(true); loadDevices(state.netId); };
  es.onerror = () => setConn(false); // EventSource reconnects on its own
}

function closeSse() {
  if (state.es) { state.es.close(); state.es = null; }
  setConn(false);
}

// ---- toasts / modal ----------------------------------------------------------------

function toast(msg, isError = false) {
  const t = el("div", "toast" + (isError ? " err" : ""), msg);
  $("#toasts").append(t);
  setTimeout(() => t.remove(), 5000);
}

function modal(card) {
  $("#modal-card").replaceChildren(card);
  $("#modal").classList.remove("hidden");
  const first = card.querySelector("input:not([type=checkbox])");
  if (first) first.focus();
}

function closeModal() { $("#modal").classList.add("hidden"); }

function actionCard(title, ...bodyNodes) {
  const card = el("div", "card");
  card.append(el("h2", null, title));
  const err = el("p", "error");
  const btns = el("div", "btns");
  const ok = el("button", "primary", "OK");
  const cancel = el("button", "ghost", "cancel");
  cancel.onclick = closeModal;
  btns.append(ok, cancel, err);
  for (const n of bodyNodes) card.append(n);
  card.append(btns);
  card.run = (fn) => { ok.onclick = () => runAction(fn, err); };
  return card;
}

function runAction(fn, err) {
  err.textContent = "";
  fn()
    .then((r) => { if (r) r(); else closeModal(); })
    .catch((e) => { err.textContent = e.message; });
}

// ---- token gate ---------------------------------------------------------------------

$("#gate-form").onsubmit = (ev) => {
  ev.preventDefault();
  const t = $("#token-input").value.trim();
  if (!t) return;
  state.token = t;
  api("/api/networks")
    .then(() => { localStorage.setItem("idnet.token", t); showApp(); })
    .catch((e) => {
      state.token = null;
      $("#gate-error").textContent = String(e.message).includes("unauthorized")
        ? "token rejected — enter a valid admin token"
        : e.message;
    });
};

$("#logout").onclick = () => showGate();

$("#modal").addEventListener("click", (ev) => { if (ev.target === $("#modal")) closeModal(); });

// ---- network actions ----------------------------------------------------------------

$("#new-net").onclick = () => {
  const input = el("input");
  input.placeholder = "name (e.g. home, work-office)";
  const card = actionCard(
    "new network",
    p("Gets its own id, /24 subnet and a fresh PSK. The PSK is never shown here — devices join via an invite config."),
    field("name", input),
  );
  card.run(async () => {
    const name = input.value.trim();
    if (!name) throw new Error("name is required");
    const data = await api("/api/networks", { method: "POST", body: JSON.stringify({ name }) });
    toast(`network '${data.network.name}' created (${data.network.networkId})`);
    loadAll();
  });
  modal(card);
};

$("#rename-net").onclick = () => {
  const net = state.networks.find((n) => n.networkId === state.netId);
  if (!net) return;
  const input = el("input");
  input.value = net.name;
  const card = actionCard("rename network " + net.networkId, field("display name", input));
  card.run(async () => {
    const name = input.value.trim();
    if (!name) throw new Error("name is required");
    await api(`/api/networks/${encodeURIComponent(net.networkId)}`, { method: "PATCH", body: JSON.stringify({ name }) });
    toast("renamed");
    loadAll();
  });
  modal(card);
};

$("#del-net").onclick = () => {
  const net = state.networks.find((n) => n.networkId === state.netId);
  if (!net) return;
  const card = actionCard(
    "delete network " + net.networkId,
    p(`Forget network '${net.name}' (${net.subnet}). Live members are disconnected. This cannot be undone.`),
  );
  card.run(async () => {
    await api(`/api/networks/${encodeURIComponent(net.networkId)}`, { method: "DELETE" });
    state.netId = null;
    toast("network deleted");
    loadAll();
  });
  modal(card);
};

// ---- invite ("add device") -------------------------------------------------------------

$("#invite").onclick = () => {
  const net = state.networks.find((n) => n.networkId === state.netId);
  if (!net) return;

  const name = el("input");
  name.placeholder = "device name — DNS label: a-z, 0-9, '-' (e.g. alice-phone)";
  const host = el("input");
  host.placeholder = "server host the device dials (default: " + location.hostname + ")";
  const stealth = el("label", "check");
  const cb = el("input", "check");
  cb.type = "checkbox";
  stealth.append(cb, " stealth (anti-DPI obfuscation)");

  const card = actionCard(
    "add device to " + net.name,
    p("Generates a client config carrying this network's PSK — treat it like a password."),
    field("device name", name),
    field("server host", host),
    stealth,
  );
  card.run(async () => {
    const deviceName = name.value.trim();
    if (!/^[a-z0-9][a-z0-9-]{0,30}[a-z0-9]$/.test(deviceName) && deviceName.length < 2)
      throw new Error("device name must look like a DNS label (a-z, 0-9, '-')");
    const body = { deviceName, stealth: cb.checked };
    if (host.value.trim()) body.serverHost = host.value.trim();
    const cfg = await api(`/api/networks/${encodeURIComponent(net.networkId)}/invite`, {
      method: "POST",
      body: JSON.stringify(body),
    });
    showInvite(cfg);
  });
  modal(card);
};

function showInvite(cfg) {
  const text = JSON.stringify(cfg, null, 2);
  const pre = el("pre", "cfg", text);
  const btns = el("div", "btns");
  const download = el("button", "primary", "download .json");
  const copy = el("button", "ghost", "copy");
  const close = el("button", "ghost", "close");
  close.onclick = closeModal;
  download.onclick = () => {
    const a = document.createElement("a");
    a.href = URL.createObjectURL(new Blob([text + "\n"], { type: "application/json" }));
    a.download = "idnet-" + (cfg.name || "device") + ".json";
    a.click();
    setTimeout(() => URL.revokeObjectURL(a.href), 1000);
  };
  copy.onclick = () => navigator.clipboard.writeText(text).then(() => toast("copied to clipboard"));
  btns.append(copy, download, close);

  const card = el("div", "card");
  card.append(
    el("h2", null, "client config — " + (cfg.name || "device")),
    p("Contains the network PSK. Hand it over a private channel (scp, password manager) or scan it in the Android app."),
    pre,
    btns,
  );
  modal(card);
}

// ---- init ------------------------------------------------------------------------------

if (state.token) showApp();
else showGate();
