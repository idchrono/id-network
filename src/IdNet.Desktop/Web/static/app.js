// idnet client web control — vanilla JS, no build step (same conventions as the server admin UI).
// Talks to the local REST/SSE surface; the token comes from ?token= (the tray link) or localStorage.
"use strict";

const state = {
  token: new URLSearchParams(location.search).get("token") || localStorage.getItem("idnet.client.token") || null,
  profiles: [],
  activeId: null,
  st: { state: "idle", status: "idle", peers: [] },
  stStats: null,
};

const $ = (sel) => document.querySelector(sel);
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

// ---- formatting ---------------------------------------------------------------------------
function fmtBytes(n) {
  if (n == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let i = 0;
  n = Number(n);
  while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
  return n.toFixed(n >= 100 || i === 0 ? 0 : 1) + " " + units[i];
}
function fmtRate(bps) {
  if (!bps) return "0 B/s";
  return fmtBytes(bps) + "/s";
}
function fmtDur(sec) {
  if (sec == null) return "—";
  sec = Math.max(0, Math.round(sec));
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
  if (h) return h + "h " + m + "m";
  if (m) return m + "m " + s + "s";
  return s + "s";
}
const fmtTime = (iso) => (iso ? new Date(iso).toLocaleString() : "—");

// ---- api --------------------------------------------------------------------------------
function api(path, opts = {}) {
  opts.headers = Object.assign({ "Content-Type": "application/json" }, opts.headers);
  if (state.token) opts.headers.Authorization = "Bearer " + state.token;
  return fetch(path, opts).then(async (res) => {
    if (res.status === 401) { showGate("token rejected — enter a valid token"); throw new Error("unauthorized"); }
    const data = res.status === 204 ? null : await res.json().catch(() => ({}));
    if (!res.ok) throw new Error((data && data.error) || res.statusText);
    return data;
  });
}

// ---- SSE --------------------------------------------------------------------------------
let es = null;
function connectSse() {
  if (es) es.close();
  es = new EventSource("/api/events?token=" + encodeURIComponent(state.token));
  es.addEventListener("state", (e) => {
    state.st = JSON.parse(e.data);
    renderConnection(); renderUpdate(); renderPeers(); renderRouting(); renderHeader();
    api("/api/stats").then(renderStats).catch(() => {}); // transitions (connect/disconnect) re-baseline the stats card
  });
  es.addEventListener("stats", (e) => renderStats(JSON.parse(e.data))); // 1 Hz while a session is live
  es.addEventListener("presence", () => { // peers list changed — pull the fresh state
    api("/api/state").then((s) => { state.st = s; renderConnection(); renderPeers(); renderRouting(); }).catch(() => {});
  });
  es.addEventListener("log", (e) => appendLog(JSON.parse(e.data).line));
  es.onopen = () => setConn(true);
  es.onerror = () => setConn(false);
}

function setConn(ok) {
  const el = $("#conn");
  el.textContent = ok ? "live" : "reconnecting…";
  el.className = "conn " + (ok ? "ok" : "bad");
}

// ---- render -----------------------------------------------------------------------------
function renderHeader() {
  $("#ver").textContent = "v" + (state.st.appVersion || "?") + (state.st.serverVersion ? " · server v" + state.st.serverVersion : "");
}

function selectedProfile() {
  return state.profiles.find((p) => p.id === state.activeId) || state.profiles[0];
}

function renderProfiles() {
  const sel = $("#profile-select");
  const prev = state.activeId || (state.profiles[0] && state.profiles[0].id);
  sel.innerHTML = state.profiles
    .map((p) => `<option value="${p.id}"${p.id === prev ? " selected" : ""}>${esc(p.name)}</option>`)
    .join("");
  state.activeId = prev;

  $("#profiles tbody").innerHTML = state.profiles
    .map(
      (p) => `<tr${p.id === state.activeId ? ' class="active-prof"' : ""}>
        <td class="name">${esc(p.name)}</td>
        <td class="mono">${esc(p.host)}:${esc(p.tcpPort)}</td>
        <td>${p.fullTunnel ? '<span class="badge">full</span> ' : ""}${p.stealth ? '<span class="badge">stealth</span> ' : ""}${(p.dns || []).length ? '<span class="badge">dns ' + p.dns.length + "</span>" : ""}${(p.localSubnets || []).length ? '<span class="badge">lan ' + p.localSubnets.length + "</span>" : ""}${p.network ? '<span class="badge">' + esc(p.network) + "</span>" : ""}</td>
        <td>${p.nodeKeyHex ? '<span class="badge key">device key</span>' : '<span class="badge">no key</span>'}</td>
        <td class="row-actions">
          <button data-edit="${p.id}">edit</button>
          <button data-del="${p.id}" class="danger">delete</button>
        </td>
      </tr>`
    )
    .join("");
  syncMode();
}

function syncMode() {
  const p = selectedProfile();
  const mode = p && p.fullTunnel ? "full" : "split"; // proxy is a per-connect choice, never the profile default
  $(`#mode-${mode}`).checked = true;
  $("#proxy-port-label").textContent = (p && p.proxyPort) || 1080;
}

function renderConnection() {
  const s = state.st;
  const p = selectedProfile();
  const up = s.state === "connected";
  const busy = s.state === "connecting";

  const btn = $("#toggle");
  btn.textContent = up ? "Disconnect" : busy ? "Connecting…" : "Connect";
  btn.classList.toggle("active", up || busy);
  btn.disabled = busy && !up;

  if (p) {
    $("#summary").textContent =
      `${p.host}:${p.tcpPort} · udp ${p.udpPort}` +
      (s.exitNode ? " · EXIT NODE" : "") +
      (s.proxyMode ? ` · SOCKS5 :${s.proxyPort}` : "") +
      (s.fullTunnel || (p.fullTunnel && !up) ? " · full tunnel" : "") +
      (p.stealth ? " · anti-DPI" : "") +
      ((p.dns || []).length ? ` · dns ${p.dns.length}` : "") +
      (s.overlayIp ? ` · ${s.overlayIp}/${(s.subnet || "").split("/")[1] || 16}` : "");
  }

  const st = $("#status");
  st.textContent = s.status || (up ? "connected" : "idle");
  st.className = "status " + (up ? "ok" : String(s.status).startsWith("error") ? "err" : "");
}

// Self-update row: offer (download it, in-band) / progress / verified file (install = binary replace + restart).
// A verified file stays actionable after a disconnect — applying it needs no tunnel.
function renderUpdate() {
  const row = $("#update-row");
  const u = state.st.update;
  const btn = $("#update-btn");
  const txt = $("#update-text");
  if (!u || (!u.offered && !u.fileReady)) { row.classList.add("hidden"); return; }
  row.classList.remove("hidden");
  if (u.fileReady) {
    txt.textContent = `v${u.version || "?"} downloaded — install to apply (restarts the client)`;
    btn.textContent = "Install";
    btn.disabled = false;
  } else if (u.status && u.status.startsWith("downloading")) {
    txt.textContent = u.status + " (over the tunnel)";
    btn.textContent = "…";
    btn.disabled = true;
  } else if (u.status && u.status.startsWith("error")) {
    txt.textContent = u.status;
    btn.textContent = "retry";
    btn.disabled = false;
  } else if (u.offered) {
    txt.textContent = `update available: v${state.st.appVersion || "?"} → v${u.offered.version} (${Math.max(1, Math.round(u.offered.size / 1048576))} MB)`;
    btn.textContent = "Update";
    btn.disabled = false;
  } else { row.classList.add("hidden"); return; }
}

function renderPeers() {
  const peers = state.st.peers || [];
  $("#peers-empty").style.display = peers.length ? "none" : "";
  $("#peers tbody").innerHTML = peers
    .map(
      (p) => `<tr>
        <td class="name">${esc(p.name || p.nodeId?.slice(0, 8))}</td>
        <td class="mono">${esc(p.overlayIp || "—")}</td>
        <td>${p.gateway ? '<span class="badge key">exit</span>' : ""}</td>
        <td class="dim mono">${p.version ? "v" + esc(p.version) : ""}</td>
      </tr>`
    )
    .join("");
}

// Exit routing: what the server delivered for this network — the exit nodes and the policy that
// decides which of them carries which traffic (read-only; it is edited in the server's web UI).
function renderRouting() {
  const s = state.st;
  $("#routing-block").classList.toggle("hidden", s.state !== "connected");
  if (s.state !== "connected") return;
  const rp = s.routing;
  const relay = rp?.relayViaPrimary === true;
  const exits = s.exits || [];
  const visibleExits = relay ? exits.filter((x) => x.isDefault) : exits;
  $("#exits-empty").style.display = visibleExits.length ? "none" : "";
  $("#exits tbody").innerHTML = visibleExits
    .map(
      (x) => `<tr>
        <td class="name">${esc(x.name)}</td>
        <td class="mono">${esc(x.overlayIp || "—")}</td>
        <td>${x.isDefault ? '<span class="badge key">default</span>' : ""}</td>
        <td class="${x.usable ? "" : "dim"}">${x.usable ? "● usable" : x.sessionReady ? "○ syncing" : "○ unreachable"}</td>
      </tr>`
    )
    .join("");
  $("#routing-summary").textContent = rp
    ? relay
      ? `relay via primary: ${rp.defaultExit || "first online exit"} · ${rp.rules.length} rule(s) applied server-side`
      : `default exit: ${rp.defaultExit || "first online exit"} · ${rp.rules.length} rule(s) — applied from the server's web UI`
    : "no routing policy — the first online exit node carries everything (set rules in the server's web UI)";
  $("#rules").innerHTML = (rp?.rules || [])
    .map((r) => `<span class="badge rule">${esc(r.kind)} <b>${esc(r.match)}</b> → ${esc(r.exit)}</span>`)
    .join(" ");
}

// Statistics: live 6-second-average speed, the session's traffic, the on-disk lifetime totals,
// and the control-link drop history (reason + how long it was up before / down after).
function renderStats(s) {
  state.stStats = s;
  const sess = s.session;
  $("#st-rx-rate").textContent = fmtRate(s.rxBps);
  $("#st-tx-rate").textContent = fmtRate(s.txBps);
  $("#st-uptime").textContent = sess ? "up " + fmtDur(sess.uptimeSec) : "tunnel down";
  $("#st-rx-bytes").textContent = sess ? fmtBytes(sess.rxBytes) : "—";
  $("#st-tx-bytes").textContent = sess ? fmtBytes(sess.txBytes) : "—";
  $("#st-rx-pkts").textContent = sess ? sess.rxPackets.toLocaleString() : "—";
  $("#st-tx-pkts").textContent = sess ? sess.txPackets.toLocaleString() : "—";

  const c = s.cumulative;
  const d = c.drops || {};
  const loss = [d.noPeer, d.noExit, d.unroutable, d.queueOverflow, d.rxAuthFailed, d.staleSessions].reduce((a, b) => a + (b || 0), 0);
  $("#cum-line").textContent =
    `all time: ↓ ${fmtBytes(c.rxBytes)} · ↑ ${fmtBytes(c.txBytes)} · ${((c.rxPackets || 0) + (c.txPackets || 0)).toLocaleString()} pkts` +
    ` · ${c.sessions || 0} session(s) · ${c.controlDrops || 0} control drop(s) · ${loss.toLocaleString()} lost (local)` +
    (sess ? ` · wire ↓ ${fmtBytes(sess.udpRxBytes)} / ↑ ${fmtBytes(sess.udpTxBytes)}` : "");

  const drops = s.drops || [];
  $("#drops").classList.toggle("hidden", drops.length === 0);
  $("#drops-empty").style.display = drops.length ? "none" : "";
  $("#drops tbody").innerHTML = drops
    .slice(-50)
    .reverse()
    .map(
      (x) => `<tr>
        <td class="mono">${fmtTime(x.atUtc)}</td>
        <td>${esc(x.reason)}${x.detail ? ` <span class="dim">(${esc(x.detail)})</span>` : ""}</td>
        <td class="mono">${fmtDur(x.linkUptimeSec)}</td>
        <td class="mono">${x.downtimeSec != null ? fmtDur(x.downtimeSec) : "…"}</td>
        <td class="mono mono dim">#${x.reconnectAttempt}</td>
      </tr>`
    )
    .join("");
}

// ---- log --------------------------------------------------------------------------------
function appendLog(line) {
  const el = $("#log");
  el.textContent += (el.textContent ? "\n" : "") + line;
  while (el.childNodes.length && el.textContent.split("\n").length > 400) el.textContent = el.textContent.split("\n").slice(-400).join("\n");
  el.scrollTop = el.scrollHeight;
}

// ---- toasts / modal -----------------------------------------------------------------------
function toast(msg, isErr) {
  const t = document.createElement("div");
  t.className = "toast" + (isErr ? " err" : "");
  t.textContent = msg;
  $("#toasts").appendChild(t);
  setTimeout(() => t.remove(), 4200);
}

function showModal(html) {
  $("#modal-card").innerHTML = html;
  $("#modal").classList.remove("hidden");
}
function closeModal() { $("#modal").classList.add("hidden"); }
$("#modal").addEventListener("click", (e) => { if (e.target.id === "modal") closeModal(); });

// ---- actions ------------------------------------------------------------------------------
async function refreshProfiles() {
  const data = await api("/api/profiles");
  state.profiles = data.profiles || [];
  state.activeId = data.activeId;
  renderProfiles();
  renderConnection();
}

function openProfileModal(existing) {
  const p = existing || { name: "", host: "", tcpPort: 7443, udpPort: 7443, pskHex: "", fullTunnel: false, proxyPort: 1080, stealth: false, dns: [], localSubnets: ["192.168.1.0/24"] };
  showModal(`
    <h2>${existing ? "Edit profile" : "New profile"}</h2>
    <div class="field"><label>name</label><input id="f-name" value="${esc(p.name)}"></div>
    <div class="field"><label>server host <span class="dim">(IPv4 or DNS name)</span></label><input id="f-host" value="${esc(p.host)}"></div>
    <div class="field" style="display:flex;gap:10px">
      <div style="flex:1"><label>tcp port</label><input id="f-tcp" type="number" value="${p.tcpPort}"></div>
      <div style="flex:1"><label>udp port</label><input id="f-udp" type="number" value="${p.udpPort}"></div>
    </div>
    <div class="field"><label>network PSK <span class="dim">(hex — from the server or an imported config)</span></label>
      <input id="f-psk" value="${esc(p.pskHex)}" placeholder="${existing && existing.nodeKeyHex ? "(imported — unchanged)" : ""}"></div>
    <div class="field"><label>dns <span class="dim">(comma-separated IPv4, routed through the tunnel)</span></label>
      <input id="f-dns" value="${esc((p.dns || []).join(", "))}"></div>
    <div class="field"><label>local subnets <span class="dim">(comma-separated CIDR, bypass tunnel in full-tunnel mode)</span></label>
      <input id="f-local-subnets" value="${esc((p.localSubnets || []).join(", "))}" placeholder="192.168.1.0/24, 10.0.0.0/8"></div>
    <div class="field"><label>proxy port <span class="dim">(local SOCKS5 port in proxy mode)</span></label>
      <input id="f-proxy-port" type="number" value="${p.proxyPort || 1080}"></div>
    <label class="check inline"><input id="f-ft" type="checkbox" class="check"${p.fullTunnel ? " checked" : ""}> full tunnel</label>
    <label class="check inline"><input id="f-st" type="checkbox" class="check"${p.stealth ? " checked" : ""}> stealth (anti-DPI)</label>
    <div class="btns">
      <button id="m-save" class="primary">save</button>
      <button id="m-cancel" class="ghost">cancel</button>
      <p id="m-error" class="error"></p>
    </div>`);
  $("#m-cancel").onclick = closeModal;
  $("#m-save").onclick = async () => {
    const body = {
      name: $("#f-name").value.trim(),
      host: $("#f-host").value.trim(),
      tcpPort: parseInt($("#f-tcp").value, 10),
      udpPort: parseInt($("#f-udp").value, 10),
      pskHex: existing && existing.nodeKeyHex ? existing.pskHex : $("#f-psk").value.trim(),
      fullTunnel: $("#f-ft").checked,
      proxyPort: parseInt($("#f-proxy-port").value, 10),
      stealth: $("#f-st").checked,
      dns: $("#f-dns").value.split(",").map((s) => s.trim()).filter(Boolean),
      localSubnets: $("#f-local-subnets").value.split(",").map((s) => s.trim()).filter(Boolean),
    };
    try {
      const saved = existing
        ? (await api("/api/profiles/" + existing.id, { method: "PUT", body: JSON.stringify(body) })).profile
        : (await api("/api/profiles", { method: "POST", body: JSON.stringify(body) })).profile;
      closeModal();
      await refreshProfiles();
      if (existing && saved.id === existing.id) state.activeId = saved.id;
      toast("profile “" + saved.name + "” saved");
    } catch (e) { $("#m-error").textContent = e.message; }
  };
}

function openImportModal() {
  showModal(`
    <h2>Import config</h2>
    <p class="dim">Paste the one-time config JSON from the server's web UI (Add device → copy), or pick the downloaded file.</p>
    <textarea id="i-json" placeholder='{"server": "…", "pskHex": "…", "nodeKeyHex": "…"}'></textarea>
    <div class="field"><input id="i-file" type="file" accept=".json,application/json"></div>
    <div class="btns">
      <button id="i-ok" class="primary">import</button>
      <button id="i-cancel" class="ghost">cancel</button>
      <p id="i-error" class="error"></p>
    </div>`);
  $("#i-cancel").onclick = closeModal;
  $("#i-file").onchange = async () => {
    const f = $("#i-file").files[0];
    if (f) $("#i-json").value = await f.text();
  };
  $("#i-ok").onclick = async () => {
    const text = $("#i-json").value.trim();
    if (!text) { $("#i-error").textContent = "paste the config JSON first"; return; }
    try {
      // the body IS the config JSON (the credential) — no wrapper
      const { profile } = await api("/api/import", { method: "POST", body: text });
      closeModal();
      await refreshProfiles();
      state.activeId = profile.id;
      renderProfiles();
      toast("imported “" + profile.name + "” — select it and press Connect");
    } catch (e) { $("#i-error").textContent = e.message; }
  };
}

async function doConnect() {
  const p = selectedProfile();
  if (!p) return;
  try {
    const mode = document.querySelector('input[name="conn-mode"]:checked').value;
    await api("/api/connect", { method: "POST", body: JSON.stringify({ profileId: p.id, fullTunnel: mode === "full", proxyMode: mode === "proxy" }) });
  } catch (e) { toast(e.message, true); }
}

// ---- token gate ---------------------------------------------------------------------------
function showGate(err) {
  $("#gate").classList.remove("hidden");
  $("#app").classList.add("hidden");
  if (err) $("#gate-error").textContent = err;
  setTimeout(() => $("#token-input").focus(), 0);
}

async function enter(token) {
  state.token = token;
  localStorage.setItem("idnet.client.token", token);
  history.replaceState(null, "", location.pathname);
  try {
    state.st = await api("/api/state");
    await refreshProfiles();
    $("#gate").classList.add("hidden");
    $("#app").classList.remove("hidden");
    renderConnection(); renderUpdate(); renderPeers(); renderRouting(); renderHeader();
    api("/api/logs").then((d) => { $("#log").textContent = d.lines || ""; }).catch(() => {});
    api("/api/stats").then(renderStats).catch(() => {});
    connectSse();
  } catch (e) {
    localStorage.removeItem("idnet.client.token");
    state.token = null;
    showGate(e.message || "cannot reach the client");
  }
}

// ---- wire up --------------------------------------------------------------------------------
$("#gate-form").addEventListener("submit", (e) => {
  e.preventDefault();
  const t = $("#token-input").value.trim();
  if (!t) return;
  $("#gate-error").textContent = "";
  enter(t);
});

$("#logout").onclick = () => {
  localStorage.removeItem("idnet.client.token");
  state.token = null;
  if (es) { es.close(); es = null; }
  showGate();
};

$("#toggle").onclick = () => {
  if (state.st.state === "connected") api("/api/disconnect", { method: "POST" }).catch((e) => toast(e.message, true));
  else doConnect();
};

$("#update-btn").onclick = async () => {
  const u = state.st.update;
  if (!u) return;
  try {
    if (u.fileReady) {
      if (!confirm("Install the update now? The client binary is replaced and the process restarts.")) return;
      await api("/api/update/apply", { method: "POST" });
      toast("installing — the client will restart…");
    } else {
      await api("/api/update", { method: "POST" }); // progress arrives over SSE (state events)
    }
  } catch (e) { toast(e.message, true); }
};

$("#profile-select").onchange = (e) => { state.activeId = e.target.value; renderProfiles(); renderConnection(); };
document.querySelectorAll('input[name="conn-mode"]').forEach((r) => { r.onchange = () => renderConnection(); });

$("#profiles").addEventListener("click", (e) => {
  const id = e.target.dataset.edit || e.target.dataset.del;
  if (!id) return;
  const p = state.profiles.find((x) => x.id === id);
  if (e.target.dataset.edit) openProfileModal(p);
  else if (p && confirm("delete profile “" + p.name + "”?"))
    api("/api/profiles/" + id, { method: "DELETE" })
      .then(() => { toast("profile deleted"); return refreshProfiles(); })
      .catch((err) => toast(err.message, true));
});

$("#new-profile").onclick = () => openProfileModal(null);
$("#import-cfg").onclick = () => openImportModal();

if (state.token) enter(state.token);
else showGate();
