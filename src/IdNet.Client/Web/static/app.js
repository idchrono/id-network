// idnet client web control — vanilla JS, no build step (same conventions as the server admin UI).
// Talks to the local REST/SSE surface; the token comes from ?token= (the tray link) or localStorage.
"use strict";

const state = {
  token: new URLSearchParams(location.search).get("token") || localStorage.getItem("idnet.client.token") || null,
  profiles: [],
  chains: [],
  activeId: null,
  mode: "split",
  st: { state: "idle", status: "idle", peers: [] },
  stStats: null,
  appRules: [],
  domainRules: [],
  accessRules: [],
  dnsCache: [],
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
    renderConnection(); renderPeers(); renderHeader();
    api("/api/stats").then(renderStats).catch(() => {}); // transitions (connect/disconnect) re-baseline the stats card
    if (state.mode === "extended") refreshDnsCache(); // connect fills it, disconnect clears it — no waiting for the poll
  });
  es.addEventListener("stats", (e) => renderStats(JSON.parse(e.data))); // 1 Hz while a session is live
  es.addEventListener("peers", (e) => { // peers list changed — the frame carries the fresh list directly
    state.st.peers = JSON.parse(e.data).peers || [];
    renderPeers();
  });
  es.addEventListener("presence", () => { // kept for log/summary consumers; also re-baselines connection state
    api("/api/state").then((s) => { state.st = s; renderConnection(); }).catch(() => {});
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
  let opts = state.profiles
    .map((p) => `<option value="${p.id}"${p.id === prev ? " selected" : ""}>${esc(p.name)}</option>`)
    .join("");
  if (state.chains.length > 0) {
    opts += '<optgroup label="Chains">';
    opts += state.chains
      .map((c) => {
        const names = c.profileIds.map((pid) => {
          const p = state.profiles.find((x) => x.id === pid);
          return p ? p.name : pid.slice(0, 8);
        }).join(" → ");
        return `<option value="chain:${c.id}"${("chain:" + c.id) === prev ? " selected" : ""}>⛓ ${esc(c.name)} (${esc(names)})</option>`;
      })
      .join("");
    opts += '</optgroup>';
  }
  sel.innerHTML = opts;
  state.activeId = prev;

  $("#profiles tbody").innerHTML = state.profiles
    .map(
      (p) => `<tr${p.id === state.activeId ? ' class="active-prof"' : ""}>
        <td class="name">${esc(p.name)}</td>
        <td class="mono">${esc(p.host)}:${esc(p.tcpPort)}</td>
        <td>${(p.localSubnets || []).length ? '<span class="badge">lan ' + p.localSubnets.length + "</span>" : ""}${p.network ? '<span class="badge">' + esc(p.network) + "</span>" : ""}</td>
        <td>${p.nodeKeyHex ? '<span class="badge key">device key</span>' : '<span class="badge">no key</span>'}</td>
        <td class="row-actions">
          <button data-edit="${p.id}">edit</button>
          <button data-del="${p.id}" class="danger">delete</button>
        </td>
      </tr>`
    )
    .join("");

  const chainsBody = $("#chains tbody");
  if (chainsBody) {
    chainsBody.innerHTML = state.chains
      .map((c) => {
        const names = c.profileIds.map((pid) => {
          const p = state.profiles.find((x) => x.id === pid);
          return p ? esc(p.name) : esc(pid.slice(0, 8));
        }).join(" → ");
        return `<tr>
          <td class="name">${esc(c.name)}</td>
          <td class="mono">${names}</td>
          <td class="row-actions">
            <button data-chain-edit="${c.id}">edit</button>
            <button data-chain-del="${c.id}" class="danger">delete</button>
          </td>
        </tr>`;
      })
      .join("");
  }

  renderModeRadios();
}

// The mode is a connection-time selection persisted by the client (not a profile field); the radios always
// mirror state.mode, and are locked while the tunnel is not idle.
function renderModeRadios() {
  const mode = state.mode === "extended" ? "extended" : state.mode === "full" ? "full" : "split";
  $(`#mode-${mode}`).checked = true;
  const locked = state.st.state !== "idle";
  document.querySelectorAll('input[name="conn-mode"]').forEach((r) => { r.disabled = locked; });
}

function renderExtendedPanel() {
  const panel = $("#extended-panel");
  if (panel) panel.style.display = state.mode === "extended" ? "" : "none";
  renderAppRules();
  renderDomainRules();
  renderDnsCache();
}

function renderAppRules() {
  const tbody = $("#app-rules tbody");
  if (!tbody) return;
  $("#app-rules-empty").style.display = state.appRules.length ? "none" : "";
  tbody.innerHTML = state.appRules
    .map((r) => `<tr class="${r.enabled ? '' : 'dim'}">
      <td class="name">${esc(r.name)}</td>
      <td class="mono dim">${esc(r.exePath || "—")}</td>
      <td class="row-actions">
        <button data-app-toggle="${r.id}">${r.enabled ? "disable" : "enable"}</button>
        <button data-app-del="${r.id}" class="danger">delete</button>
      </td>
    </tr>`)
    .join("");
}

function renderDomainRules() {
  const tbody = $("#domain-rules tbody");
  if (!tbody) return;
  $("#domain-rules-empty").style.display = state.domainRules.length ? "none" : "";
  tbody.innerHTML = state.domainRules
    .map((r) => `<tr class="${r.enabled ? '' : 'dim'}">
      <td class="name mono">${esc(r.pattern)}</td>
      <td><span class="badge ${r.type === 'exclude' ? 'key' : ''}">${esc(r.type)}</span></td>
      <td class="row-actions">
        <button data-domain-toggle="${r.id}">${r.enabled ? "disable" : "enable"}</button>
        <button data-domain-del="${r.id}" class="danger">delete</button>
      </td>
    </tr>`)
    .join("");
}

// The live DNS cache of the extended-mode interceptor: resolved include-domain IPs with their remaining TTL.
// Sorted for a stable view (the server-side dictionary has no enumeration order).
function renderDnsCache() {
  const tbody = $("#dns-cache tbody");
  if (!tbody) return;
  const entries = [...state.dnsCache].sort((a, b) => a.domain.localeCompare(b.domain) || a.ip.localeCompare(b.ip));
  $("#dns-cache-empty").style.display = entries.length ? "none" : "";
  const now = Date.now();
  tbody.innerHTML = entries
    .map((e) => {
      const leftSec = Math.round((new Date(e.expiresUtc).getTime() - now) / 1000);
      return `<tr>
        <td class="name mono">${esc(e.domain)}</td>
        <td class="mono">${esc(e.ip)}</td>
        <td class="mono dim">${leftSec > 0 ? fmtDur(leftSec) : "expired"}</td>
      </tr>`;
    })
    .join("");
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

  renderModeRadios();

  if (p) {
    $("#summary").textContent =
      `${p.host}:${p.tcpPort} · udp ${p.udpPort}` +
      (s.exitNode ? " · EXIT NODE" : "") +
      ((up ? s.fullTunnel : state.mode === "full") ? " · full tunnel" : "") +
      (s.overlayIp ? ` · ${s.overlayIp}/${(s.subnet || "").split("/")[1] || 16}` : "");
  }

  const st = $("#status");
  st.textContent = s.status || (up ? "connected" : "idle");
  st.className = "status " + (up ? "ok" : String(s.status).startsWith("error") ? "err" : "");
}

// Self-update row removed.

// The peer's default (all-ports) access state, mirroring the server matcher: wildcard rules only apply here,
// Block wins ties at equal specificity, no rule = allowed. Port-specific rules are managed in the table below.
function peerDefaultAction(nodeId) {
  let blocked = false;
  for (const r of state.accessRules) {
    if ((r.nodeId || "").toLowerCase() !== nodeId.toLowerCase()) continue;
    if (r.ports && r.ports.length) continue;
    if (r.action === "block") blocked = true;
  }
  return blocked ? "block" : "allow";
}

async function copyText(text, label) {
  try { await navigator.clipboard.writeText(text); toast("copied: " + text); }
  catch {
    const ta = document.createElement("textarea");
    ta.value = text;
    document.body.appendChild(ta);
    ta.select();
    let ok = false;
    try { ok = document.execCommand("copy"); } catch {}
    ta.remove();
    toast(ok ? "copied: " + text : "cannot copy to clipboard", !ok);
  }
}

function renderPeers() {
  const peers = state.st.peers || [];
  $("#peers-empty").style.display = peers.length ? "none" : "";
  $("#peers tbody").innerHTML = peers
    .map((p) => {
      const name = p.name || (p.nodeId ? p.nodeId.slice(0, 8) + "…" : "?");
      const eff = peerDefaultAction(p.nodeId);
      const sshTarget = p.dnsName || p.overlayIp;
      return `<tr>
        <td class="name">${esc(name)}${p.gateway ? ' <span class="badge key">exit</span>' : ""}${p.version ? ` <span class="dim mono" style="font-weight:400">v${esc(p.version)}</span>` : ""}</td>
        <td class="mono">${esc(p.overlayIp || "—")}</td>
        <td class="mono dim">${esc(p.dnsName || "—")}</td>
        <td>${p.online ? '<span class="badge key">online</span>' : `<span class="badge" title="${esc(p.lastSeenUtc || "")}">offline</span>`}</td>
        <td class="row-actions">
          <button data-peer-toggle="${esc(p.nodeId)}" class="${eff === "block" ? "" : "danger"}">${eff === "block" ? "unblock" : "block"}</button>
          ${p.overlayIp ? `<button data-copy-ip="${esc(p.overlayIp)}" title="copy overlay IP">ip</button>` : ""}
          ${sshTarget ? `<button data-ssh-cmd="${esc("ssh user@" + sshTarget)}" title="copy SSH command (replace 'user')">${p.dnsName ? "dns+ssh" : "ssh"}</button>` : ""}
        </td>
      </tr>`;
    })
    .join("");
}

// ---- access rules ---------------------------------------------------------------------------
function fmtPorts(ports) {
  if (!ports || !ports.length) return "all";
  return ports.map((r) => (r.start === r.end ? String(r.start) : r.start + "-" + r.end)).join(", ");
}

async function refreshAccessRules() {
  try {
    const data = await api("/api/access-rules");
    state.accessRules = data.rules || [];
    renderAccessRules();
    renderPeers(); // the per-peer block/unblock buttons depend on the rule set
  } catch {}
}

function peerNameFor(nodeId) {
  const p = (state.st.peers || []).find((x) => x.nodeId === nodeId);
  return p && p.name ? p.name : null;
}

function renderAccessRules() {
  $("#access-rules-empty").style.display = state.accessRules.length ? "none" : "";
  $("#access-rules tbody").innerHTML = state.accessRules
    .map((r) => `<tr>
      <td class="mono">${esc(peerNameFor(r.nodeId) || r.nodeId.slice(0, 12) + "…")}<span class="dim"> ${esc(r.nodeId.slice(0, 8))}</span></td>
      <td><span class="badge ${r.action === "block" ? "err-badge" : "key"}">${esc(r.action)}</span></td>
      <td class="mono dim">${fmtPorts(r.ports)}</td>
      <td class="row-actions"><button data-rule-del="${esc(r.id)}" class="danger">delete</button></td>
    </tr>`)
    .join("");
}

function openAccessRuleModal() {
  const peerOpts = (state.st.peers || [])
    .map((p) => `<option value="${esc(p.nodeId)}">${esc(p.name || p.nodeId.slice(0, 8))}</option>`)
    .join("");
  showModal(`
    <h2>Add access rule</h2>
    <div class="field"><label>peer node id <span class="dim">(pick a connected device or paste its full hex id)</span></label>
      <input id="ar-node" list="ar-peers" placeholder="${esc((state.st.peers || [])[0]?.nodeId || "")}" spellcheck="false">
      <datalist id="ar-peers">${peerOpts}</datalist></div>
    <div class="field"><label>action</label><select id="ar-action"><option value="block">block</option><option value="allow">allow</option></select></div>
    <div class="field"><label>ports <span class="dim">(optional — comma-separated ports and ranges, e.g. 22, 80-90; empty = all)</span></label>
      <input id="ar-ports" placeholder="all"></div>
    <p class="dim hint">Applies to direct traffic from this machine to that peer only — full-tunnel exit routing is unaffected.</p>
    <div class="btns">
      <button id="ar-save" class="primary">add</button>
      <button id="ar-cancel" class="ghost">cancel</button>
      <p id="ar-error" class="error"></p>
    </div>`);
  $("#ar-cancel").onclick = closeModal;
  $("#ar-save").onclick = async () => {
    const nodeId = $("#ar-node").value.trim();
    if (!nodeId) { $("#ar-error").textContent = "pick or paste the peer's node id"; return; }
    let ports = null;
    const raw = $("#ar-ports").value.trim();
    if (raw) {
      try {
        ports = raw.split(",").map((s) => s.trim()).filter(Boolean).map((part) => {
          const m = part.match(/^(\d+)(?:-(\d+))?$/);
          if (!m) throw new Error("bad port spec: " + part);
          let a = parseInt(m[1], 10), b = m[2] ? parseInt(m[2], 10) : a;
          if (a > 65535 || b > 65535) throw new Error("port out of range: " + part);
          return { start: Math.min(a, b), end: Math.max(a, b) };
        });
      } catch (e) { $("#ar-error").textContent = e.message; return; }
    }
    try {
      await api("/api/access-rules", { method: "POST", body: JSON.stringify({ nodeId, action: $("#ar-action").value, ports }) });
      closeModal();
      await refreshAccessRules();
      toast("access rule added");
    } catch (e) { $("#ar-error").textContent = e.message; }
  };
}

// The per-peer quick toggle keeps exactly one all-ports rule for the node: flip it in place, or normalize a
// messy state (none / several wildcard rules) down to a single fresh rule.
async function togglePeerAccess(nodeId) {
  const eff = peerDefaultAction(nodeId);
  const want = eff === "block" ? "allow" : "block";
  try {
    const wildcards = state.accessRules.filter((r) => r.nodeId.toLowerCase() === nodeId.toLowerCase() && !(r.ports && r.ports.length));
    if (wildcards.length === 1) {
      await api("/api/access-rules/" + encodeURIComponent(wildcards[0].id), { method: "PUT", body: JSON.stringify({ action: want }) });
    } else {
      for (const r of wildcards) await api("/api/access-rules/" + encodeURIComponent(r.id), { method: "DELETE" }).catch(() => {});
      if (want === "block") // allow is the default — only materialize a rule when blocking
        await api("/api/access-rules", { method: "POST", body: JSON.stringify({ nodeId, action: want }) });
    }
    await refreshAccessRules();
    toast(want === "block" ? "peer blocked (direct traffic)" : "peer unblocked");
  } catch (e) { toast(e.message, true); }
}

let accessRulesTimer = null;
function startAccessRulesPolling() { // rules can change out-of-band (the CLI edits the same file) — keep the view fresh
  if (accessRulesTimer) clearInterval(accessRulesTimer);
  accessRulesTimer = setInterval(refreshAccessRules, 10000);
}

$("#peers").addEventListener("click", (e) => {
  const t = e.target;
  if (t.dataset.peerToggle) togglePeerAccess(t.dataset.peerToggle);
  else if (t.dataset.copyIp) copyText(t.dataset.copyIp, "overlay IP");
  else if (t.dataset.sshCmd) copyText(t.dataset.sshCmd, "SSH command");
});

$("#access-rules").addEventListener("click", async (e) => {
  const delId = e.target.dataset.ruleDel;
  if (!delId || !confirm("delete this access rule?")) return;
  try {
    await api("/api/access-rules/" + encodeURIComponent(delId), { method: "DELETE" });
    toast("rule deleted");
    await refreshAccessRules();
  } catch (err) { toast(err.message, true); }
});

const addAccessRuleBtn = $("#add-access-rule");
if (addAccessRuleBtn) addAccessRuleBtn.onclick = () => openAccessRuleModal();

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
  const loss = [d.noPeer, d.noExit, d.unroutable, d.queueOverflow, d.rxAuthFailed, d.staleSessions, d.accessBlocked].reduce((a, b) => a + (b || 0), 0);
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
  state.chains = data.chains || [];
  state.mode = data.mode === "full" ? "full" : data.mode === "extended" ? "extended" : "split";
  const valid = state.activeId
    && (data.profiles.some((p) => p.id === state.activeId)
        || data.chains.some((c) => "chain:" + c.id === state.activeId));
  if (!valid) state.activeId = data.activeId;
  renderProfiles();
  renderConnection();
  renderExtendedPanel();
}

