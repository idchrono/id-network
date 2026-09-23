"use strict";

// idnet web control — vanilla JS, no build step (plan T5). Talks to the REST/SSE surface
// pinned in knowledge-base/web-api-contract.md. All DOM writes go through textContent,
// so untrusted device names can never inject markup.

const state = {
  token: localStorage.getItem("idnet.token") || null,
  networks: [],
  netId: localStorage.getItem("idnet.netId") || null,
  clients: [],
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
    if (state.netId) { await loadClients(state.netId); }
    connectSse();
  } catch (e) {
    if (String(e.message).includes("unauthorized")) return; // showGate already ran
    showGate(e.message);
  }
}

async function loadClients(netId) {
  try {
    const data = await api(`/api/networks/${encodeURIComponent(netId)}/clients`);
    if (state.netId === netId) { state.clients = data.clients; renderClients(); }
  } catch (e) {
    if (!String(e.message).includes("unauthorized")) toast("load clients: " + e.message, true);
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
      loadClients(n.networkId);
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

function formatBytes(b) {
  if (b == null || b === 0) return "—";
  if (b < 1024) return b + " B";
  if (b < 1024 * 1024) return (b / 1024).toFixed(1) + " KB";
  if (b < 1024 * 1024 * 1024) return (b / (1024 * 1024)).toFixed(1) + " MB";
  return (b / (1024 * 1024 * 1024)).toFixed(2) + " GB";
}

function renderExitTraffic(traffic) {
  if (!traffic || Object.keys(traffic).length === 0) return el("td", "dim", "—");
  const parts = [];
  for (const [exitId, stats] of Object.entries(traffic)) {
    const shortId = exitId.length > 8 ? exitId.slice(0, 8) : exitId;
    const exitClient = state.clients.find((c) => c.nodeIdHex === exitId);
    const label = exitClient ? exitClient.name : shortId;
    parts.push(`${label}: ↑${formatBytes(stats.txBytes)} ↓${formatBytes(stats.rxBytes)}`);
  }
  return el("td", "mono dim", parts.join("; "));
}

function renderClients() {
  renderNetHead();
  const tb = $("#clients tbody");
  tb.replaceChildren();
  const visible = state.clients.filter((c) => !c.revoked);
  $("#clients-empty").classList.toggle("hidden", visible.length > 0);
  for (const c of visible) {
    const tr = document.createElement("tr");
    if (c.revoked) tr.className = "revoked";
    const status = el("td");
    status.append(
      c.revoked
        ? el("span", "badge rev", "revoked")
        : el("span", "dot " + (c.online ? "on" : "off"), c.online ? "● online" : "○ offline"),
    );
    const actions = el("td", "row-actions");
    if (!c.revoked) {
      const revoke = el("button", "ghost danger", "revoke");
      revoke.title = "revoke this device — its config stops working immediately";
      revoke.onclick = () => confirmRevoke(c);
      actions.append(revoke);
    }
    const nameTd = el("td", "name", c.name);
    if (c.online && c.gateway) {
      const gw = el("span", "badge gw", "exit");
      gw.title = "this device advertises internet exit — it is an exit node for the mesh";
      nameTd.append(gw);
    }
    tr.append(
      nameTd,
      status,
      el("td", "mono", c.overlayIp || "—"),
      el("td", "mono dim", c.clientVersion || "—"),
      el("td", "dim", relTime(c.lastSeenUtc)),
      renderExitTraffic(c.exitTraffic),
      el("td", "dim", c.createdAtUtc ? new Date(c.createdAtUtc).toLocaleDateString() : "—"),
      actions,
    );
    tb.append(tr);
  }
}

// refresh relative "last seen" without refetching
setInterval(() => { if (state.clients.length) renderClients(); }, 30_000);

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
    loadClients(d.networkId); // contract: events are cache invalidation — refetch for truth
  });
  es.addEventListener("address", () => refreshServerAddress()); // the auto-detected server ip changed — update the read-only line
  es.onopen = () => { setConn(true); loadClients(state.netId); };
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

function closeModal() { clearInterval(linkTimer); serverAddressEl = null; $("#modal").classList.add("hidden"); }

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
    p("Gets its own id, /24 subnet and a fresh PSK. The PSK is never shown here — devices are added with “+ add device”."),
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

