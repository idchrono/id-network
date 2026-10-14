// The Connection page (old #page-connection): profile picker + connect toggle, the summary/status/DNS lines, the profile
// table with edit/delete, the Exit Node panel and the machine-wide DNS card. All markup ids/classes/hint texts are the
// old index.html's verbatim so the carried-over style.css keeps applying.
import { useEffect, useState } from "react";
import Modal from "../components/Modal";
import { LocalExitOption } from "../components/GatewayOptions";
import { useClient } from "../client";
import type { Profile, StatsFrame, UpdateResponse } from "../types";
import { LOCAL_EXIT, dnsModeLineView, localExitSupported } from "../utils";

const DNS_PRESETS = ["cloudflare", "google", "adguard"];

// Plan mesh-only-mode: the one hint every gated surface shows while the "Full tunnel" box is off.
const MESH_ONLY_HINT = "mesh only — internet, DNS and exit routing are untouched";

export default function ConnectionPage({ hidden }: { hidden: boolean }) {
  const { s, d, api, toast, refreshProfiles, pushSelection, doConnect, selectGateway } = useClient();
  const [modal, setModal] = useState<null | { kind: "profile"; profile?: Profile } | { kind: "import" }>(null);

  const st = s.st;
  const up = st.state === "connected";
  const busy = st.state === "connecting";
  const p = s.profiles.find((x) => x.id === s.activeId) || s.profiles[0]; // app.js's selectedProfile()

  const gateways = st.gateways || [];
  const active = st.activeGateway || null;
  // Plan local-exit-node: the panel is also where you pick "this device" — so it shows even with zero mesh gateways when this OS can do per-destination routing.
  const panelVisible = up && (gateways.length > 0 || localExitSupported(st.platform));
  // Plan mesh-only-mode: the checkbox is the machine-wide SETTING (applies at the next connect); the live session's mode
  // is st.meshOnly — while connected the two can disagree (a mid-session flip), which the modePending note explains.
  const meshOnlySet = !s.fullTunnel;
  const modePending = up && !!st.meshOnly !== meshOnlySet;

  const gwSelectValue = active && (active === LOCAL_EXIT || gateways.some((g) => g.nodeId === active)) ? active : "";
  let gatewayStatus = "";
  if (active === LOCAL_EXIT) {
    // A stale pick from another OS / an older build cannot take effect here, so say so instead of pretending.
    gatewayStatus = localExitSupported(st.platform)
      ? "routing via this device's own internet — only domains sent to a mesh node enter the tunnel"
      : `“this device” exit is not available on ${st.platform?.name || "this OS"} (${(st.platform?.localExitReason || "").trim()}) — traffic follows the mesh default`;
  } else if (active) {
    const gw = gateways.find((g) => g.nodeId === active);
    gatewayStatus = `routing via ${gw ? (gw.name || String(gw.nodeId).slice(0, 8)) : active} (${gw?.overlayIp || "?"})`;
  } else if (gateways.length > 0) {
    gatewayStatus = `auto-selecting from ${gateways.length} exit-node(s)`;
  }

  const dnsLine = dnsModeLineView((s.stats as StatsFrame | null)?.dns);

  const summary = p
    ? `${p.host}:${p.tcpPort} · udp ${p.udpPort}` +
      (st.exitNode ? " · EXIT NODE" : "") +
      // plan mesh-only-mode: keys off the LIVE session's mode (st.meshOnly), NOT the checkbox — a mid-session flip
      // must not change what a connected session displays until reconnect
      (up ? (st.meshOnly ? " · mesh only" : " · full tunnel") : "") +
      (st.overlayIp ? ` · ${st.overlayIp}/${(st.subnet || "").split("/")[1] || 16}` : "")
    : "";
  const statusText = st.status || (up ? "connected" : "idle");
  const statusCls = "status " + (up ? "ok" : String(st.status).startsWith("error") ? "err" : "");

  const onDeleteProfile = async (prof: Profile) => {
    if (!confirm(`delete profile “${prof.name}”?`)) return;
    try {
      await api("/api/profiles/" + prof.id, { method: "DELETE" });
      toast("profile deleted");
      await refreshProfiles();
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  // The "Full tunnel" checkbox (plan mesh-only-mode): optimistic flip, reverted on failure — the same pattern the
  // Routing page's toggleObserveDns uses. Persisted machine-wide via PUT /api/routing { fullTunnel }; a live session
  // keeps the mode it connected with (Android parity, MainActivity._fullTunnelCb: applies at the NEXT connect).
  const toggleFullTunnel = async (on: boolean) => {
    d({ type: "routing-patch", patch: { fullTunnel: on } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ fullTunnel: on }) });
      toast(
        on
          ? "full tunnel on — all traffic through the exit node; applies at the next connect"
          : "mesh only — peers reachable by overlay IP, nothing else on this machine is touched; applies at the next connect",
      );
    } catch (e) {
      d({ type: "routing-patch", patch: { fullTunnel: !on } }); // revert the box on failure so it never lies about state
      toast((e as Error).message, true);
    }
  };

  return (
    <div id="page-connection" className={"single page" + (hidden ? " hidden" : "")}>
      <section className="card-block">
        <div className="net-head">
          <h2>Connection</h2>
          <span className="spacer"></span>
          <button id="import-cfg" className="ghost" onClick={() => setModal({ kind: "import" })}>
            import config
          </button>
          <button id="new-profile" className="primary" onClick={() => setModal({ kind: "profile" })}>
            + new profile
          </button>
        </div>
        <div className="conn-row">
          <select
            id="profile-select"
            title="profile"
            value={s.activeId ?? ""}
            onChange={(e) => {
              d({ type: "active-id", id: e.target.value });
              pushSelection(e.target.value); // persist the selection so a reopened window restores it
            }}
          >
            {s.profiles.map((prof) => (
              <option key={prof.id} value={prof.id}>
                {prof.name}
              </option>
            ))}
          </select>
          <button
            id="toggle"
            className={"primary big" + (up || busy ? " active" : "")}
            disabled={busy && !up}
            onClick={() => {
              if (st.state === "connected") api("/api/disconnect", { method: "POST" }).catch((e) => toast((e as Error).message, true));
              else void doConnect();
            }}
          >
            {up ? "Disconnect" : busy ? "Connecting…" : "Connect"}
          </button>
          {/* plan mesh-only-mode: label text is the Android checkbox's verbatim (MainActivity.cs:59) */}
          <label htmlFor="full-tunnel-cb" title="machine-wide, stored in routing.json — applies at the next connect">
            <input
              id="full-tunnel-cb"
              type="checkbox"
              checked={s.fullTunnel}
              onChange={(e) => void toggleFullTunnel(e.target.checked)}
            />{" "}
            Full tunnel (all traffic through the exit node)
          </label>
        </div>

        <p id="summary" className="dim mono">
          {summary}
        </p>
        <p id="status" className={statusCls}>
          {statusText}
        </p>
        <p
          id="dns-mode-line"
          className={"dim mono" + (dnsLine ? "" : " hidden")}
          style={dnsLine?.warn ? { color: "var(--warn)" } : undefined}
        >
          {dnsLine?.text || ""}
        </p>
        {modePending && (
          // plan mesh-only-mode: connected and the checkbox disagrees with the live session's mode
          <p id="mode-pending-note" className="dim hint">
            the “Full tunnel” choice changed mid-session — the live session keeps the mode it connected with; the new
            mode applies at the next connect
          </p>
        )}
        <table id="profiles">
          <thead>
            <tr>
              <th>name</th>
              <th>server</th>
              <th>flags</th>
              <th>identity</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {s.profiles.map((prof) => (
              <tr key={prof.id} className={prof.id === s.activeId ? "active-prof" : undefined}>
                <td className="name">{prof.name}</td>
                <td className="mono">
                  {prof.host}:{prof.tcpPort}
                </td>
                <td>{prof.network ? <span className="badge">{prof.network}</span> : null}</td>
                <td>{prof.nodeKeyHex ? <span className="badge key">device key</span> : <span className="badge">no key</span>}</td>
                <td className="row-actions">
                  <button onClick={() => setModal({ kind: "profile", profile: prof })}>edit</button>{" "}
                  <button className="danger" onClick={() => void onDeleteProfile(prof)}>
                    delete
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
        <p className="dim hint">
          "import config" takes the one-time JSON the server's web UI generates (Add device) — it carries the device key +
          network PSK, so nothing else to distribute.
        </p>
      </section>

      {/* plan mesh-only-mode: while the setting is off the panel hides (same display:none technique as panelVisible)
          with the dim hint in its place — the stored exit-node pick is untouched */}
      <section className="card-block" id="gateway-panel" style={panelVisible && !meshOnlySet ? undefined : { display: "none" }}>
        <h2>Exit Node</h2>
        <div className="net-head">
          <span className="dim">
            Select which exit-node to route traffic through — or this device itself (own internet). Per-domain rules take
            precedence; unmatched traffic follows this pick
          </span>
          <span className="spacer"></span>
        </div>
        <div className="conn-row">
          <select
            id="gateway-select"
            title="exit node"
            value={gwSelectValue}
            onChange={(e) => {
              const nodeIdHex = e.target.value || null;
              void selectGateway(nodeIdHex); // the server accepts the "local" sentinel without a gateway check (plan local-exit-node)
            }}
          >
            <option value="">auto (first available)</option>
            <LocalExitOption platform={st.platform} />
            {gateways.map((g) => (
              <option key={g.nodeId} value={g.nodeId}>
                {g.name || g.nodeId?.slice(0, 8) || g.nodeId} ({g.overlayIp || ""})
              </option>
            ))}
          </select>
        </div>
        <p id="gateway-status" className="dim mono">
          {gatewayStatus}
        </p>
        <p id="gateways-empty" className="dim" style={gateways.length ? { display: "none" } : undefined}>
          no exit-nodes in the mesh right now — traffic can still go out via this device's own internet.
        </p>
      </section>
      {meshOnlySet && <p className="dim hint">{MESH_ONLY_HINT}</p>}

      <DnsCard meshOnly={meshOnlySet} />

      <UpdatesCard />

      {modal?.kind === "profile" && <ProfileModal existing={modal.profile} onClose={() => setModal(null)} />}
      {modal?.kind === "import" && <ImportModal onClose={() => setModal(null)} />}
    </div>
  );
}

// The Connection page's DNS card (plan client-dns-modes; still stored via /api/routing): machine-wide DNS egress.
// Form values are page-local drafts — synced from the store whenever it was re-fetched (routingRev), exactly the moments
// app.js called renderDnsSettings(); a failed save leaves the draft untouched. While mesh-only is set (plan
// mesh-only-mode) the card hides with the dim hint — the control ids stay in the DOM and the stored mode/provider are
// untouched (no auto-clear); a mesh-only session never redirects DNS anyway.
function DnsCard({ meshOnly }: { meshOnly: boolean }) {
  const { s, d, api, toast } = useClient();

  const presetOf = (provider: string) => (DNS_PRESETS.includes(String(provider || "cloudflare").toLowerCase()) ? String(provider).toLowerCase() : "custom");
  const customOf = (provider: string) => (presetOf(provider) === "custom" ? String(provider || "") : "");

  const [mode, setMode] = useState(s.dnsMode);
  const [preset, setPreset] = useState(() => presetOf(s.dohProvider || "cloudflare"));
  const [customUrl, setCustomUrl] = useState(() => customOf(s.dohProvider || "cloudflare"));

  useEffect(() => {
    // re-sync after any server-truth refresh (entry, exit-nodes save, profile ops) — keyed on routingRev only, on purpose
    setMode(s.dnsMode);
    setPreset(presetOf(s.dohProvider || "cloudflare"));
    setCustomUrl(customOf(s.dohProvider || "cloudflare"));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  const save = async () => {
    const provider = preset === "custom" ? customUrl.trim() : preset;
    try {
      // the server validates mode + provider — an invalid pair is a 400 with its reason, nothing saved
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ dnsMode: mode, dohProvider: provider }) });
      d({ type: "routing-patch", patch: { dnsMode: mode, dohProvider: provider } });
      toast("DNS settings saved — applied at the next connect");
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  return (
    <>
      <section className="card-block" style={meshOnly ? { display: "none" } : undefined}>
        <h2>DNS</h2>
        <div className="net-head">
          <span className="dim">
            Where foreign-name lookups go while connected — one machine-wide choice for every profile (<code>*.idnet</code>{" "}
            always resolves from the mesh)
          </span>
          <span className="spacer"></span>
          <button id="save-dns" className="primary" onClick={() => void save()}>
            save
          </button>
        </div>
        <div className="field">
          <label>DNS for foreign names</label>
          <select id="dns-mode" value={mode} onChange={(e) => setMode(e.target.value)}>
            <option value="direct-doh">DoH, direct — from this machine's own connection (default)</option>
            <option value="tunnel-doh">DoH through the mesh — leaves from the exit gateway</option>
            <option value="gateway">Served by the exit gateway (DNS rides the tunnel)</option>
          </select>
        </div>
        <div className="field" id="dns-provider-box" style={mode === "gateway" ? { display: "none" } : undefined}>
          {/* gateway mode has no provider choice */}
          <label>DoH provider</label>
          <select id="dns-provider" value={preset} onChange={(e) => setPreset(e.target.value)}>
            <option value="cloudflare">cloudflare</option>
            <option value="google">google</option>
            <option value="adguard">adguard</option>
            <option value="custom">custom URL…</option>
          </select>
          <input
            id="dns-provider-url"
            className={preset === "custom" ? undefined : "hidden"}
            placeholder="https://dns.example/dns-query"
            spellCheck="false"
            style={{ marginTop: 6 }}
            value={customUrl}
            onChange={(e) => setCustomUrl(e.target.value)}
          />
        </div>
        <p className="dim hint">
          Machine-local (<code>~/.config/idnet/routing.json</code>) and applied at connect time — a live session keeps the
          mode it connected with, so reconnect after saving. Not per profile: DNS egress shapes every connection this device
          makes. Direct DoH: lookups are attributed to this machine's IP at the provider; your ISP only sees TLS to it.
          Gateway: the pre-DoH path (needs a Dns-capable exit node).
        </p>
      </section>
      {meshOnly && <p className="dim hint">{MESH_ONLY_HINT}</p>}
    </>
  );
}

// The Connection page's Updates card (plan client-auto-update): mirrors GET /api/update — this build's stamp, the
// server's latest announced one, and a state line. Update runs POST /api/update/run (download → verify against the
// authenticated announcement hash → replace + restart) and is enabled only while an offer stands; result/error via toast.
// The auto-update checkbox persists via POST /api/update/settings — it writes ONLY update-settings.json; a CLI/env
// override (--auto-update / IDNET_AUTO_UPDATE, service installs) still wins at runtime, so the poll may show a value
// different from the last flip while one stands (documented precedence: flag > env > file).
function UpdatesCard() {
  const { api, toast } = useClient();
  const [u, setU] = useState<UpdateResponse | null>(null);
  const [busy, setBusy] = useState(false);
  const [savingAuto, setSavingAuto] = useState(false);

  useEffect(() => {
    // the announcement arrives with registration — poll while open (silent like the access-rules poll), plus a refetch after every run
    let dead = false;
    const pull = () => api<UpdateResponse>("/api/update").then((d) => !dead && setU(d)).catch(() => {});
    void pull();
    const t = setInterval(pull, 10000);
    return () => {
      dead = true;
      clearInterval(t);
    };
  }, [api]);

  const setAuto = async (on: boolean) => {
    setSavingAuto(true);
    try {
      await api("/api/update/settings", { method: "POST", body: JSON.stringify({ autoUpdate: on }) }); // persists the file; the poll keeps the displayed value honest vs any CLI/env override
      void api<UpdateResponse>("/api/update").then(setU).catch(() => {});
    } catch (e) {
      toast((e as Error).message, true);
    } finally {
      setSavingAuto(false);
    }
  };

  const runUpdate = async () => {
    setBusy(true);
    toast(`applying update v${u?.version || "?"} — downloading and verifying…`);
    try {
      await api("/api/update/run", { method: "POST" }); // on a real install this process restarts; the UI reconnects to the new build
      toast(`update applied — restarting into v${u?.version || ""}`.trim());
    } catch (e) {
      toast((e as Error).message, true); // the server's actionable error verbatim (hash mismatch, unwritable path, …)
      void api<UpdateResponse>("/api/update").then(setU).catch(() => {}); // show the failed state line right away
    } finally {
      setBusy(false);
    }
  };

  const available = u?.state === "update-available";
  let stateLine = "";
  if (u) {
    stateLine =
      u.state === "update-available" ? `update available — v${u.version}` : u.state === "error" ? u.error || "the last update run failed" : "up to date";
  }

  return (
    <section className="card-block" id="updates-card">
      <h2>Updates</h2>
      <div className="net-head">
        <span className="dim mono">
          this build v{u?.currentVersion || "?"} · server latest {u?.latestVersion ? "v" + u.latestVersion : "unknown"}
        </span>
        <span className="spacer"></span>
        <button id="run-update" className="primary" disabled={!available || busy} onClick={() => void runUpdate()}>
          {busy ? "updating…" : "update"}
        </button>
      </div>
      <p id="update-state" className={"mono" + (u?.state === "error" ? "" : " dim")} style={u?.state === "error" ? { color: "var(--warn)" } : undefined}>
        {stateLine}
      </p>
      <label htmlFor="auto-update-toggle">
        <input
          id="auto-update-toggle"
          type="checkbox"
          checked={!!u?.autoUpdate}
          disabled={!u || savingAuto}
          onChange={(e) => void setAuto(e.target.checked)}
        />{" "}
        auto-update — apply new versions without asking (off by default; --auto-update / IDNET_AUTO_UPDATE override this file)
      </label>
      <p className="dim hint">
        Updates are announced over the authenticated control channel and downloaded from the server's public /downloads endpoint; every artifact is verified against its announcement SHA-256 before it replaces this binary, then the client restarts itself.
      </p>
    </section>
  );
}

// The new/edit profile modal (app.js's openProfileModal). An imported profile (nodeKeyHex) keeps its stored PSK — the
// field shows "(imported — unchanged)" and the original pskHex is re-sent untouched.
function ProfileModal({ existing, onClose }: { existing?: Profile; onClose: () => void }) {
  const { api, d, toast, refreshProfiles, pushSelection } = useClient();
  const p = existing || { name: "", host: "", tcpPort: 7443, udpPort: 7443, pskHex: "" };
  const [name, setName] = useState(p.name);
  const [host, setHost] = useState(p.host);
  const [tcp, setTcp] = useState(String(p.tcpPort));
  const [udp, setUdp] = useState(String(p.udpPort));
  const [psk, setPsk] = useState(p.pskHex || "");
  const [err, setErr] = useState("");

  const save = async () => {
    const body = {
      name: name.trim(),
      host: host.trim(),
      tcpPort: parseInt(tcp, 10),
      udpPort: parseInt(udp, 10),
      pskHex: existing && existing.nodeKeyHex ? existing.pskHex : psk.trim(),
      stealth: true,
    };
    try {
      const saved = (
        existing
          ? await api<{ profile: Profile }>("/api/profiles/" + existing.id, { method: "PUT", body: JSON.stringify(body) })
          : await api<{ profile: Profile }>("/api/profiles", { method: "POST", body: JSON.stringify(body) })
      ).profile;
      onClose();
      const editedActive = !!(existing && saved.id === existing.id); // editing a profile selects it
      if (editedActive) d({ type: "active-id", id: saved.id });
      const r = await refreshProfiles();
      pushSelection(editedActive ? saved.id : r.activeId);
      toast(`profile “${saved.name}” saved`);
    } catch (e) {
      setErr((e as Error).message);
    }
  };

  return (
    <Modal onClose={onClose}>
      <h2>{existing ? "Edit profile" : "New profile"}</h2>
      <div className="field">
        <label>name</label>
        <input id="f-name" value={name} onChange={(e) => setName(e.target.value)} />
      </div>
      <div className="field">
        <label>
          server host <span className="dim">(IPv4 or DNS name)</span>
        </label>
        <input id="f-host" value={host} onChange={(e) => setHost(e.target.value)} />
      </div>
      <div className="field" style={{ display: "flex", gap: 10 }}>
        <div style={{ flex: 1 }}>
          <label>tcp port</label>
          <input id="f-tcp" type="number" value={tcp} onChange={(e) => setTcp(e.target.value)} />
        </div>
        <div style={{ flex: 1 }}>
          <label>udp port</label>
          <input id="f-udp" type="number" value={udp} onChange={(e) => setUdp(e.target.value)} />
        </div>
      </div>
      <div className="field">
        <label>
          network PSK <span className="dim">(hex — from the server or an imported config)</span>
        </label>
        <input
          id="f-psk"
          value={psk}
          placeholder={existing && existing.nodeKeyHex ? "(imported — unchanged)" : ""}
          onChange={(e) => setPsk(e.target.value)}
        />
      </div>
      <p className="dim hint">
        A profile is a saved SERVER configuration. DNS egress and local subnets are machine-wide settings on the Routing
        page, not per profile.
      </p>
      <div className="btns">
        <button id="m-save" className="primary" onClick={() => void save()}>
          save
        </button>
        <button id="m-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="m-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}

// The import modal (app.js's openImportModal): a one-time join link (the credential — fetching it BURNS it) or the raw
// config JSON fallback (textarea or a .json file picker).
function ImportModal({ onClose }: { onClose: () => void }) {
  const { api, d, toast, refreshProfiles } = useClient();
  const [link, setLink] = useState("");
  const [json, setJson] = useState("");
  const [err, setErr] = useState("");

  const ok = async () => {
    const l = link.trim();
    const text = json.trim();
    setErr("");
    if (!l && !text) {
      setErr("paste the one-time link (or a config JSON) first");
      return;
    }
    try {
      let profile: Profile;
      if (l) {
        // the link is the credential — the client fetches the config from the server (single-use: this burns it)
        ({ profile } = await api<{ profile: Profile }>("/api/import-link", { method: "POST", body: JSON.stringify({ url: l }) }));
      } else {
        // the body IS the config JSON (the credential) — no wrapper
        ({ profile } = await api<{ profile: Profile }>("/api/import", { method: "POST", body: text }));
      }
      onClose();
      await refreshProfiles();
      d({ type: "active-id", id: profile.id });
      toast(`imported “${profile.name}” — select it and press Connect`);
    } catch (e) {
      setErr((e as Error).message);
    }
  };

  return (
    <Modal onClose={onClose}>
      <h2>Import device</h2>
      <p className="dim">
        Paste the one-time join link from the server's web ui (Add device → copy link), or scan its QR on this machine's
        browser.
      </p>
      <div className="field">
        <input id="i-link" placeholder="http://server:8787/join/…" spellCheck="false" value={link} onChange={(e) => setLink(e.target.value)} />
      </div>
      <details>
        <summary className="dim">or paste a config JSON (fallback)</summary>
        <p className="dim">
          For old servers, offline hand-off or headless channels: the raw config JSON — the "Download .json" of the join
          page, or a saved file.
        </p>
        <textarea
          id="i-json"
          placeholder='{"server": "…", "pskHex": "…", "nodeKeyHex": "…"}'
          value={json}
          onChange={(e) => setJson(e.target.value)}
        ></textarea>
        <div className="field">
          <input
            id="i-file"
            type="file"
            accept=".json,application/json"
            onChange={async (e) => {
              const f = e.target.files?.[0];
              if (f) setJson(await f.text());
            }}
          />
        </div>
      </details>
      <div className="btns">
        <button id="i-ok" className="primary" onClick={() => void ok()}>
          import
        </button>
        <button id="i-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="i-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}
