"use strict";

// idnet web control — vanilla JS, no build step (plan T5). Talks to the REST/SSE surface
// pinned in knowledge-base/server/web-api-contract.md. All DOM writes go through textContent,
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
  es.addEventListener("backup", (ev) => {
    let d;
    try { d = JSON.parse(ev.data); } catch { return; }
    toast(d.status === "completed"
      ? `backup created: ${d.fileName || ""}`
      : "backup failed");
    // contract: events are cache invalidation — refetch for truth while the dialog is the open modal
    if (backupsCard && backupsCard.isConnected && !$("#modal").classList.contains("hidden")) openBackups();
  });
  es.addEventListener("downloads", () => {
    // publish/delete changed the catalog server-side — refetch for truth while the card is the open modal
    if (downloadsCard && downloadsCard.isConnected && !$("#modal").classList.contains("hidden")) openDownloads();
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
    p("Generates a one-time client config carrying this device's own key and PSK — treat it like a password. It is shown only once."),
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

// ---- backups (server-global; plan container-deploy) --------------------------------------
// The server snapshots its own data directory (a FULL CREDENTIAL DUMP — every network's PSK + all
// client records) on a schedule; this dialog is the whole management surface: schedule/retention,
// create now, download, delete. Events are cache invalidation — the `backup` SSE event refetches
// while the dialog is open. Restore is a host-side operation (the deploy script), never the UI.

let backupsCard = null;

$("#backups").onclick = () => openBackups();

async function openBackups() {
  let data;
  try { data = await api("/api/backups"); }
  catch (e) { toast(e.message, true); return; }
  const c = data.config;

  const enable = el("input"); enable.type = "checkbox"; enable.className = "check"; enable.checked = c.enabled;
  const interval = el("input"); interval.type = "number"; interval.min = "1"; interval.max = "8760"; interval.value = c.intervalHours;
  const keep = el("input"); keep.type = "number"; keep.min = "1"; keep.max = "100"; keep.value = c.keep;
  const dir = el("input"); dir.placeholder = "absolute path — default: a backups/ subdir of the data dir"; dir.value = c.directory || "";

  const save = el("button", "ghost", "save settings");
  const create = el("button", "primary", data.running ? "creating…" : "create now");
  create.disabled = data.running;
  create.title = "snapshot the data dir now — every network's PSK and all client records land in the archive";
  const close = el("button", "ghost", "close");
  const err = el("p", "error");
  close.onclick = closeModal;
  save.onclick = async () => {
    err.textContent = "";
    const body = {
      enabled: enable.checked,
      intervalHours: parseInt(interval.value, 10),
      keep: parseInt(keep.value, 10),
      directory: dir.value.trim(),
    };
    try {
      save.disabled = true;
      await api("/api/backups/config", { method: "PATCH", body: JSON.stringify(body) });
      toast("backup settings saved");
      openBackups(); // refresh in place
    } catch (e) { err.textContent = e.message; }
    save.disabled = false;
  };
  create.onclick = async () => {
    err.textContent = "";
    create.disabled = true;
    create.textContent = "creating…"; // the POST blocks until the snapshot is done — stay disabled for the round trip
    try {
      const res = await api("/api/backups", { method: "POST" });
      toast(`backup created: ${res.backup.fileName}`);
      openBackups();
    } catch (e) {
      err.textContent = e.message;
      create.disabled = false;
      create.textContent = "create now";
    }
  };

  const table = el("table");
  table.append(el("thead", null, el("tr", null,
    el("th", null, "created"), el("th", null, "size"), el("th", null, "sha-256"), el("th", null, ""))));
  const tb = el("tbody");
  for (const b of data.backups) {
    const sha = el("span", "mono dim", b.sha256.slice(0, 16) + "…");
    const copySha = el("button", "ghost", "copy");
    copySha.title = "copy the full sha-256";
    copySha.onclick = () => navigator.clipboard.writeText(b.sha256).then(() => toast("sha-256 copied"));
    // A plain link (the Bearer-token query fallback the SSE stream uses) — the browser streams the
    // archive to disk without buffering it through the page.
    const dl = el("a", "ghost", "download");
    dl.href = `/api/backups/${encodeURIComponent(b.fileName)}?token=${encodeURIComponent(state.token)}`;
    dl.title = "download the archive — a full credential dump, store it safely";
    const del = el("button", "ghost danger", "delete");
    del.title = "delete the archive and its manifest entry";
    del.onclick = () => {
      if (!confirm(`delete ${b.fileName}? this cannot be undone.`)) return;
      api(`/api/backups/${encodeURIComponent(b.fileName)}`, { method: "DELETE" })
        .then(() => { toast("backup deleted"); openBackups(); })
        .catch((e) => toast(e.message, true));
    };
    tb.append(el("tr", null,
      el("td", "dim", b.createdAtUtc ? new Date(b.createdAtUtc).toLocaleString() : "—"),
      el("td", "dim", formatBytes(b.sizeBytes)),
      el("td", null, sha, " ", copySha),
      el("td", "row-actions", dl, del)));
  }
  table.append(tb);

  backupsCard = el("div", "card");
  backupsCard.append(
    el("h2", null, "backups"),
    p("The server snapshots its own data directory on a schedule — a full credential dump (every network's PSK + all client records). Archives are kept for the retention below and can be downloaded or deleted here. Restoring one is a host-side operation (the deploy script), not this ui — the server keeps writing the very files a restore overwrites."),
    el("div", "check", (() => { const l = el("label", "inline"); l.append(enable, " run scheduled backups"); return l; })()),
    field("interval (hours)", interval),
    field("keep (count)", keep),
    field("directory (optional)", dir),
    el("div", "btns", create, save, close, err),
    el("h3", null, "archives"),
    data.backups.length ? table : p("nothing yet — use “create now”."),
  );
  modal(backupsCard);
}

// ---- downloads (server-global; plan client-auto-update, write surface per plan release-upload-web-ui) ----
// The published-artifact catalog — versions newest-first with per-artifact platform/file/sha-256/size and a
// latest marker — AND the publishing surface: pick a staged release folder, upload its whitelisted artifacts
// (PUT) and finalize (POST publish, with the folder's own manifest.json for the SERVER-side cross-check);
// per-version delete rolls a release back. The `downloads` SSE event refetches an open card, so publishing
// appears without a restart. Only when the endpoint is off the card just explains how to enable it
// (--dl / IDNET_DL=1).

let downloadsCard = null;

const ARTIFACT_NAMES = ["idnet-client-linux-x64", "idnet-client-linux-arm64", "idnet-client-mac", "idnet-client-win.exe", "idnet-android.apk"]; // keep in lockstep with ReleasePublisher.ArtifactNames — anything else in the picked folder is skipped
const RELEASE_STAMP = /^\d{4}\.\d{2}\.\d{2}\.\d{6}$/; // date +%Y.%m.%d.%H%M%S — the shape the server's IsReleaseStamp demands

// The staged folder is either <picked>/release-<stamp>/… (a flat staging dir with its artifacts, manifest.json,
// .stamped) or <picked>/<stamp>/… + <picked>/manifest.json (a publish dir); detect the stamp from the picked
// folder name or the first subdir. The picked folder itself is segments[0] of every webkitRelativePath.
function detectReleaseStamp(segments) {
  const folder = segments[0];
  if (RELEASE_STAMP.test(folder)) return folder;
  const flat = /^release-(\d{4}\.\d{2}\.\d{2}\.\d{6})$/.exec(folder);
  if (flat) return flat[1];
  if (RELEASE_STAMP.test(segments[1] || "")) return segments[1];
  return null;
}

// PUT one raw artifact. XMLHttpRequest is the only browser API with upload.onprogress (fetch has none);
// the Authorization header is the same Bearer token api() sends (XHR can set it, EventSource could not).
function putArtifact(version, file, onProgress) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open("PUT", `/api/downloads/artifact/${encodeURIComponent(version)}/${encodeURIComponent(file.name)}`);
    xhr.setRequestHeader("Authorization", "Bearer " + state.token);
    xhr.upload.onprogress = (ev) => { if (ev.lengthComputable) onProgress(ev.loaded); };
    xhr.onerror = () => reject(new Error("upload failed — network"));
    xhr.onload = () => {
      let data = null;
      try { data = JSON.parse(xhr.responseText); } catch { data = null; }
      if (xhr.status === 401) { showGate("token rejected — enter a valid admin token"); reject(new Error("unauthorized")); return; }
      if (xhr.status >= 200 && xhr.status < 300) { resolve(data); return; }
      reject(new Error(data && data.error ? data.error : "HTTP " + xhr.status)); // the server's message names the offending artifact/version
    };
    xhr.send(file);
  });
}