// ---- add device / revoke (plan SPLIT T7) ------------------------------------------------
//
// The server address is NOT an input anymore (plan auto-server-address): the server stamps its own auto-detected
// WAN address (pin → http echo → observed udp source) into the config, and the modal only shows it read-only.
let serverAddressEl = null;

async function refreshServerAddress() {
  if (!serverAddressEl || !serverAddressEl.isConnected) return;
  let d;
  try { d = await api("/api/server/address"); } catch { return; } // a rejected token shows itself in the gate
  serverAddressEl.replaceChildren();
  if (d.host) {
    serverAddressEl.append(el("span", "mono", d.host + " "), el("span", "badge", "source: " + d.source));
  } else {
    serverAddressEl.append(el("span", "warn",
      "not detected — " + location.hostname + " will be used instead; pin it with --public-ip"));
  }
}

$("#add-device").onclick = () => {
  const net = state.networks.find((n) => n.networkId === state.netId);
  if (!net) return;

  const name = el("input");
  name.placeholder = "device name — DNS label: a-z, 0-9, '-' (e.g. alice-phone)";
  const card = actionCard(
    "add device to " + net.name,
    p("Generates a one-time client config carrying this device's own key and PSK — treat it like a password. It is shown only once. No DNS settings: the server is the mesh's DNS authority and delivers the endpoint at connect."),
    field("device name", name),
  );
  serverAddressEl = el("div", "dim", "…");
  card.append(field("server host (auto)", serverAddressEl));
  card.run(async () => {
    const deviceName = name.value.trim();
    if (!/^[a-z0-9][a-z0-9-]{0,30}[a-z0-9]$/.test(deviceName) && deviceName.length < 2)
      throw new Error("device name must look like a DNS label (a-z, 0-9, '-')");
    const body = { name: deviceName, stealth: true };
    const data = await api(`/api/networks/${encodeURIComponent(net.networkId)}/clients`, {
      method: "POST",
      body: JSON.stringify(body),
    });
    showLink(data);
    loadClients(net.networkId); // the new row appears behind the link dialog
    return () => {}; // keep the modal open — it now shows the one-time link (runAction closes on undefined)
  });
  modal(card);
  refreshServerAddress();
};

// The "Add device" result (plan join-links): the one-time link + its QR + a live expiry countdown.
// The config (and the device's private key) is NOT shown here anymore — the link is the credential.
let linkTimer = null;

function showLink({ client, joinLink, joinExpiresAtUtc }) {
  clearInterval(linkTimer);
  const name = (client && client.name) || "device";

  const linkText = el("pre", "cfg", joinLink); // monospace + selectable: tap to copy on mobile
  const qr = el("canvas");
  qr.width = 240; qr.height = 240; qr.className = "qr";
  const qrWrap = el("div", "qr-wrap", qr);
  const countdown = el("p", "dim");

  const card = el("div", "card");
  card.append(
    el("h2", null, "device added — " + name),
    p("One-time join link: the first import consumes it, and it expires 10 minutes after creation. Scan the QR with the phone's camera, or open the link on the device. Its private key is no longer shown in this ui."),
    linkText,
    qrWrap,
    countdown,
  );

  try {
    qrcodegen.QrCode.encodeText(joinLink, qrcodegen.QrCode.Ecc.MEDIUM).drawCanvas(4, 2, qr);
  } catch (e) {
    qrWrap.replaceChildren(p("QR unavailable: " + e.message));
  }

  const deadline = Date.parse(joinExpiresAtUtc);
  const tick = () => {
    const ms = deadline - Date.now();
    if (ms <= 0) {
      countdown.textContent = "expired — add the device again";
      countdown.className = "error";
      clearInterval(linkTimer);
      return;
    }
    const s = Math.ceil(ms / 1000);
    countdown.textContent = "expires in " + String(Math.floor(s / 60)).padStart(2, "0") + ":" + String(s % 60).padStart(2, "0");
  };
  tick();
  linkTimer = setInterval(tick, 1000);

  const btns = el("div", "btns");
  const copy = el("button", "primary", "copy link");
  const close = el("button", "ghost", "close");
  copy.onclick = () => navigator.clipboard.writeText(joinLink).then(() => toast("copied to clipboard"));
  close.onclick = closeModal;
  btns.append(copy, close);
  card.append(btns);
  modal(card);
}

