// idnet client web control — vanilla JS, no build step (same conventions as the server admin UI).
// Talks to the local REST/SSE surface; the token comes from a ?token= query param or localStorage.
"use strict";

const state = {
  token: new URLSearchParams(location.search).get("token") || localStorage.getItem("idnet.client.token") || null,
  profiles: [],
  activeId: null,
  st: { state: "idle", status: "idle", peers: [] },
  stStats: null,
  localSubnets: [],
  advertisedSubnets: [], // plan exit-node-lan-access: LAN CIDRs this device's exit node announces to peers (advertised only while the exit role is active)
  exitEnabled: true, // master switch for the whole feature; a pre-toggle file reads as on
  observeDns: false, // capture flag (plan exit-node-domain-capture); a pre-feature file reads as off
  dnsMode: "direct-doh", // machine-wide DNS egress (plan client-dns-modes); a pre-move file reads as the default
  dohProvider: "cloudflare", // preset name or custom https URL
  capturedDomains: [], // [{domain,count,firstSeenUtc,lastSeenUtc,suggestedPattern,domainGroup,groupSuggestedPattern}] — live session's capture registry
  captureSelected: {}, // domain -> true; survives the ~2 s re-render so polling never wipes the user's checkboxes
  captureGroupSelected: {}, // registrable domain -> true — checked FAMILY headers (plan captured-domains-grouping), kept apart from member keys
  exitDefault: "",
  exitGroups: [], // [{name, gateway}] in file order — one label + ONE gateway for a set of patterns (plan exit-node-rule-groups)
  exitRules: [], // [{id, pattern, gateway, group?}] — per-domain exit-node routing; canonical layout = each group's block then ungrouped last
  accessRules: [],
  gateways: [],
  activeGateway: null,
};

const $ = (sel) => document.querySelector(sel);
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));