// The upload block: folder pick → whitelist/stamp review before any request → per-file PUT progress →
// POST publish (manifest text rides along so the SERVER does the sha256/size cross-check — no WebCrypto
// here). Controls disable while a run is in flight (the backups "create now" convention); 409/400 answers
// surface verbatim in the inline error.
function uploadSection() {
  const pick = el("input"); pick.type = "file"; pick.setAttribute("webkitdirectory", "");
  const info = el("div");
  const progress = el("div");
  const publish = el("button", "primary", "upload & publish");
  publish.disabled = true;
  const err = el("p", "error");
  let picked = null; // { version, files, manifestText } — set only by a valid pick; cleared by any new pick

  pick.onchange = async () => {
    picked = null; info.replaceChildren(); progress.replaceChildren(); err.textContent = "";
    publish.disabled = true;
    const files = Array.from(pick.files || []);
    const artifacts = [];
    let manifestFile = null;
    let version = null;
    for (const f of files) {
      const segments = (f.webkitRelativePath || f.name).split("/");
      const base = segments[segments.length - 1];
      if (base === "manifest.json") { if (!manifestFile) manifestFile = f; continue; }
      if (!ARTIFACT_NAMES.includes(base)) continue; // .stamped, idnet-server, strays: silently skipped
      artifacts.push(f);
      if (!version) version = detectReleaseStamp(segments);
    }
    if (!artifacts.length) { err.textContent = "no whitelisted client artifacts in that folder — pick the release folder itself"; return; }
    if (!version) { err.textContent = "no release stamp (YYYY.MM.DD.HHMMSS) in the picked folder or subdir name"; return; }
    let manifestText = null;
    if (manifestFile) { try { manifestText = await manifestFile.text(); } catch { manifestText = null; } } // unreadable manifest: skip the cross-check like a missing one
    picked = { version, files: artifacts, manifestText };
    publish.disabled = false;
    info.replaceChildren(
      p(`release ${version} — ${artifacts.length} artifact(s)${manifestFile ? " + manifest.json (the server will cross-check it)" : ""}:`),
      ...artifacts.map((f) => el("p", "mono dim", f.name + " · " + formatBytes(f.size))),
    );
  };

  publish.onclick = async () => {
    if (!picked) return;
    err.textContent = "";
    const { version, files, manifestText } = picked;
    publish.disabled = true; pick.disabled = true; // one run in flight; the server single-flights publishes anyway
    const rows = files.map((f) => { const line = el("p", "mono", f.name + " · 0 / " + formatBytes(f.size)); progress.append(line); return line; });
    try {
      for (let i = 0; i < files.length; i++) {
        const f = files[i];
        await putArtifact(version, f, (loaded) => { rows[i].textContent = f.name + " · " + formatBytes(loaded) + " / " + formatBytes(f.size); });
        rows[i].textContent = f.name + " · staged";
      }
      const res = await api("/api/downloads/publish", { method: "POST", body: JSON.stringify({ version, manifest: manifestText || undefined }) });
      toast(`published ${res.version} — ${res.artifacts.length} artifact(s), now latest`);
    } catch (e) {
      err.textContent = e.message;
      publish.disabled = false; pick.disabled = false;
      return;
    }
    openDownloads(); // re-render: the published release appears in the table below, marked latest
  };

  const wrap = document.createElement("div");
  wrap.append(
    p("Publish a staged release folder built locally: a release-<stamp>/ folder holding the artifacts + manifest.json, or a publish dir holding a <stamp>/ subdir + root manifest.json. Only the known client artifact names are uploaded; everything else is skipped."),
    field("release folder", pick),
    info,
    progress,
    el("div", "btns", publish, err),
  );
  return wrap;
}