function confirmRevoke(c) {
  const card = actionCard(
    "revoke " + c.name,
    p(`The device '${c.name}' (${c.overlayIp || "offline"}) stops working immediately — its live session is dropped and its key no longer opens new traffic. This cannot be undone (the name frees up for a new device).`),
  );
  card.run(async () => {
    await api(`/api/networks/${encodeURIComponent(c.networkId)}/clients/${encodeURIComponent(c.clientId)}`, { method: "DELETE" });
    toast("revoke " + c.name);
    loadClients(c.networkId);
  });
  modal(card);
}

// ---- client updates (artifact store; distributed to clients in-band) ----------------------

$("#updates").onclick = () => openUpdates();

async function openUpdates() {
  let data;
  try { data = await api("/api/updates"); }
  catch (e) { toast(e.message, true); return; }
  const list = data.updates || [];

  const table = el("table");
  table.append(el("thead", null, el("tr", null,
    el("th", null, "platform"), el("th", null, "version"), el("th", null, "file"),
    el("th", null, "size"), el("th", null, "uploaded"), el("th", null, ""))));
  const tb = el("tbody");
  for (const u of list) {
    const del = el("button", "ghost danger", "delete");
    del.onclick = () => {
      if (!confirm(`delete the ${u.platform} v${u.version} artifact? in-flight downloads of it fail.`)) return;
      api(`/api/updates/${encodeURIComponent(u.id)}`, { method: "DELETE" })
        .then(() => { toast("artifact deleted"); openUpdates(); })
        .catch((e) => toast(e.message, true));
    };
    tb.append(el("tr", null,
      el("td", null, el("span", "badge", u.platform)),
      el("td", "mono", u.version),
      el("td", "mono dim", u.fileName),
      el("td", "dim", (u.size / 1024 / 1024).toFixed(1) + " MB"),
      el("td", "dim", relTime(u.uploadedAtUtc)),
      el("td", "row-actions", del)));
  }
  table.append(tb);

  const plat = el("select");
  for (const p of ["android", "linux", "darwin", "windows"]) plat.append(el("option", null, p));
  const ver = el("input"); ver.placeholder = "build stamp, e.g. 2026.09.18.120000";
  const file = el("input"); file.type = "file";

  const err = el("p", "error");
  const upload = el("button", "primary", "upload");
  const close = el("button", "ghost", "close");
  close.onclick = closeModal;
  upload.onclick = async () => {
    err.textContent = "";
    if (!file.files[0]) { err.textContent = "pick a file (APK or single-file binary)"; return; }
    if (!ver.value.trim()) { err.textContent = "version is required — the build stamp the file carries"; return; }
    const fd = new FormData();
    fd.append("platform", plat.value);
    fd.append("version", ver.value.trim());
    fd.append("file", file.files[0], file.files[0].name);
    try {
      upload.disabled = true;
      const res = await fetch("/api/updates", { method: "POST", body: fd, headers: { Authorization: "Bearer " + state.token } });
      let body = null;
      try { body = await res.json(); } catch { /* no body */ }
      if (!res.ok) throw new Error((body && body.error) || "HTTP " + res.status);
      toast(`uploaded ${file.files[0].name} for ${plat.value} v${body.update.version}`);
      openUpdates(); // refresh the modal in place
    } catch (e) { err.textContent = e.message; upload.disabled = false; }
  };

  const card = el("div", "card");
  card.append(
    el("h2", null, "client updates"),
    p("Upload the newest client build. Connected clients are offered it at (re)registration (by platform + version) and download it over the already-authenticated control channel — no public port needed. The version must be the build's own stamp (the app shows it as “v…”; the build prints it)."),
    field("platform", plat),
    field("version", ver),
    field("file", file),
    el("div", "btns", upload, close, err),
    el("h3", null, "uploaded"),
    list.length ? table : p("nothing uploaded yet."),
  );
  modal(card);
}

// ---- DNS (server-global; plan server-controlled-dns) ----------------------------------
// The server is the mesh's single DNS authority: it answers *.idnet from the live directory and
// forwards foreign names to a DoH provider (or a plain-UDP upstream). The served endpoint — the
// gateway's overlay IP + this port — is pushed to members at registration / on every change here.

$("#dns").onclick = () => openDns();