async function refreshAppRules() {
  try {
    const data = await api("/api/app-rules");
    state.appRules = data.rules || [];
    renderAppRules();
  } catch {}
}

async function refreshDomainRules() {
  try {
    const data = await api("/api/domain-rules");
    state.domainRules = data.rules || [];
    renderDomainRules();
  } catch {}
}

// Persist the selection (target + mode) so a reopened window restores it. Fire-and-forget: a failure just
// means the client couldn't persist it (it toasts), the local state stays what the user picked.
function pushSelection() {
  api("/api/selection", { method: "POST", body: JSON.stringify({ profileId: state.activeId, mode: state.mode }) })
    .catch((e) => toast(e.message, true));
}

function openProfileModal(existing) {
  const p = existing || { name: "", host: "", tcpPort: 7443, udpPort: 7443, pskHex: "", stealth: false, localSubnets: ["192.168.1.0/24"] };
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
    <div class="field"><label>local subnets <span class="dim">(comma-separated CIDR, bypass tunnel in full-tunnel mode)</span></label>
      <input id="f-local-subnets" value="${esc((p.localSubnets || []).join(", "))}" placeholder="192.168.1.0/24, 10.0.0.0/8"></div>
    <p class="dim hint">DNS is served by the mesh server — nothing to configure here (the client points its system DNS at the mesh automatically while connected). The tunnel mode (split / full) is picked at connect time, not per profile.</p>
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
      stealth: true,
      localSubnets: $("#f-local-subnets").value.split(",").map((s) => s.trim()).filter(Boolean),
    };
    try {
      const saved = existing
        ? (await api("/api/profiles/" + existing.id, { method: "PUT", body: JSON.stringify(body) })).profile
        : (await api("/api/profiles", { method: "POST", body: JSON.stringify(body) })).profile;
      closeModal();
      if (existing && saved.id === existing.id) state.activeId = saved.id; // editing a profile selects it
      await refreshProfiles();
      pushSelection();
      toast("profile “" + saved.name + "” saved");
    } catch (e) { $("#m-error").textContent = e.message; }
  };
}