$("#downloads").onclick = () => openDownloads();

async function openDownloads() {
  let data;
  try { data = await api("/api/downloads"); }
  catch (e) { toast(e.message, true); return; }

  const close = el("button", "ghost", "close");
  close.onclick = closeModal;

  if (!data.enabled) {
    // endpoint off: the explanatory state — where artifacts live and how to turn it on; no publish surface until it is
    const card = el("div", "card");
    card.append(
      el("h2", null, "downloads"),
      p(`The download endpoint is off — clients cannot fetch artifacts from this server. Start it with --dl [PORT] (default 8789), or set IDNET_DL=1 (+ IDNET_DL_PORT, IDNET_DL_DIR) in the service unit; artifacts live in ${data.dir} and are published from this ui once it is on.`),
      el("div", "btns", close),
    );
    downloadsCard = card;
    modal(card);
    return;
  }

  let versions;
  if (!data.versions.length) {
    versions = p(`The download endpoint is on but ${data.dir} has no published versions yet — pick a staged release folder below to publish one.`);
  } else {
    const headTr = document.createElement("tr");
    headTr.append(el("th", null, "version"), el("th", null, "platform"), el("th", null, "file"), el("th", null, "size"), el("th", null, "sha-256"));
    const table = el("table");
    table.append(el("thead", null, headTr));
    const tb = el("tbody");
    for (const v of data.versions) {
      for (let i = 0; i < v.artifacts.length; i++) {
        const a = v.artifacts[i];
        const tr = document.createElement("tr");
        if (i === 0) {
          // one version cell spanning the release's artifacts, with the latest marker when it is the offered release
          const vt = el("td", "mono dim", v.version);
          vt.rowSpan = String(v.artifacts.length);
          if (v.latest) vt.append(el("span", "badge latest", "latest"));
          const del = el("button", "ghost danger", "delete");
          del.title = "roll this release back — drop its version dir and manifest entry";
          del.onclick = () => {
            // plan Risks: deleting the latest re-announces the next-newest version via the catalog fallback — the confirm names it
            const rollback = v.latest ? " It is the latest: after deletion the next-newest version is silently re-announced to new registrations." : "";
            if (!confirm(`delete release ${v.version}? its artifacts and manifest entry go away — this cannot be undone.${rollback}`)) return;
            api(`/api/downloads/${encodeURIComponent(v.version)}`, { method: "DELETE" })
              .then(() => { toast("deleted " + v.version); openDownloads(); })
              .catch((e) => toast(e.message, true));
          };
          vt.append(" ", del);
          tr.append(vt);
        }
        // clients verify downloads against this hash — it rides the authenticated control channel, not just this page
        const shaCell = el("td");
        const copySha = el("button", "ghost", "copy");
        copySha.title = "copy the full sha-256";
        copySha.onclick = () => navigator.clipboard.writeText(a.sha256).then(() => toast("sha-256 copied"));
        shaCell.append(el("span", "mono dim", a.sha256.slice(0, 16) + "…"), " ", copySha);
        tr.append(
          el("td", null, a.platform),
          el("td", "mono dim", a.file),
          el("td", "dim", formatBytes(a.size)),
          shaCell,
        );
        tb.append(tr);
      }
    }
    table.append(tb);
    versions = table;
  }

  downloadsCard = el("div", "card");
  downloadsCard.append(
    el("h2", null, "downloads"),
    p(`Published client artifacts from ${data.dir} — newest first. Releases are published and rolled back right here.`),
    versions,
    el("h3", null, "upload release"),
    uploadSection(),
    el("div", "btns", close),
  );
  modal(downloadsCard);
}

// ---- init ------------------------------------------------------------------------------

if (state.token) showApp();
else showGate();
