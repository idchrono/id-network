"use strict";

// idnet web control — vanilla JS, no build step (plan T5). Talks to the REST/SSE surface
// pinned in knowledge-base/web-api-contract.md. All DOM writes go through textContent,
// so untrusted device names can never inject markup.

const state = {
  token: localStorage.getItem("idnet.token") || null,
  networks: [],
  netId: localStorage.getItem("idnet.netId") || null,
  clients: [],
  routingDraft: null, // { defaultExit: string|null, rules: [{kind, match, exit}] } — the editor's working copy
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
    if (state.netId) { await loadClients(state.netId); loadRouting(state.netId); }
    connectSse();
  } catch (e) {
    if (String(e.message).includes("unauthorized")) return; // showGate already ran
    showGate(e.message);
  }
}

async function loadClients(netId) {
  try {
    const data = await api(`/api/networks/${encodeURIComponent(netId)}/clients`);
    if (state.netId === netId) { state.clients = data.clients; renderClients(); renderRouting(); }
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
      loadRouting(n.networkId);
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

$("#add-device").onclick = () => {
  const net = state.networks.find((n) => n.networkId === state.netId);
  if (!net) return;

  const name = el("input");
  name.placeholder = "device name — DNS label: a-z, 0-9, '-' (e.g. alice-phone)";
  const dns = el("input");
  dns.placeholder = "resolvers via the tunnel, comma-separated (optional)";
  const host = el("input");
  host.placeholder = "server host the device dials (default: " + location.hostname + ")";
  const stealth = el("label", "check");
  const cb = el("input", "check");
  cb.type = "checkbox";
  stealth.append(cb, " stealth (anti-DPI obfuscation)");

  const card = actionCard(
    "add device to " + net.name,
    p("Generates a one-time client config carrying this device's own key and PSK — treat it like a password. It is shown only once."),
    field("device name", name),
    field("dns (optional)", dns),
    field("server host", host),
    stealth,
  );
  card.run(async () => {
    const deviceName = name.value.trim();
    if (!/^[a-z0-9][a-z0-9-]{0,30}[a-z0-9]$/.test(deviceName) && deviceName.length < 2)
      throw new Error("device name must look like a DNS label (a-z, 0-9, '-')");
    const body = { name: deviceName, stealth: cb.checked };
    const resolvers = dns.value.split(",").map((s) => s.trim()).filter(Boolean);
    if (resolvers.length) body.dns = resolvers;
    if (host.value.trim()) body.serverHost = host.value.trim();
    const cfg = await api(`/api/networks/${encodeURIComponent(net.networkId)}/clients`, {
      method: "POST",
      body: JSON.stringify(body),
    });
    showConfig(cfg);
    loadClients(net.networkId); // the new row appears behind the config dialog
    return () => {}; // keep the modal open — it now shows the one-time config (runAction closes on undefined)
  });
  modal(card);
};

function showConfig(cfg) {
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
    p("Contains this device's private key and PSK. Hand it over a private channel (scp, password manager) or paste it in the Android app. It is never shown again."),
    pre,
    btns,
  );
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

// ---- exit routing editor (per network) ----------------------------------------------------

async function loadRouting(netId) {
  try {
    const data = await api(`/api/networks/${encodeURIComponent(netId)}/routing`);
    if (state.netId === netId) {
      state.routingDraft = {
        defaultExit: data.routing?.defaultExit ?? null,
        rules: (data.routing?.rules ?? []).map((r) => ({ kind: r.kind, match: r.match, exit: r.exit })),
      };
      renderRouting();
    }
  } catch (e) {
    if (!String(e.message).includes("unauthorized")) toast("load routing: " + e.message, true);
  }
}

// Devices that can be selected as an exit: online gateway clients, plus anything the current
// draft already references (so an offline exit keeps showing instead of silently dropping).
function routingExitCandidates() {
  const names = new Set();
  for (const c of state.clients) if (c.online && !c.revoked && c.gateway) names.add(c.name);
  const d = state.routingDraft;
  if (d) {
    if (d.defaultExit) names.add(d.defaultExit);
    for (const r of d.rules) if (r.exit) names.add(r.exit);
  }
  return [...names].sort();
}

function exitSelect(selected) {
  const sel = document.createElement("select");
  sel.append(el("option", null, "— first online exit node —"));
  for (const n of routingExitCandidates()) {
    const o = el("option", null, n);
    o.value = n;
    sel.append(o);
  }
  sel.value = selected || "";
  return sel;
}

function renderRouting() {
  const d = state.routingDraft;
  if (!d || !state.netId) return;
  const def = $("#routing-default");
  def.replaceChildren();
  def.append(el("option", null, "— first online exit node —"));
  for (const n of routingExitCandidates()) {
    const o = el("option", null, n);
    o.value = n;
    def.append(o);
  }
  def.value = d.defaultExit || "";

  const tb = $("#routing-rule-list");
  tb.replaceChildren();
  d.rules.forEach((r, i) => {
    const kind = document.createElement("select");
    kind.append(el("option", null, "zone"), el("option", null, "domain"));
    kind.value = r.kind === "domain" ? "domain" : "zone";
    const match = el("input");
    match.value = r.match || "";
    match.placeholder = kind.value === "zone" ? "e.g. ru (ccTLD / suffix)" : "e.g. example.com";
    match.oninput = () => { match.placeholder = kind.value === "zone" ? "e.g. ru (ccTLD / suffix)" : "e.g. example.com"; };
    const del = el("button", "ghost danger", "del");
    del.title = "remove this rule";
    del.onclick = () => { d.rules.splice(i, 1); renderRouting(); };
    const tr = document.createElement("tr");
    tr.append(el("td", null, kind), el("td", null, match), el("td", null, exitSelect(r.exit)), el("td", "row-actions", del));
    tb.append(tr);
  });

  const gateways = state.clients.filter((c) => c.online && !c.revoked && c.gateway);
  $("#routing-summary").textContent = d.defaultExit || d.rules.length
    ? `default: ${d.defaultExit || "first online exit"} · ${d.rules.length} rule(s) · ${gateways.length} exit node(s) online`
    : gateways.length
      ? "not configured — the first online exit node carries everything"
      : "no online exit nodes yet — run a device with --exit-node";
}

function readRoutingDraft() {
  const defaultExit = $("#routing-default").value || null;
  const rules = [...document.querySelectorAll("#routing-rule-list tr")].map((tr) => ({
    kind: tr.children[0]?.querySelector("select")?.value ?? "zone",
    match: (tr.children[1]?.querySelector("input")?.value ?? "").trim().toLowerCase(),
    exit: tr.children[2]?.querySelector("select")?.value || null,
  }));
  if (rules.some((r) => !r.match)) throw new Error("every rule needs a match (zone or domain suffix) — fill it in or delete the rule");
  if (rules.some((r) => !r.exit)) throw new Error("every rule needs an exit — pick a device, or delete the rule");
  return { defaultExit, rules };
}

async function saveRouting() {
  if (!state.netId) return;
  let body;
  try { body = readRoutingDraft(); }
  catch (e) { toast(e.message, true); return; }
  try {
    const data = await api(`/api/networks/${encodeURIComponent(state.netId)}/routing`, {
      method: "PUT",
      body: JSON.stringify(body),
    });
    state.routingDraft = {
      defaultExit: data.routing?.defaultExit ?? null,
      rules: (data.routing?.rules ?? []).map((r) => ({ kind: r.kind, match: r.match, exit: r.exit })),
    };
    renderRouting();
    toast("exit routing saved — connected devices re-route from the next packet");
  } catch (e) {
    toast(e.message, true);
  }
}

$("#routing-save").onclick = () => saveRouting();
$("#routing-add-rule").onclick = () => {
  const d = state.routingDraft;
  if (!d) return;
  d.rules.push({ kind: "zone", match: "", exit: d.defaultExit || (routingExitCandidates()[0] || null) });
  renderRouting();
};
$("#routing-clear").onclick = () => {
  if (!state.netId) return;
  if (!confirm("clear the exit routing policy? all traffic will use the first online exit node.")) return;
  api(`/api/networks/${encodeURIComponent(state.netId)}/routing`, {
    method: "PUT",
    body: JSON.stringify({ defaultExit: null, rules: [] }),
  })
    .then(() => {
      state.routingDraft = { defaultExit: null, rules: [] };
      renderRouting();
      toast("exit routing cleared");
    })
    .catch((e) => toast(e.message, true));
};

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

// ---- init ------------------------------------------------------------------------------

if (state.token) showApp();
else showGate();