const DNS_PRESETS = {
  cloudflare: "https://cloudflare-dns.com/dns-query",
  google: "https://dns.google/dns-query",
  adguard: "https://dns.adguard-dns.com/dns-query",
};

async function openDns() {
  let data;
  try { data = await api("/api/dns"); }
  catch (e) { toast(e.message, true); return; }

  const s = data.settings;
  const enable = el("input"); enable.type = "checkbox"; enable.className = "check"; enable.checked = s.enabled;
  const port = el("input"); port.type = "number"; port.min = "1"; port.max = "65535"; port.value = s.port;
  const useDoh = el("input"); useDoh.type = "checkbox"; useDoh.className = "check"; useDoh.checked = s.useDoh;

  const provider = el("select");
  for (const k of Object.keys(DNS_PRESETS)) provider.append(el("option", null, k));
  provider.append(el("option", null, "custom"));
  const dohUrl = el("input"); dohUrl.placeholder = "https://…/dns-query"; dohUrl.value = s.dohUrl;
  for (const [k, v] of Object.entries(DNS_PRESETS)) if (v === s.dohUrl) provider.value = k;
  if (!Object.values(DNS_PRESETS).includes(s.dohUrl)) provider.value = "custom";
  provider.onchange = () => { const v = DNS_PRESETS[provider.value]; if (v) dohUrl.value = v; };

  const plain = el("input"); plain.placeholder = "plain-udp upstream ip[:port] — fallback when DoH is off or fails (optional)";
  plain.value = s.plainUpstream || "";

  const save = el("button", "primary", "save");
  const close = el("button", "ghost", "close");
  const err = el("p", "error");
  close.onclick = closeModal;
  save.onclick = async () => {
    err.textContent = "";
    const body = {
      enabled: enable.checked,
      port: parseInt(port.value, 10),
      useDoh: useDoh.checked,
      dohUrl: dohUrl.value.trim(),
      plainUpstream: plain.value.trim(),
    };
    try {
      save.disabled = true;
      const res = await api("/api/dns", { method: "PUT", body: JSON.stringify(body) });
      toast(res.endpoint ? `dns: members now use ${res.endpoint.ip}:${res.endpoint.port}` : "dns settings saved (no endpoint served yet)");
      openDns(); // refresh in place — new status block
    } catch (e) { err.textContent = e.message; }
    save.disabled = false;
  };

  const card = el("div", "card");
  card.append(
    el("h2", null, "dns"),
    p("The server answers *.idnet from the live directory and forwards foreign names to the provider below. The endpoint (gateway overlay ip + port) is delivered to members at registration and pushed on every change. Port 53 needs root."),
    el("div", "check", (() => { const l = el("label", "inline"); l.append(enable, " serve dns"); return l; })()),
    field("listen port", port),
    el("div", "check", (() => { const l = el("label", "inline"); l.append(useDoh, " dns-over-https for foreign names"); return l; })()),
    field("provider", provider),
    field("doh endpoint", dohUrl),
    field("plain-udp upstream (optional)", plain),
    el("div", "btns", save, close, err),
  );
  card.append(renderDnsStatus(data));
  modal(card);
}

function renderDnsStatus(data) {
  const box = el("div");
  box.append(el("h2", null, "status"));
  if (data.lastError) box.append(el("p", "error", data.lastError));
  for (const w of data.warnings || []) box.append(el("p", "warn", w));
  if (data.endpoint) {
    const ep = el("p");
    ep.append("serving: ", el("span", "mono", data.endpoint.ip + ":" + data.endpoint.port));
    box.append(ep);
  } else box.append(el("p", "dim", "no endpoint served" + (data.settings.enabled ? "" : " (dns is disabled)")));
  if (data.counters) {
    const c = data.counters;
    box.append(el("p", "mono dim", `queries ${c.queries} · local ${c.answeredLocal} · forwarded ${c.forwarded} · failed ${c.failed}`));
  }
  if (data.doh) {
    const d = data.doh;
    box.append(el("p", "dim", `doh errors: ${d.errorCount}` +
      (d.lastErrorMessage ? ` — last: ${d.lastErrorMessage}` + (d.lastErrorAtUtc ? ` (${relTime(d.lastErrorAtUtc)})` : "") : "")));
  }
  return box;
}

// ---- init ------------------------------------------------------------------------------

if (state.token) showApp();
else showGate();