// ---- navigation ---------------------------------------------------------------------------
const pages = {
  connection: $("#page-connection"),
  routing: $("#page-routing"),
  firewall: $("#page-firewall"),
  statistics: $("#page-statistics"),
  logs: $("#page-logs"),
};
function showPage(name) {
  for (const [key, el] of Object.entries(pages)) el.classList.toggle("hidden", key !== name);
  document.querySelectorAll("#navbar button").forEach((b) => b.classList.toggle("active", b.dataset.page === name));
  setCapturePolling(name === "routing"); // the capture table polls only while its page is visible (plan exit-node-domain-capture)
}
$("#navbar").addEventListener("click", (e) => {
  const page = e.target.closest("button")?.dataset.page;
  if (page && pages[page]) showPage(page);
});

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
    renderConnection(); renderPeers(); renderHeader(); renderGatewayPanel();
    api("/api/stats").then(renderStats).catch(() => {}); // transitions (connect/disconnect) re-baseline the stats card
  });
  es.addEventListener("stats", (e) => renderStats(JSON.parse(e.data))); // 1 Hz while a session is live
  es.addEventListener("peers", (e) => { // peers list changed — the frame carries the fresh list directly
    state.st.peers = JSON.parse(e.data).peers || [];
    renderPeers();
  });
  es.addEventListener("presence", () => { // kept for log/summary consumers; also re-baselines connection + gateway panels
    api("/api/state").then((s) => { state.st = s; renderConnection(); renderPeers(); renderGatewayPanel(); }).catch(() => {});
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
  sel.innerHTML = opts;
  state.activeId = prev;

  $("#profiles tbody").innerHTML = state.profiles
    .map(
      (p) => `<tr${p.id === state.activeId ? ' class="active-prof"' : ""}>
        <td class="name">${esc(p.name)}</td>
        <td class="mono">${esc(p.host)}:${esc(p.tcpPort)}</td>
        <td>${p.network ? '<span class="badge">' + esc(p.network) + "</span>" : ""}</td>
        <td>${p.nodeKeyHex ? '<span class="badge key">device key</span>' : '<span class="badge">no key</span>'}</td>
        <td class="row-actions">
          <button data-edit="${p.id}">edit</button>
          <button data-del="${p.id}" class="danger">delete</button>
        </td>
      </tr>`
    )
    .join("");
}

// The Routing page is always visible; local subnets + DNS egress + exit-node rules are persisted settings.
function renderRoutingPage() {
  renderLocalSubnets();
  renderDnsSettings();
  renderAdvertisedSubnets();
  renderExitRouting();
}

// Local subnets: machine-local routing settings (~/.config/idnet/routing.json), not per profile — they apply to
// every connect from this device. No polling (only the UI edits them); refreshed on entry and after a save.
function renderLocalSubnets() {
  const el = $("#local-subnets");
  if (!el) return;
  el.value = state.localSubnets.join(", ");
}

// DNS egress (plan client-dns-modes): machine-wide like the subnets, same store file — one choice for every profile,
// applied at connect time. Presets map to the shared provider table; anything else is a custom URL.
const DNS_PRESETS = ["cloudflare", "google", "adguard"];
function renderDnsSettings() {
  const modeEl = $("#dns-mode");
  if (!modeEl) return;
  modeEl.value = state.dnsMode;
  const provider = String(state.dohProvider || "cloudflare");
  const isPreset = DNS_PRESETS.includes(provider.toLowerCase());
  $("#dns-provider").value = isPreset ? provider.toLowerCase() : "custom";
  const url = $("#dns-provider-url");
  url.value = isPreset ? "" : provider;
  url.classList.toggle("hidden", isPreset);
  $("#dns-provider-box").classList.toggle("hidden", modeEl.value === "gateway"); // gateway mode has no provider choice
}

// Advertised LANs (plan exit-node-lan-access): the CIDRs this device's exit node says it can reach — relayed to peers at
// registration so they route per-subnet here. Only meaningful while the exit role is active, so the card shows only then; same store file as local subnets.
function renderAdvertisedSubnets() {
  const el = $("#advertised-subnets");
  if (!el) return;
  el.value = state.advertisedSubnets.join(", ");
  const card = $("#advertised-lans-card");
  if (card) card.classList.toggle("hidden", !state.st.exitNode); // a non-exit device never advertises — don't offer the field at all
}

// Exit-node routing: master switch + regex rules, same store file. Rows are editable in place — nothing is persisted
// until save (new rows get their ids server-side). The default is NOT an independent setting here: it mirrors the exit-
// node picked on the Connection page and gets stored when you save. Gateway pickers are selects over device names, like
// the Connection panel; already-configured gateways stay selectable even while offline.

// Plan local-exit-node: "local" is a client-side sentinel meaning "this machine's own internet", not an advertised node.
const LOCAL_EXIT = "local";
function localExitSupported() { return state.st.platform?.localExit === true; } // the SPA asks, never assumes — Windows explains itself via platform.localExitReason

// On unsupported OSes the entry stays VISIBLE but disabled with the reason in its tooltip (plan: no silent misbehavior) — a saved row that already names it must still render.
function localOptionHtml(selected) {
  if (!localExitSupported()) return `<option value="${LOCAL_EXIT}"${selected === LOCAL_EXIT ? " selected" : ""} disabled title="${esc(state.st.platform?.localExitReason || "not supported on this OS")}">this device (own internet) — not available here</option>`;
  return `<option value="${LOCAL_EXIT}"${selected === LOCAL_EXIT ? " selected" : ""}>this device (own internet)</option>`;
}

function gatewayLabel(nodeId) {
  if (nodeId === LOCAL_EXIT) return "this device (own internet)";
  const g = (state.st.gateways || []).find((x) => x.nodeId === nodeId);
  return g ? (g.name || String(nodeId).slice(0, 8)) : String(nodeId).slice(0, 12) + "…"; // unknown id: short form
}

function gwOptionsHtml(selected) {
  const ids = [...(state.st.gateways || []).map((g) => g.nodeId)];
  for (const r of state.exitRules) if (!ids.includes(r.gateway)) ids.push(r.gateway); // keep saved rows renderable offline
  if (state.exitDefault && !ids.includes(state.exitDefault)) ids.push(state.exitDefault);
  let html = localOptionHtml(selected); // first: it is the "no mesh" answer, listed before any node — disabled with a reason where this OS cannot do per-destination routing
  return html + ids.filter((id) => id !== LOCAL_EXIT).map((id) => `<option value="${esc(id)}"${id === selected ? " selected" : ""}>${esc(gatewayLabel(id))}</option>`).join("");
}

// Canonical layout: each group's members form ONE contiguous block (groups in file order), ungrouped rules last — so the
// table top-to-bottom IS the match priority (first matching rule wins). A hand-edited file may interleave blocks; normalize
// in memory on load and after membership changes, and a save writes back exactly this order. Dangling refs from a hand edit
// are ungrouped rather than misplaced (the store rejects them at save time anyway).
function canonicalizeExitRules() {
  const gIndex = new Map(state.exitGroups.map((g, i) => [String(g.name || "").toLowerCase(), i]));
  for (const r of state.exitRules) if (!r.group || !gIndex.has(String(r.group).toLowerCase())) r.group = null;
  const rank = (r) => { const i = gIndex.get(String(r.group || "").toLowerCase()); return i == null ? Infinity : i; };
  state.exitRules.sort((a, b) => rank(a) - rank(b)); // stable — file order is kept within each block
}

// The default field is a live mirror of the Connection page's pick (SSE keeps it fresh), with the persisted value as
// fallback — e.g. one set via CLI or stored by an earlier save while nothing is selected right now.
function renderExitDefault() {
  const el = $("#exit-default");
  if (!el) return;
  const id = state.activeGateway || state.exitDefault;
  el.value = id ? gatewayLabel(id) : "";
  el.title = !id ? "no exit-node selected on the Connection page — unmatched traffic auto-picks"
    : id === LOCAL_EXIT ? "this device's own internet (local exit node)" : `node ${id}`;
}

function renderExitRouting() {
  const tbody = $("#exit-rules tbody");
  if (!tbody) return;
  renderExitDefault();
  const cb = $("#exit-enabled");
  if (cb) cb.checked = state.exitEnabled;

  $("#exit-rules-empty").style.display = state.exitRules.length ? "none" : "";
  // One walk over the canonical order (group blocks in file order, ungrouped last): each header row is immediately followed by
  // its members' rows — so what you see top-to-bottom IS the match priority a save writes back. data-i indexes state.exitRules;
  // header rows are not rules and never advance it. A member's gateway cell mirrors its group's pick (the single source of truth
  // lives in the header); ungrouped rows keep their own select. An empty group still renders its header — fill it from below.
  let html = "", i = 0;
  const ruleRow = () => {
    const r = state.exitRules[i];
    const g = r.group ? state.exitGroups.find((x) => x.name === r.group) : null; // canonicalized: the ref always resolves (or is null)
    return `<tr>
      <td><input class="er-pattern mono" data-i="${i}" value="${esc(r.pattern)}" placeholder="example\\.ru|mail\\." spellcheck="false"></td>
      ${g ? `<td class="dim er-gw-mirror">via ${esc(gatewayLabel(g.gateway))}</td>` : `<td><select class="er-gateway">${gwOptionsHtml(r.gateway)}</select></td>`}
      <td class="row-actions"><button data-exit-del="${i}" class="danger">delete</button></td>
    </tr>`;
  };
  for (let gi = 0; gi < state.exitGroups.length; gi++) {
    const g = state.exitGroups[gi];
    html += `<tr class="er-group">
      <td colspan="3"><div class="er-group-cell">
        <input class="er-gname mono" data-g="${gi}" value="${esc(g.name)}" placeholder="group name (e.g. Youtube Video)" spellcheck="false">
        <span class="dim">→</span>
        <select class="er-gateway er-ggw" data-g="${gi}">${gwOptionsHtml(g.gateway)}</select>
        <button data-exit-addgroup="${gi}" class="ghost">+ pattern</button>
        <button data-exit-delgroup="${gi}" class="danger ghost">delete group</button>
      </div></td>
    </tr>`;
    while (i < state.exitRules.length && String(state.exitRules[i].group || "").toLowerCase() === g.name.toLowerCase()) html += ruleRow(), i++; // this block's members, contiguous by construction
  }
  for (; i < state.exitRules.length; i++) html += ruleRow(); // the ungrouped tail — exactly where "+ add rule" appends today
  tbody.innerHTML = html || "";
}

// Group management: create (modal, like every other "add" here), rename + gateway pick happen IN PLACE in the header rows and
// persist with the one Save click; delete demotes members to ungrouped rules keeping their effective gateway.
function openNewGroupModal() {
  showModal(`
    <h2>New rule group</h2>
    <div class="field"><label>name <span class="dim">(unique — e.g. "Youtube Video")</span></label><input id="ng-name" placeholder="group name"></div>
    <div class="field"><label>exit-node for the whole group</label><select id="ng-gateway">${gwOptionsHtml(state.activeGateway || "")}</select></div>
    <p class="dim hint">Every pattern in this group leaves through that gateway. Fill it from Captured domains below (pick this group as the target) or with “+ pattern” on its row — nothing is stored until you press save.</p>
    <div class="btns">
      <button id="ng-save" class="primary">create</button>
      <button id="ng-cancel" class="ghost">cancel</button>
      <p id="ng-error" class="error"></p>
    </div>`);
  $("#ng-cancel").onclick = closeModal;
  $("#ng-save").onclick = () => {
    const name = $("#ng-name").value.trim();
    if (!name) { $("#ng-error").textContent = "give the group a name"; return; }
    if (state.exitGroups.some((g) => g.name.toLowerCase() === name.toLowerCase())) { $("#ng-error").textContent = `a group named “${name}” already exists`; return; }
    state.exitGroups.push({ name, gateway: $("#ng-gateway").value }); // empty for now — its block renders with no rows until patterns land in it
    closeModal();
    renderExitRouting();
    if ($("#capture-group")) renderCapture(); // the capture section's target picker offers this group too
  };
}

function deleteGroup(gi) {
  const g = state.exitGroups[gi];
  if (!g) return;
  const members = state.exitRules.filter((r) => r.group === g.name);
  if (members.length && !confirm(`delete group “${g.name}”? its ${members.length} rule(s) will be kept as ungrouped`)) return;
  for (const m of members) { m.gateway = g.gateway; m.group = null; } // keep the effective gateway — only the membership goes away
  state.exitGroups.splice(gi, 1);
  canonicalizeExitRules(); // demoted rules move to the ungrouped section at the bottom
  renderExitRouting();
  if ($("#capture-group")) renderCapture();
}

// A new member lands at the END of its group's block: before any later group's first rule AND before the ungrouped section, so
// table order stays == match priority even when this group has no members yet.
function appendRuleToGroup(rule) {
  const gIdx = state.exitGroups.findIndex((g) => String(g.name || "").toLowerCase() === String(rule.group || "").toLowerCase());
  if (gIdx < 0) { state.exitRules.push(rule); return; } // ungrouped: the end of everything, as before
  let posLaterGroup = -1, posUngrouped = -1;
  for (let i = 0; i < state.exitRules.length; i++) {
    const gi = state.exitGroups.findIndex((g) => String(g.name || "").toLowerCase() === String(state.exitRules[i].group || "").toLowerCase());
    if (gi > gIdx && posLaterGroup < 0) posLaterGroup = i; // first rule of a LATER group — insert before it…
    else if (state.exitRules[i].group == null && posUngrouped < 0) posUngrouped = i; // …or the ungrouped section, whichever comes first
  }
  let pos = state.exitRules.length;
  if (posLaterGroup >= 0) pos = Math.min(pos, posLaterGroup);
  if (posUngrouped >= 0) pos = Math.min(pos, posUngrouped);
  state.exitRules.splice(pos, 0, rule);
}

async function refreshRoutingSettings() {
  try {
    const data = await api("/api/routing");
    state.localSubnets = data.localSubnets || [];
    state.advertisedSubnets = data.advertisedSubnets || []; // plan exit-node-lan-access; [] on pre-feature files — the store omits an empty key
    state.exitEnabled = data.exitRulesEnabled !== false; // missing key (old file) reads as on, like the store does
    state.observeDns = data.observeDns === true; // missing key (pre-feature file) reads as off — observation follows rule presence
    state.dnsMode = data.dnsMode || "direct-doh"; // missing key (pre-move file) reads as the default, like the store does
    state.dohProvider = data.dohProvider || "cloudflare";
    state.exitDefault = (data.exitNodes && data.exitNodes.default) || "";
    state.exitGroups = ((data.exitNodes && data.exitNodes.groups) || []).map((g) => ({ name: g.name, gateway: g.gateway })); // [] on pre-groups files — the store omits an empty key
    state.exitRules = (data.exitNodes && data.exitNodes.rules) || [];
    canonicalizeExitRules(); // display order == match priority; dangling refs from a hand edit become ungrouped rows
    const obsCb = $("#observe-dns"); if (obsCb) obsCb.checked = state.observeDns; // the box is in the DOM even while another page shows — keep it honest
    renderLocalSubnets();
    renderDnsSettings();
    renderAdvertisedSubnets();
    renderExitRouting();
    renderCapture();
  } catch {}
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
      (up ? " · full tunnel" : "") +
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

// Plan exit-node-lan-access: parse an advertised CIDR the way the server's LanCidr does (/8..32, host bits masked) — for the overlap warning below.
function parseAdvertised(s) {
  const m = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\/(\d{1,2})$/.exec(String(s || "").trim());
  if (!m) return null;
  const o = [+m[1], +m[2], +m[3], +m[4]];
  if (o.some((x) => x > 255)) return null;
  const p = +m[5];
  if (p < 8 || p > 32) return null; // same policy as the server: /0../7 and bare IPs are not acceptable advertisements
  const ip = ((o[0] << 24) | (o[1] << 16) | (o[2] << 8) | o[3]) >>> 0;
  const mask = p >= 32 ? 0xFFFFFFFF : (0xFFFFFFFF << (32 - p)) >>> 0; // JS shifts mod 32 — /32 needs the explicit branch
  return { ip: (ip & mask) >>> 0, p };
}

// Two CIDRs overlap iff their network addresses agree at the SHORTER prefix.
function cidrsOverlap(a, b) {
  const m = Math.min(a.p, b.p);
  const mk = m >= 32 ? 0xFFFFFFFF : (0xFFFFFFFF << (32 - m)) >>> 0;
  return ((a.ip & mk) >>> 0) === ((b.ip & mk) >>> 0);
}

function renderPeers() {
  const peers = state.st.peers || [];
  $("#peers-empty").style.display = peers.length ? "none" : "";
  // Plan exit-node-lan-access: two gateways claiming overlapping prefixes — longest prefix wins, exact ties fall to directory order. Surface the collision instead of letting it silently pick one.
  const warnEl = $("#peers-lan-warn");
  if (warnEl) {
    const gws = peers.filter((p) => p.gateway && (p.lanSubnets || []).length > 0).map((p) => ({ name: p.name || String(p.nodeId).slice(0, 8), subs: (p.lanSubnets || []).map(parseAdvertised).filter(Boolean) }));
    const hits = [];
    for (let i = 0; i < gws.length; i++)
      for (let j = i + 1; j < gws.length; j++) {
        let hit = false;
        for (const a of gws[i].subs) for (const b of gws[j].subs) if (cidrsOverlap(a, b)) { hit = true; break; } // one colliding pair per duo is enough to point at it
        if (hit) hits.push(`${gws[i].name} and ${gws[j].name}`);
      }
    warnEl.classList.toggle("hidden", hits.length === 0);
    warnEl.style.color = "var(--warn)"; // the established inline-warning color — no dedicated class in this stylesheet yet
    warnEl.textContent = hits.length ? `overlapping advertised LANs: ${hits.join("; ")} — longest prefix wins, exact ties fall to directory order` : "";
  }
  $("#peers tbody").innerHTML = peers
    .map((p) => {
      const name = p.name || (p.nodeId ? p.nodeId.slice(0, 8) + "…" : "?");
      const eff = peerDefaultAction(p.nodeId);
      const sshTarget = p.dnsName || p.overlayIp;
      return `<tr>
        <td class="name">${esc(name)}${p.gateway ? ' <span class="badge key">exit</span>' : ""}${p.version ? ` <span class="dim mono" style="font-weight:400">v${esc(p.version)}</span>` : ""}</td>
        <td class="mono">${esc(p.overlayIp || "—")}</td>
        <td class="mono dim">${esc(p.dnsName || "—")}</td>
        <td class="mono dim" title="${p.gateway ? "LAN subnets this exit node advertises reaching — peers route them here (longest prefix wins)" : ""}">${(p.lanSubnets || []).length ? esc(p.lanSubnets.join(", ")) : "—"}</td>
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

function renderGatewayPanel() {
  const panel = $("#gateway-panel");
  if (!panel) return;
  const gateways = state.st.gateways || [];
  const active = state.st.activeGateway || null;
  state.gateways = gateways;
  state.activeGateway = active;

  const isConnected = state.st.state === "connected";
  // Plan local-exit-node: the panel is also where you pick "this device" — so it shows even with zero mesh gateways when this OS can do per-destination routing.
  panel.style.display = isConnected && (gateways.length > 0 || localExitSupported()) ? "" : "none";

  const sel = $("#gateway-select");
  let opts = '<option value="">auto (first available)</option>';
  opts += localOptionHtml(active); // plan local-exit-node: the sentinel, accepted by /api/gateway/select without a gateway check — disabled with its reason where this OS cannot do per-destination routing
  opts += gateways
    .map((g) => {
      const label = g.name || g.nodeId?.slice(0, 8) || g.nodeId;
      const ip = g.overlayIp || "";
      return `<option value="${esc(g.nodeId)}"${g.nodeId === active ? " selected" : ""}>${esc(label)} (${esc(ip)})</option>`;
    })
    .join("");
  sel.innerHTML = opts;
  if (active && [...sel.options].some((o) => o.value === active)) sel.value = active; // covers real nodes AND the local sentinel
  else if (!active) sel.value = "";

  const status = $("#gateway-status");
  if (active === LOCAL_EXIT) {
    // A stale pick from another OS / an older build cannot take effect here, so say so instead of pretending.
    status.textContent = localExitSupported()
      ? "routing via this device's own internet — only domains sent to a mesh node enter the tunnel"
      : `“this device” exit is not available on ${state.st.platform?.name || "this OS"} (${(state.st.platform?.localExitReason || "").trim()}) — traffic follows the mesh default`;
  } else if (active) {
    const gw = gateways.find((g) => g.nodeId === active);
    status.textContent = `routing via ${gw ? (gw.name || gw.nodeId.slice(0, 8)) : active} (${gw?.overlayIp || "?"})`;
  } else if (gateways.length > 0) {
    status.textContent = `auto-selecting from ${gateways.length} exit-node(s)`;
  } else {
    status.textContent = "";
  }
  $("#gateways-empty").style.display = gateways.length ? "none" : "";

  renderExitDefault(); // the Routing page's default field mirrors this pick — keep it live (rows are left alone: they may hold unsaved edits)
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

  renderDnsObs(s.dns); // DNS-observation verification indicators (plan exit-node-domain-rules), refreshed at 1 Hz with the frame
}

$("#stats-clear").onclick = async () => { // wipes the persistent journal only; live session counters are since-session-start and keep flowing as-is
  if (!confirm("reset all-time statistics?")) return;
  try {
    await api("/api/stats/clear", { method: "POST" }); // zeroes cumulative + drop history in memory AND on disk — the SSE frame from Clear() re-renders without waiting for the next tick
    toast("statistics cleared");
  } catch (e) { toast(e.message, true); }
};

// The "is it actually observing?" panel on the Routing page: whether system DNS is captured through the local resolver,
// which upstreams answers come from, how many names are mapped right now, and what was observed most recently.
function renderDnsObs(d) {
  renderDnsModeLine(d); // the Connection card's DNS-egress line (plan client-dns-modes) rides the same frame
  const box = $("#dns-obs");
  if (!box) return; // not on this page build — nothing to do
  if (!d) { box.classList.add("hidden"); return; } // no session / resolver not running
  box.classList.remove("hidden");

  let color, head;
  if (d.mode === "doh") {
    // Plan client-dns-modes: the DoH resolver IS the observation path when rules/capture are on — one resolver, no second forwarder.
    const observing = state.observeDns || state.exitRules.length;
    color = d.redirectInstalled ? (observing ? "var(--accent)" : "var(--dim)") : "var(--warn)";
    head = !d.redirectInstalled ? "DoH resolver up, but system DNS is NOT redirected through it — check the log"
      : observing ? `observing — system DNS resolved over DoH via local resolver :${d.port}` + (d.forwardedQueries > 0 ? "" : " · no answers seen yet")
      : `not observing — no active rules (DoH resolver :${d.port})`;
  } else if (d.mode === "forwarding" && d.redirectInstalled) {
    color = "var(--accent)";
    const modeNote = state.observeDns && !state.exitRules.length ? " · observe-only capture — no rules yet" : ""; // plan exit-node-domain-capture: same plumbing, nothing routed by it
    head = `observing — system DNS captured via local resolver :${d.port}` + (d.forwardedQueries > 0 ? "" : " · no answers seen yet") + modeNote;
  } else if (d.mode === "forwarding") {
    color = "var(--warn)"; // the plumbing half that can silently fail: forwarding up, but nothing is being sent to it
    head = "resolver forwards, but system DNS is NOT redirected through it — check the log for the IDNETDNS install step";
  } else if (state.observeDns) {
    color = "var(--warn)"; // capture was asked for but the resolver never went forwarding — usually no readable upstreams on this machine
    head = `observe-only capture is ON, but the local resolver is not forwarding yet (zone-only :${d.port}) — check the log`;
  } else {
    color = "var(--dim)"; // zone-only resolver: no active rules and no observe flag, so there is deliberately nothing to observe
    head = `not observing — no active rules (zone-only resolver :${d.port})`;
  }
  $("#dns-obs-dot").style.cssText = `display:inline-block;width:8px;height:8px;border-radius:50%;background:${color}`;
  $("#dns-obs-head").textContent = head;

  const ups = (d.upstreams || []).join(", ");
  $("#dns-obs-counters").textContent =
    `forwarded ${d.forwardedQueries} · failed ${d.failedForwards} · mapped names ${d.mappedNames}` +
    ((d.capturedDomainCount || 0) > 0 ? ` · captured domains ${d.capturedDomainCount}` : "") + // the badge without a list fetch (plan exit-node-domain-capture)
    (ups ? ` · via ${ups}` : "");

  const capBadge = $("#capture-count"); // keep the capture section's count honest between polls from the 1 Hz frame too
  if (capBadge) { capBadge.textContent = String(d.capturedDomainCount || 0); capBadge.classList.toggle("hidden", !(d.capturedDomainCount > 0)); }

  const now = Date.now(); // newest first; the ring is capped server-side at IpDomainMap.RecentLimit
  $("#dns-obs-recent").textContent =
    (d.recent || []).slice(0, 5).map((r) => {
      const age = Math.max(0, Math.round((now - new Date(r.atUtc).getTime()) / 1000));
      return `${r.domain} → ${r.firstIp} · ${age}s ago`;
    }).join("\n") || "(no observations yet)";
}

// The Connection card's DNS line (plan client-dns-modes): the session's EFFECTIVE mode (a degraded session says gateway),
// the DoH provider and its pinned addresses, and the provider's error-only stats when it has failed.
function renderDnsModeLine(d) {
  const el = $("#dns-mode-line");
  if (!el) return;
  if (!d || !d.dnsMode) { el.classList.add("hidden"); return; }
  el.classList.remove("hidden");
  const label = { "direct-doh": "DoH direct (this machine's connection)", "tunnel-doh": "DoH through the mesh", gateway: "served by the exit gateway" }[d.dnsMode] || d.dnsMode;
  let text = `dns: ${label}`;
  if (d.dnsMode !== "gateway" && d.dohProvider) {
    text += ` · ${d.dohProvider}` + ((d.dohPinned || []).length ? ` (${d.dohPinned.join(", ")})` : "") + ` · resolver :${d.port}`;
    if (d.doH && d.doH.errorCount > 0)
      text += ` · ${d.doH.errorCount} DoH error(s), last: ${d.doH.lastErrorMessage || "?"}`;
  }
  el.textContent = text;
  el.style.color = d.doH && d.doH.errorCount > 0 && d.doH.lastErrorAtUtc && Date.now() - new Date(d.doH.lastErrorAtUtc).getTime() < 60000 ? "var(--warn)" : "";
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
  const valid = state.activeId
    && data.profiles.some((p) => p.id === state.activeId);
  if (!valid) state.activeId = data.activeId;
  renderProfiles();
  renderConnection();
  renderRoutingPage();
}

// Persist the selection so a reopened window restores it. Fire-and-forget: a failure just
// means the client couldn't persist it (it toasts), the local state stays what the user picked.
function pushSelection() {
  api("/api/selection", { method: "POST", body: JSON.stringify({ profileId: state.activeId }) })
    .catch((e) => toast(e.message, true));
}

function openProfileModal(existing) {
  const p = existing || { name: "", host: "", tcpPort: 7443, udpPort: 7443, pskHex: "", stealth: false };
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
    <p class="dim hint">A profile is a saved SERVER configuration. DNS egress and local subnets are machine-wide settings on the Routing page, not per profile.</p>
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
    await api("/api/connect", { method: "POST", body: JSON.stringify({ profileId: active }) });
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
    showPage("connection"); // every (re)entry lands on the connection page
    renderConnection(); renderPeers(); renderHeader(); renderGatewayPanel();
    api("/api/logs").then((d) => { $("#log").textContent = d.lines || ""; }).catch(() => {});
    api("/api/stats").then(renderStats).catch(() => {});
    refreshRoutingSettings();
    refreshAccessRules();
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
  if (accessRulesTimer) { clearInterval(accessRulesTimer); accessRulesTimer = null; }
  setCapturePolling(false); // the capture table's ~2 s poll stops with everything else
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

const gatewaySel = $("#gateway-select");
if (gatewaySel) gatewaySel.onchange = (e) => {
  const nodeIdHex = e.target.value || null;
  api("/api/gateway/select", { method: "POST", body: JSON.stringify({ nodeIdHex }) }) // the server accepts the "local" sentinel without a gateway check (plan local-exit-node)
    .then(() => toast(nodeIdHex === LOCAL_EXIT ? "local exit node selected — this device's own internet" : nodeIdHex ? "exit-node selected" : "exit-node preference cleared"))
    .catch((err) => toast(err.message, true));
};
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

// ---- routing: local subnets ------------------------------------------------------------------
const saveLocalSubnetsBtn = $("#save-local-subnets");
if (saveLocalSubnetsBtn) saveLocalSubnetsBtn.onclick = async () => {
  const list = $("#local-subnets").value.split(",").map((s) => s.trim()).filter(Boolean);
  try {
    await api("/api/routing", { method: "PUT", body: JSON.stringify({ localSubnets: list }) });
    state.localSubnets = list;
    toast("local subnets saved");
  } catch (e) { toast(e.message, true); }
};

// ---- connection page: DNS card (plan client-dns-modes; still stored via /api/routing) ----------
const dnsModeEl = $("#dns-mode");
if (dnsModeEl) dnsModeEl.onchange = () => $("#dns-provider-box").classList.toggle("hidden", dnsModeEl.value === "gateway");
const dnsPresetEl = $("#dns-provider");
if (dnsPresetEl) dnsPresetEl.onchange = () => $("#dns-provider-url").classList.toggle("hidden", dnsPresetEl.value !== "custom");
const saveDnsBtn = $("#save-dns");
if (saveDnsBtn) saveDnsBtn.onclick = async () => {
  const preset = $("#dns-provider").value;
  const provider = preset === "custom" ? $("#dns-provider-url").value.trim() : preset;
  try {
    await api("/api/routing", { method: "PUT", body: JSON.stringify({ dnsMode: $("#dns-mode").value, dohProvider: provider }) }); // the server validates mode + provider — an invalid pair is a 400 with its reason, nothing saved
    state.dnsMode = $("#dns-mode").value;
    state.dohProvider = provider;
    renderDnsSettings();
    toast("DNS settings saved — applied at the next connect");
  } catch (e) { toast(e.message, true); }
};

// ---- routing: advertised LANs ------------------------------------------------------------------
const saveAdvertisedBtn = $("#save-advertised-subnets");
if (saveAdvertisedBtn) saveAdvertisedBtn.onclick = async () => {
  const list = $("#advertised-subnets").value.split(",").map((s) => s.trim()).filter(Boolean);
  try {
    await api("/api/routing", { method: "PUT", body: JSON.stringify({ advertisedSubnets: list }) }); // the server validates each CIDR — a bad one is a 400 with its reason, nothing saved
    const data = await api("/api/routing");
    state.advertisedSubnets = data.advertisedSubnets || []; // re-read: entries come back in canonical form ("192.168.50.7/24" → "192.168.50.0/24") and deduped
    renderAdvertisedSubnets();
    toast("advertised LANs saved — peers pick them up at the next re-registration"); // plan exit-node-lan-access: captured into Register on (re)connect, not pushed live in v1
  } catch (e) { toast(e.message, true); }
};

// ---- routing: exit nodes ---------------------------------------------------------------------
const addExitRuleBtn = $("#add-exit-rule");
if (addExitRuleBtn) addExitRuleBtn.onclick = () => {
  state.exitRules.push({ id: "", pattern: "", gateway: state.activeGateway || "" }); // prefill with the active one when there is a live pick
  renderExitRouting();
};

$("#exit-rules").addEventListener("click", (e) => {
  const i = e.target.dataset.exitDel;
  if (i != null) { state.exitRules.splice(Number(i), 1); renderExitRouting(); return; } // unsaved edit — no confirm, nothing persisted yet
  const gi = e.target.dataset.exitDelgroup;
  if (gi != null) { deleteGroup(Number(gi)); return; }
  const ai = e.target.dataset.exitAddgroup; // a manual pattern straight into this group's block (gateway inherited from the header)
  if (ai != null) {
    const g = state.exitGroups[Number(ai)];
    if (!g) return;
    appendRuleToGroup({ id: "", pattern: "", gateway: g.gateway, group: g.name });
    renderExitRouting();
  }
});

// In-place header edits: rename + gateway pick live in the group's own row and persist with the one Save click. "change" (not
// per-keystroke input) so a re-render never steals focus mid-typing; an invalid name is reverted by re-rendering from state.
$("#exit-rules").addEventListener("change", (e) => {
  const t = e.target;
  if (t.classList.contains("er-gname")) {
    const gi = Number(t.dataset.g);
    const g = state.exitGroups[gi];
    const name = String(t.value || "").trim();
    if (!g || !name) { renderExitRouting(); return; } // empty: revert for now — the store rejects it at save time with a message either way
    if (state.exitGroups.some((x, i2) => i2 !== gi && x.name.toLowerCase() === name.toLowerCase())) { toast("a group already has that name", true); renderExitRouting(); return; }
    const old = g.name;
    g.name = name; // the rename carries its members along — refs are names (matched case-insensitively by the store)
    for (const r of state.exitRules) if ((r.group || "").toLowerCase() === old.toLowerCase()) r.group = name;
    renderExitRouting();
  } else if (t.classList.contains("er-ggw")) { // the group's ONE gateway — members mirror it, no per-row pick anymore
    const g = state.exitGroups[Number(t.dataset.g)];
    if (!g) return;
    g.gateway = t.value;
    renderExitRouting(); // refreshes every member's "via …" mirror in one pass (a re-render drops unsaved pattern edits, exactly like "+ add rule" always did)
  }
});

const newGroupBtn = $("#new-group");
if (newGroupBtn) newGroupBtn.onclick = () => openNewGroupModal();

// The master switch applies immediately on its own (one click flips the feature live — rules are kept but ignored when off).
const exitEnabledCb = $("#exit-enabled");
if (exitEnabledCb) exitEnabledCb.onchange = async () => {
  try {
    await api("/api/routing", { method: "PUT", body: JSON.stringify({ exitRulesEnabled: exitEnabledCb.checked }) });
    state.exitEnabled = exitEnabledCb.checked;
    toast(exitEnabledCb.checked ? "per-domain exit routing enabled" : "per-domain exit routing disabled — rules are kept but ignored");
  } catch (e) {
    exitEnabledCb.checked = !exitEnabledCb.checked; // revert the box on failure so it never lies about state
    toast(e.message, true);
  }
};

// The ONE save path for the rules table: reads every row back from the DOM and PUTs them all. "add selected to rules"
// (the capture section below) appends rows into this same editor and calls this, so there is no second save endpoint.
// Group header rows are read too — a member's saved gateway IS its group's pick at save time, and the ref resolves against
// the headers as typed (a rename that hasn't blurred yet still carries its members along).
async function saveExitNodes() {
  const rows = [...document.querySelectorAll("#exit-rules tbody tr")];
  let ruleIdx = -1;
  const groups = [], nameToGw = new Map(); // first header wins for resolution — duplicate names are rejected by the store with a message anyway
  for (const tr of rows) if (tr.classList.contains("er-group")) {
    const gname = tr.querySelector(".er-gname").value.trim(), ggw = tr.querySelector(".er-ggw").value;
    groups.push({ name: gname, gateway: ggw });
    if (!nameToGw.has(gname.toLowerCase())) nameToGw.set(gname.toLowerCase(), { name: gname, gateway: ggw });
  }
  const rules = rows.filter((tr) => !tr.classList.contains("er-group")).map((tr) => {
    ruleIdx++;
    const r = state.exitRules[ruleIdx] || {}; // new rows carry no id — the store mints one on save
    const ref = nameToGw.get(String(r.group || "").toLowerCase());
    return {
      id: r.id || "",
      pattern: tr.querySelector(".er-pattern").value.trim(),
      gateway: ref ? ref.gateway : (tr.querySelector(".er-gateway")?.value ?? ""), // grouped members inherit the group's pick; ungrouped rows keep their own select
      group: ref ? ref.name : null,
    };
  });
  try {
    await api("/api/routing", { method: "PUT", body: JSON.stringify({ exitRulesEnabled: state.exitEnabled, exitNodes: { default: state.activeGateway || state.exitDefault || null, groups, rules } }) }); // the default is stored from the Connection page's pick — not editable here
    toast("exit-node routing saved — applies to the live session without reconnect");
    await refreshRoutingSettings(); // re-fetch so new rows carry their minted ids
    return true;
  } catch (e) { toast(e.message, true); return false; }
}

const saveExitNodesBtn = $("#save-exit-nodes");
if (saveExitNodesBtn) saveExitNodesBtn.onclick = () => saveExitNodes();

// ---- routing: captured domains (plan exit-node-domain-capture) ---------------------------------
// The working surface for "connect → run the app → see what it resolved → rule those names in one go". Polls while this
// page is visible; between polls the 1 Hz stats frame keeps the count badge honest. Selection survives re-renders so a
// poll landing mid-selection never wipes the checkboxes.

let capturePollTimer = null;
function setCapturePolling(on) {
  if (on && !capturePollTimer) { refreshCapturedDomains(); capturePollTimer = setInterval(refreshCapturedDomains, 2000); } // ~every 2 s while visible
  else if (!on && capturePollTimer) { clearInterval(capturePollTimer); capturePollTimer = null; }
}

async function refreshCapturedDomains() {
  try {
    const data = await api("/api/domains");
    state.capturedDomains = data.domains || []; // newest first — the server orders by last-seen desc
    renderCapture();
  } catch {} // idle / unreachable: keep what we have (empty when no session)
}

const CAPTURE_RENDER_CAP = 1000; // a pathological round can hold up to 10k names — never build that many rows at once

// Families (plan captured-domains-grouping): every name is bucketed by its registrable domain (server-computed from the
// Public Suffix List). Groups come out newest-first by their most recently seen member — the server list is already
// last-seen desc, so first-appearance order IS that order — and members keep server order inside.
function capturedFamilies() {
  const byKey = new Map();
  for (const d of state.capturedDomains) {
    let fam = byKey.get(d.domainGroup);
    if (!fam) byKey.set(d.domainGroup, fam = { key: d.domainGroup, pattern: d.groupSuggestedPattern, members: [] });
    fam.members.push(d);
  }
  return [...byKey.values()];
}

function visibleFamilies() { // the filter matches a family key (→ all its members) OR any member name (→ just those), case-insensitive
  const el = $("#capture-filter");
  const f = (el && el.value || "").toLowerCase();
  return capturedFamilies()
    .map((fam) => !f || fam.key.includes(f) ? { ...fam, all: fam.members } : { ...fam, all: fam.members, members: fam.members.filter((d) => d.domain.includes(f)) })
    .filter((fam) => fam.members.length > 0); // .all keeps the WHOLE family for the header's aggregates
}

function captureGwOptionsHtml(selected) { // live mesh gateways + the local sentinel, like every other gateway picker here
  let html = localOptionHtml(selected); // "this device" is a valid rule gateway too (plan local-exit-node) — disabled with its reason where unsupported
  return html + (state.st.gateways || []).map((g) => `<option value="${esc(g.nodeId)}"${g.nodeId === selected ? " selected" : ""}>${esc(g.name || g.nodeId?.slice(0, 8))}</option>`).join("");
}

function renderCapture() {
  const tbody = $("#capture-table tbody");
  if (!tbody) return; // not on this build — nothing to do

  // Target picker: a group (its gateway is implied and shown as the note below) or "(no group)" + an explicit gateway, like before groups.
  const gSel = $("#capture-group");
  if (gSel) {
    const prev = gSel.value || "";
    gSel.innerHTML = '<option value="">(no group)</option>' + state.exitGroups.map((g) => `<option value="${esc(g.name)}">${esc(g.name)}</option>`).join("");
    if ([...gSel.options].some((o) => o.value === prev)) gSel.value = prev; // a poll re-render must not wipe the user's pick (same rule as the checkboxes)
  }

  const gwSel = $("#capture-gateway");
  if (gwSel) { const prev = gwSel.value || state.activeGateway || ""; gwSel.innerHTML = captureGwOptionsHtml(prev); }
  syncCaptureTarget(); // group picked → hide the gateway select, show "→ <gateway>" instead; "(no group)" → back to it

  const fams = visibleFamilies();
  let html = "", rows = 0, hidden = 0;
  for (const fam of fams) {
    if (rows >= CAPTURE_RENDER_CAP) { hidden += fam.members.length; continue; }
    const first = fam.all.reduce((m, d) => (d.firstSeenUtc < m ? d.firstSeenUtc : m), fam.all[0].firstSeenUtc);
    html += `<tr class="cap-family">
    <td><input type="checkbox" class="cap-gcheck" data-group="${esc(fam.key)}"${state.captureGroupSelected[fam.key] ? " checked" : ""} title="one rule for ${esc(fam.key)} and ALL its subdomains"></td>
    <td class="mono"><strong>${esc(fam.key)}</strong> <span class="dim">×${fam.all.length}</span></td>
    <td class="mono dim">${fam.all.reduce((n, d) => n + d.count, 0)}</td>
    <td class="dim mono">${fmtTime(first)}</td>
    <td class="dim mono">${fmtTime(fam.all[0].lastSeenUtc)}</td>
  </tr>`; // newest member first → its last-seen is the family's
    for (const d of fam.members) {
      if (rows >= CAPTURE_RENDER_CAP) { hidden++; continue; }
      rows++;
      html += `<tr class="cap-member">
    <td><input type="checkbox" class="cap-check" data-domain="${esc(d.domain)}"${state.captureSelected[d.domain] ? " checked" : ""}></td>
    <td class="mono">${esc(d.domain)}</td>
    <td class="mono dim">${d.count}</td>
    <td class="dim mono">${fmtTime(d.firstSeenUtc)}</td>
    <td class="dim mono">${fmtTime(d.lastSeenUtc)}</td>
  </tr>`;
    }
  }
  tbody.innerHTML = html + (hidden ? `<tr><td colspan="5" class="dim">…and ${hidden} more — narrow the filter</td></tr>` : "");

  const empty = $("#capture-empty");
  if (empty) empty.style.display = fams.length ? "none" : "";
  syncCaptureSelectAll();
}

function syncCaptureTarget() { // keeps the two target controls honest with each other on every render and pick change
  const gSel = $("#capture-group"), gwSel = $("#capture-gateway"), note = $("#capture-target-note");
  if (!gSel || !gwSel) return;
  const g = state.exitGroups.find((x) => x.name === (gSel.value || ""));
  gwSel.style.display = g ? "none" : "";
  if (note) {
    note.classList.toggle("hidden", !g);
    if (g) note.textContent = `→ ${gatewayLabel(g.gateway)}`; // the group's ONE gateway — what every new rule will carry
  } else if (!g && gwSel.value === "") gwSel.value = state.activeGateway || ""; // nothing picked yet: prefill like before groups
}

const captureGroupEl = $("#capture-group"); // guarded like every other optional element — the SPA asks, never assumes
if (captureGroupEl) captureGroupEl.addEventListener("change", syncCaptureTarget);

function syncCaptureSelectAll() { // select-all reflects the SHOWN family headers — member boxes are fine-grained picks it never touches
  const all = $("#capture-all");
  if (!all) return;
  const fams = visibleFamilies();
  all.checked = fams.length > 0 && fams.every((fam) => state.captureGroupSelected[fam.key]);
}

const captureFilterEl = $("#capture-filter");
if (captureFilterEl) captureFilterEl.addEventListener("input", renderCapture); // re-render on filter; selection lives in state, so it survives

$("#capture-table").addEventListener("change", (e) => {
  const cb = e.target.closest(".cap-check, .cap-gcheck");
  if (!cb) return;
  const [sel, key] = cb.classList.contains("cap-gcheck") ? [state.captureGroupSelected, cb.dataset.group] : [state.captureSelected, cb.dataset.domain];
  if (cb.checked) sel[key] = true; else delete sel[key]; // no re-render: the box already shows its own state, only select-all needs syncing
  syncCaptureSelectAll();
});

const captureAllEl = $("#capture-all");
if (captureAllEl) captureAllEl.addEventListener("change", () => {
  const on = captureAllEl.checked;
  for (const fam of visibleFamilies()) if (on) state.captureGroupSelected[fam.key] = true; else delete state.captureGroupSelected[fam.key]; // the SHOWN family headers only
  renderCapture();
});

$("#capture-add").onclick = async () => {
  const groupEl = $("#capture-group");
  const groupName = (groupEl && groupEl.value) || ""; // "" = ungrouped rules for the picked gateway, exactly like before groups
  const targetGroup = state.exitGroups.find((g) => g.name === groupName);
  const gateway = targetGroup ? targetGroup.gateway : ($("#capture-gateway").value || "");
  if (!gateway) { toast(targetGroup ? "the group has no exit-node yet — pick one in its row first" : "pick a gateway for the new rules first", true); return; }
  const families = capturedFamilies().filter((fam) => state.captureGroupSelected[fam.key]); // everything selected, not just what the current filter shows
  const chosen = state.capturedDomains.filter((d) => state.captureSelected[d.domain]);
  if (families.length + chosen.length === 0) { toast("select at least one captured domain or family first", true); return; }

  const existing = new Set(state.exitRules.map((r) => r.pattern));
  const familyKeys = new Set(families.map((fam) => fam.key));
  let added = 0, skipped = 0;
  const add = (pattern) => { // every pattern comes from the ONE shared generator — exactly what lands in routing.json
    if (existing.has(pattern)) { skipped++; return; } // already ruled: re-clicking is idempotent, like add-from-capture on the CLI
    appendRuleToGroup({ id: "", pattern, gateway, group: targetGroup ? groupName : null }); // end of its block — table order stays == match priority
    existing.add(pattern); added++;
  };
  for (const fam of families) add(fam.pattern); // ONE parent-domain rule covers the family's whole subdomain tree
  for (const d of chosen) if (familyKeys.has(d.domainGroup)) skipped++; else add(d.suggestedPattern); // a member of a checked family is covered by its family rule
  if (added === 0) { toast(`all ${skipped} selected item(s) already have a rule — nothing to add`); return; }

  renderExitRouting(); // the rows are now in the EXISTING editor…
  const ok = await saveExitNodes(); // …and saved through its ONE path (PUT /api/routing, hot-applied without reconnect)
  if (!ok) return; // keep the selection for a retry — nothing was persisted

  for (const fam of families) { // they are rules now: uncheck on the next render — the family AND every member it covers
    delete state.captureGroupSelected[fam.key];
    for (const d of fam.members) delete state.captureSelected[d.domain];
  }
  for (const d of chosen) delete state.captureSelected[d.domain];
  renderCapture();
  toast(`added ${added} rule(s)${skipped ? `, skipped ${skipped} already covered` : ""}`);
};

$("#capture-clear").onclick = async () => {
  try {
    await api("/api/domains/clear", { method: "POST" }); // empties the live registry AND its disk mirror, no reconnect — a fresh round starts now
    state.capturedDomains = [];
    state.captureSelected = {};
    state.captureGroupSelected = {};
    renderCapture();
    toast("captured domains cleared");
  } catch (e) { toast(e.message, true); }
};

const observeCb = $("#observe-dns");
if (observeCb) observeCb.onchange = async () => {
  try {
    await api("/api/routing", { method: "PUT", body: JSON.stringify({ observeDns: observeCb.checked }) }); // one new optional field on the existing save path — no new endpoint; a live session re-applies its DNS plumbing on the policy swap it causes
    state.observeDns = observeCb.checked;
    toast(observeCb.checked ? "observe-only capture ON — every name this machine resolves is recorded (machine-local only, cleared each connect); a live session picks it up without reconnect" : "observe-only capture off");
  } catch (e) {
    observeCb.checked = !observeCb.checked; // revert the box on failure so it never lies about state
    toast(e.message, true);
  }
};

if (state.token) enter(state.token);
else showGate();