function openImportModal() {
  showModal(`
    <h2>Import device</h2>
    <p class="dim">Paste the one-time join link from the server's web ui (Add device → copy link), or scan its QR on this machine's browser.</p>
    <div class="field"><input id="i-link" placeholder="http://server:8787/join/…" spellcheck="false"></div>
    <details>
      <summary class="dim">or paste a config JSON (fallback)</summary>
      <p class="dim">For old servers, offline hand-off or headless channels: the raw config JSON — the "Download .json" of the join page, or a saved file.</p>
      <textarea id="i-json" placeholder='{"server": "…", "pskHex": "…", "nodeKeyHex": "…"}'></textarea>
      <div class="field"><input id="i-file" type="file" accept=".json,application/json"></div>
    </details>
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
    const link = $("#i-link").value.trim();
    const text = $("#i-json").value.trim();
    $("#i-error").textContent = "";
    if (!link && !text) { $("#i-error").textContent = "paste the one-time link (or a config JSON) first"; return; }
    try {
      let profile;
      if (link) {
        // the link is the credential — the client fetches the config from the server (single-use: this burns it)
        ({ profile } = await api("/api/import-link", { method: "POST", body: JSON.stringify({ url: link }) }));
      } else {
        // the body IS the config JSON (the credential) — no wrapper
        ({ profile } = await api("/api/import", { method: "POST", body: text }));
      }
      closeModal();
      await refreshProfiles();
      state.activeId = profile.id;
      renderProfiles();
      toast("imported “" + profile.name + "” — select it and press Connect");
    } catch (e) { $("#i-error").textContent = e.message; }
  };
}

async function doConnect() {
  const active = state.activeId;
  if (!active) return;
  try {
    const full = state.mode === "full";
    if (active.startsWith("chain:")) {
      const chainId = active.slice(6);
      await api("/api/chain-connect", { method: "POST", body: JSON.stringify({ profileId: chainId, fullTunnel: full }) });
    } else {
      await api("/api/connect", { method: "POST", body: JSON.stringify({ profileId: active, fullTunnel: full }) });
    }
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
    renderConnection(); renderPeers(); renderHeader();
    api("/api/logs").then((d) => { $("#log").textContent = d.lines || ""; }).catch(() => {});
    api("/api/stats").then(renderStats).catch(() => {});
    refreshAppRules();
    refreshDomainRules();
    refreshAccessRules();
    if (state.mode === "extended") refreshDnsCache();
    startDnsCachePolling();
    startAccessRulesPolling();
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
  if (dnsCacheTimer) { clearInterval(dnsCacheTimer); dnsCacheTimer = null; }
  if (accessRulesTimer) { clearInterval(accessRulesTimer); accessRulesTimer = null; }
  if (es) { es.close(); es = null; }
  showGate();
};

$("#toggle").onclick = () => {
  if (state.st.state === "connected") api("/api/disconnect", { method: "POST" }).catch((e) => toast(e.message, true));
  else doConnect();
};

$("#profile-select").onchange = (e) => {
  state.activeId = e.target.value;
  renderProfiles();
  renderConnection();
  pushSelection();
};
// The mode is locked while the tunnel is active (the radios are disabled then); a change persists the selection.
document.querySelectorAll('input[name="conn-mode"]').forEach((r) => {
  r.onchange = () => {
    if (state.st.state !== "idle") { renderModeRadios(); return; }
    state.mode = r.value;
    renderConnection();
    renderExtendedPanel();
    pushSelection();
  };
});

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

function openChainModal(existing) {
  const c = existing || { name: "", profileIds: [] };
  const profileOpts = state.profiles
    .map((p) => `<option value="${p.id}">${esc(p.name)}</option>`)
    .join("");
  showModal(`
    <h2>${existing ? "Edit chain" : "New chain"}</h2>
    <p class="dim">A chain connects through two servers sequentially. Traffic exits through the second server.</p>
    <div class="field"><label>name</label><input id="c-name" value="${esc(c.name)}"></div>
    <div class="field"><label>hop 1 (entry server)</label><select id="c-hop0">${profileOpts}</select></div>
    <div class="field"><label>hop 2 (exit server)</label><select id="c-hop1">${profileOpts}</select></div>
    <div class="btns">
      <button id="c-save" class="primary">save</button>
      <button id="c-cancel" class="ghost">cancel</button>
      <p id="c-error" class="error"></p>
    </div>`);
  if (c.profileIds.length >= 2) {
    $("#c-hop0").value = c.profileIds[0];
    $("#c-hop1").value = c.profileIds[1];
  } else if (state.profiles.length >= 2) {
    $("#c-hop1").selectedIndex = 1;
  }
  $("#c-cancel").onclick = closeModal;
  $("#c-save").onclick = async () => {
    const body = {
      name: $("#c-name").value.trim(),
      profileIds: [$("#c-hop0").value, $("#c-hop1").value],
    };
    if (!body.name) { $("#c-error").textContent = "name is required"; return; }
    if (body.profileIds[0] === body.profileIds[1]) { $("#c-error").textContent = "both hops must be different profiles"; return; }
    try {
      if (existing) {
        await api("/api/chains/" + existing.id, { method: "PUT", body: JSON.stringify(body) });
      } else {
        await api("/api/chains", { method: "POST", body: JSON.stringify(body) });
      }
      closeModal();
      await refreshProfiles();
      toast("chain saved");
    } catch (e) { $("#c-error").textContent = e.message; }
  };
}

const newChainBtn = $("#new-chain");
if (newChainBtn) newChainBtn.onclick = () => openChainModal(null);

$("#chains").addEventListener("click", (e) => {
  const editId = e.target.dataset.chainEdit;
  const delId = e.target.dataset.chainDel;
  if (editId) {
    const c = state.chains.find((x) => x.id === editId);
    if (c) openChainModal(c);
  } else if (delId && confirm("delete this chain?")) {
    api("/api/chains/" + delId, { method: "DELETE" })
      .then(() => { toast("chain deleted"); return refreshProfiles(); })
      .catch((err) => toast(err.message, true));
  }
});

// ---- extended mode: app rules ---------------------------------------------------------------
const addAppRuleBtn = $("#add-app-rule");
if (addAppRuleBtn) addAppRuleBtn.onclick = async () => {
  let processes = [];
  try { const d = await api("/api/processes"); processes = d.processes || []; } catch {}
  const rows = processes.slice(0, 200).map((p) =>
    `<label class="checkline"><input type="checkbox" class="proc-check" data-name="${esc(p.name)}" data-exe="${esc(p.exePath)}"> ${esc(p.name)} <span class="dim mono">${esc(p.exePath || "")}</span></label>`
  ).join("");
  showModal(`
    <h2>Select application</h2>
    <div class="field"><input id="proc-search" placeholder="search…"></div>
    <div id="proc-list" style="max-height:300px;overflow:auto;margin:10px 0">${rows || '<p class="dim">no processes found</p>'}</div>
    <div class="btns">
      <button id="proc-add" class="primary">add selected</button>
      <button id="proc-cancel" class="ghost">cancel</button>
    </div>`);
  $("#proc-cancel").onclick = closeModal;
  $("#proc-search").oninput = (e) => {
    const q = e.target.value.toLowerCase();
    document.querySelectorAll("#proc-list label").forEach((l) => {
      l.style.display = l.textContent.toLowerCase().includes(q) ? "" : "none";
    });
  };
  $("#proc-add").onclick = async () => {
    const checks = document.querySelectorAll(".proc-check:checked");
    for (const c of checks) {
      await api("/api/app-rules", { method: "POST", body: JSON.stringify({ name: c.dataset.name, exePath: c.dataset.exe }) }).catch(() => {});
    }
    closeModal();
    await refreshAppRules();
    toast("app rule(s) added");
  };
};

$("#app-rules").addEventListener("click", (e) => {
  const toggleId = e.target.dataset.appToggle;
  const delId = e.target.dataset.appDel;
  if (toggleId) {
    api("/api/app-rules/" + toggleId, { method: "PUT" }).then(refreshAppRules).catch((err) => toast(err.message, true));
  } else if (delId && confirm("delete this app rule?")) {
    api("/api/app-rules/" + delId, { method: "DELETE" }).then(() => { toast("rule deleted"); return refreshAppRules(); }).catch((err) => toast(err.message, true));
  }
});

// ---- extended mode: domain rules ------------------------------------------------------------
const addDomainRuleBtn = $("#add-domain-rule");
if (addDomainRuleBtn) addDomainRuleBtn.onclick = () => {
  showModal(`
    <h2>Add domain rule</h2>
    <div class="field"><label>pattern <span class="dim">(.example.com for subdomains)</span></label><input id="dr-pattern" placeholder=".example.com"></div>
    <div class="field"><label>type</label><select id="dr-type"><option value="include">include</option><option value="exclude">exclude</option></select></div>
    <div class="btns">
      <button id="dr-save" class="primary">add</button>
      <button id="dr-cancel" class="ghost">cancel</button>
      <p id="dr-error" class="error"></p>
    </div>`);
  $("#dr-cancel").onclick = closeModal;
  $("#dr-save").onclick = async () => {
    const pattern = $("#dr-pattern").value.trim();
    if (!pattern) { $("#dr-error").textContent = "pattern is required"; return; }
    try {
      await api("/api/domain-rules", { method: "POST", body: JSON.stringify({ pattern, type: $("#dr-type").value }) });
      closeModal();
      await refreshDomainRules();
      toast("domain rule added");
    } catch (e) { $("#dr-error").textContent = e.message; }
  };
};

$("#domain-rules").addEventListener("click", (e) => {
  const toggleId = e.target.dataset.domainToggle;
  const delId = e.target.dataset.domainDel;
  if (toggleId) {
    api("/api/domain-rules/" + toggleId, { method: "PUT" }).then(refreshDomainRules).catch((err) => toast(err.message, true));
  } else if (delId && confirm("delete this domain rule?")) {
    api("/api/domain-rules/" + delId, { method: "DELETE" }).then(() => { toast("rule deleted"); return refreshDomainRules(); }).catch((err) => toast(err.message, true));
  }
});

// ---- extended mode: dns cache ---------------------------------------------------------------
let dnsCacheTimer = null;
async function refreshDnsCache() {
  try {
    const data = await api("/api/dns-cache");
    state.dnsCache = data.entries || [];
    renderDnsCache();
  } catch {}
}
// Polls only while extended mode is selected and a session is live — the cache exists nowhere else.
function startDnsCachePolling() {
  if (dnsCacheTimer) clearInterval(dnsCacheTimer);
  dnsCacheTimer = setInterval(() => {
    if (state.mode === "extended" && state.st.state !== "idle") refreshDnsCache();
  }, 5000);
}

if (state.token) enter(state.token);
else showGate();
