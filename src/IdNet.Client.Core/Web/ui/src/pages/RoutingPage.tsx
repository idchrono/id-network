// The Routing page (old #page-routing): local subnets, advertised LANs (plan exit-node-lan-access), the per-domain
// exit-node rule editor with groups (plan exit-node-rule-groups) + the DNS-observation panel, and the captured-domains
// working surface (plan exit-node-domain-capture / captured-domains-grouping). Text-input drafts are page-local and
// re-sync from the store on routingRev — exactly the moments app.js re-rendered them from state.
import { useEffect, useState, type ReactNode } from "react";
import Modal from "../components/Modal";
import { LocalExitOption, gatewayOptions } from "../components/GatewayOptions";
import { useClient } from "../client";
import type { ExitGroup, RoutingResponse } from "../types";
import {
  CAPTURE_RENDER_CAP,
  LOCAL_EXIT,
  dnsObsView,
  firstEnabledGw,
  fmtTime,
  gatewayLabel,
  nextUid,
  visibleFamilies,
} from "../utils";

export default function RoutingPage({ hidden }: { hidden: boolean }) {
  const { s, d, api, toast, saveExitNodes, addSelectedToRules } = useClient();

  // Page-local drafts (vanilla kept them in the DOM): re-sync only when the store was re-fetched from the server.
  const [subnetsDraft, setSubnetsDraft] = useState(() => s.localSubnets.join(", "));
  const [advertisedDraft, setAdvertisedDraft] = useState(() => s.advertisedSubnets.join(", "));
  useEffect(() => {
    setSubnetsDraft(s.localSubnets.join(", "));
    setAdvertisedDraft(s.advertisedSubnets.join(", "));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  // Capture section local UI state — survives polls and page switches (the page stays mounted, just .hidden).
  const [filter, setFilter] = useState("");
  const [capGroup, setCapGroup] = useState("");
  const [capGw, setCapGw] = useState("");
  const [showNewGroup, setShowNewGroup] = useState(false);

  const st = s.st;
  const gateways = st.gateways || [];
  // Plan mesh-only-mode: while the Connection page's "Full tunnel" box is off, everything exit-routing/DNS-observation
  // is inert — the engine ignores the default, the rules and the observation wish. The controls disable (with the dim
  // hint below) but NO stored value is dropped: flipping the box back on restores exactly what was configured.
  const meshOnly = !s.fullTunnel;

  // A deleted group's pick must not linger in the target selector (vanilla rebuilt the options and kept prev only if present).
  const capGroupExists = !capGroup || s.exitGroups.some((g) => g.name === capGroup);
  useEffect(() => {
    if (!capGroupExists) setCapGroup("");
  }, [capGroupExists]);

  // syncCaptureTarget's prefill: nothing picked yet → the live Connection-page choice, exactly like before groups.
  const targetGroup = capGroup ? s.exitGroups.find((g) => g.name === capGroup) : undefined;
  useEffect(() => {
    if (!targetGroup && capGw === "") setCapGw(st.activeGateway || "");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [capGroup, capGw, st.activeGateway]);

  const saveLocalSubnets = async () => {
    const list = subnetsDraft.split(",").map((x) => x.trim()).filter(Boolean);
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ localSubnets: list }) });
      d({ type: "routing-patch", patch: { localSubnets: list } });
      toast("local subnets saved");
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  const saveAdvertised = async () => {
    const list = advertisedDraft.split(",").map((x) => x.trim()).filter(Boolean);
    try {
      // the server validates each CIDR — a bad one is a 400 with its reason, nothing saved
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ advertisedSubnets: list }) });
      const data = await api<RoutingResponse>("/api/routing");
      // re-read: entries come back in canonical form ("192.168.50.7/24" → "192.168.50.0/24") and deduped —
      // and ONLY this field is re-synced; other drafts stay untouched, like app.js's renderAdvertisedSubnets().
      const canon = data.advertisedSubnets || [];
      d({ type: "routing-patch", patch: { advertisedSubnets: canon } });
      setAdvertisedDraft(canon.join(", "));
      toast("advertised LANs saved — peers pick them up at the next re-registration"); // captured into Register on (re)connect, not pushed live in v1
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  // The master switch applies immediately on its own (one click flips the feature live — rules are kept but ignored when off).
  const toggleExitEnabled = async (on: boolean) => {
    d({ type: "routing-patch", patch: { exitEnabled: on } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ exitRulesEnabled: on }) });
      toast(on ? "per-domain exit routing enabled" : "per-domain exit routing disabled — rules are kept but ignored");
    } catch (e) {
      d({ type: "routing-patch", patch: { exitEnabled: !on } }); // revert the box on failure so it never lies about state
      toast((e as Error).message, true);
    }
  };

  const deleteGroup = (g: ExitGroup) => {
    const members = s.exitRules.filter((r) => r.group === g.name);
    if (members.length && !confirm(`delete group “${g.name}”? its ${members.length} rule(s) will be kept as ungrouped`)) return;
    d({ type: "delete-group", uid: g.uid });
  };

  const clearCaptured = async () => {
    try {
      await api("/api/domains/clear", { method: "POST" }); // empties the live registry AND its disk mirror, no reconnect — a fresh round starts now
      d({ type: "capture-clear" });
      toast("captured domains cleared");
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  // The capture flag (plan exit-node-domain-capture): one optional field on the existing routing save path — a live
  // session re-applies its DNS plumbing on the policy swap it causes. Optimistic flip, reverted on failure.
  const toggleObserveDns = async (on: boolean) => {
    d({ type: "routing-patch", patch: { observeDns: on } });
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ observeDns: on }) });
      toast(
        on
          ? "observe-only capture ON — every name this machine resolves is recorded (machine-local only, cleared each connect); a live session picks it up without reconnect"
          : "observe-only capture off",
      );
    } catch (e) {
      d({ type: "routing-patch", patch: { observeDns: !on } }); // revert the box on failure so it never lies about state
      toast((e as Error).message, true);
    }
  };

  const gwOpts = gatewayOptions(gateways, s.exitRules, s.exitDefault);
  const defaultId = st.activeGateway || s.exitDefault;
  const obs = dnsObsView(s.stats?.dns, s.observeDns, s.exitRules.length);
  const now = Date.now(); // newest first; the ring is capped server-side at IpDomainMap.RecentLimit
  const recentText = obs
    ? (s.stats?.dns?.recent || [])
        .slice(0, 5)
        .map((r) => {
          const age = Math.max(0, Math.round((now - new Date(r.atUtc).getTime()) / 1000));
          return `${r.domain} → ${r.firstIp} · ${age}s ago`;
        })
        .join("\n") || "(no observations yet)"
    : "";
  const capCount = s.stats?.dns?.capturedDomainCount || 0;

  const fams = visibleFamilies(s.capturedDomains, filter);
  const allShownSelected = fams.length > 0 && fams.every(({ fam }) => s.captureGroupSelected[fam.key]);

  // One walk over the canonical order (group blocks in file order, ungrouped last): each header row is immediately
  // followed by its members' rows — so what you see top-to-bottom IS the match priority a save writes back. i indexes
  // s.exitRules; header rows are not rules and never advance it.
  const ruleRows: ReactNode[] = [];
  {
    let i = 0;
    const ruleRow = (idx: number, via: ExitGroup | null): ReactNode => {
      const r = s.exitRules[idx];
      return (
        <tr key={"r" + idx}>
          <td>
            <input
              className="er-pattern mono"
              value={r.pattern}
              placeholder="example\.ru|mail\."
              spellCheck="false"
              disabled={meshOnly}
              onChange={(e) => d({ type: "update-exit-rule", i: idx, patch: { pattern: e.target.value } })}
            />
          </td>
          {via ? (
            <td className="dim er-gw-mirror">via {gatewayLabel(via.gateway, gateways)}</td>
          ) : (
            <td>
              <select
                className="er-gateway"
                value={r.gateway}
                disabled={meshOnly}
                onChange={(e) => d({ type: "update-exit-rule", i: idx, patch: { gateway: e.target.value } })}
              >
                <LocalExitOption platform={st.platform} />
                {gwOpts.map((o) => (
                  <option key={o.id} value={o.id}>
                    {o.label}
                  </option>
                ))}
              </select>
            </td>
          )}
          <td className="row-actions">
            <button className="danger" disabled={meshOnly} onClick={() => d({ type: "delete-exit-rule", i: idx })}>
              delete
            </button>
          </td>
        </tr>
      );
    };
    for (const g of s.exitGroups) {
      ruleRows.push(
        <GroupHeaderRow key={g.uid} g={g} gwOpts={gwOpts} onDelete={() => deleteGroup(g)} />,
      );
      while (i < s.exitRules.length && String(s.exitRules[i].group || "").toLowerCase() === g.name.toLowerCase()) {
        ruleRows.push(ruleRow(i, g)); // this block's members, contiguous by construction
        i++;
      }
    }
    for (; i < s.exitRules.length; i++) ruleRows.push(ruleRow(i, null)); // the ungrouped tail — exactly where "+ add rule" appends
  }

  const captureRows: ReactNode[] = [];
  {
    let rows = 0;
    let hiddenCount = 0;
    for (const { fam, shown } of fams) {
      if (rows >= CAPTURE_RENDER_CAP) {
        hiddenCount += shown.length; // a pathological round can hold up to 10k names — never build that many rows at once
        continue;
      }
      const first = fam.members.reduce((m, dd) => (dd.firstSeenUtc < m ? dd.firstSeenUtc : m), fam.members[0].firstSeenUtc);
      captureRows.push(
        <tr className="cap-family" key={"f" + fam.key}>
          <td>
            <input
              type="checkbox"
              className="cap-gcheck"
              checked={!!s.captureGroupSelected[fam.key]}
              title={`one rule for ${fam.key} and ALL its subdomains`}
              onChange={(e) => d({ type: "capture-toggle", familyKey: fam.key, on: e.target.checked })}
            />
          </td>
          <td className="mono">
            <strong>{fam.key}</strong> <span className="dim">×{fam.members.length}</span>
          </td>
          <td className="mono dim">{fam.members.reduce((n, dd) => n + dd.count, 0)}</td>
          <td className="dim mono">{fmtTime(first)}</td>
          <td className="dim mono">{fmtTime(fam.members[0].lastSeenUtc)}</td>
        </tr>,
      );
      for (const dd of shown) {
        if (rows >= CAPTURE_RENDER_CAP) {
          hiddenCount++;
          continue;
        }
        rows++;
        captureRows.push(
          <tr className="cap-member" key={"m" + dd.domain}>
            <td>
              <input
                type="checkbox"
                className="cap-check"
                checked={!!s.captureSelected[dd.domain]}
                onChange={(e) => d({ type: "capture-toggle", domain: dd.domain, on: e.target.checked })}
              />
            </td>
            <td className="mono">{dd.domain}</td>
            <td className="mono dim">{dd.count}</td>
            <td className="dim mono">{fmtTime(dd.firstSeenUtc)}</td>
            <td className="dim mono">{fmtTime(dd.lastSeenUtc)}</td>
          </tr>,
        );
      }
    }
    if (hiddenCount)
      captureRows.push(
        <tr key="more">
          <td colSpan={5} className="dim">
            …and {hiddenCount} more — narrow the filter
          </td>
        </tr>,
      );
  }

  return (
    <div id="page-routing" className={"single page" + (hidden ? " hidden" : "")}>
      <section className="card-block">
        <h2>Local subnets</h2>
        <div className="net-head">
          <span className="dim">CIDRs that stay on the physical interface — LAN bypass in full-tunnel mode</span>
          <span className="spacer"></span>
          <button id="save-local-subnets" className="primary" onClick={() => void saveLocalSubnets()}>
            save
          </button>
        </div>
        <input
          id="local-subnets"
          placeholder="192.168.1.0/24, 10.0.0.0/8"
          spellCheck="false"
          value={subnetsDraft}
          onChange={(e) => setSubnetsDraft(e.target.value)}
        />
        <p className="dim hint">
          Comma-separated CIDRs (your LAN, printer, NAS…). Traffic to these destinations never enters the tunnel — it
          stays on this machine's physical interface even in full-tunnel mode. Stored locally (
          <code>~/.config/idnet/routing.json</code>) and applied at connect time.
        </p>
      </section>

      <section id="advertised-lans-card" className={"card-block" + (st.exitNode ? "" : " hidden")}>
        {/* a non-exit device never advertises — don't offer the field at all */}
        <h2>Advertised LANs</h2>
        <div className="net-head">
          <span className="dim">
            CIDRs this device's exit node can reach — other mesh devices route to them through here (plan:
            exit-node-lan-access)
          </span>
          <span className="spacer"></span>
          <button id="save-advertised-subnets" className="primary" onClick={() => void saveAdvertised()}>
            save
          </button>
        </div>
        <input
          id="advertised-subnets"
          placeholder="192.168.50.0/24, 10.10.0.0/16"
          spellCheck="false"
          value={advertisedDraft}
          onChange={(e) => setAdvertisedDraft(e.target.value)}
        />
        <p className="dim hint">
          Comma-separated CIDRs of the physical networks behind this machine (its LAN, a second NIC's network…). While
          this device runs as an exit node they are announced in the mesh directory at registration, and peers send
          traffic for those subnets here — longest prefix wins when several gateways advertise. A change takes effect on
          the next re-registration; stored locally (<code>~/.config/idnet/routing.json</code>). Hosts inside them must be
          addressed by IP (their DNS names do not resolve through the mesh in v1).
        </p>
      </section>

      <section className="card-block">
        <h2>Exit nodes</h2>
        <div className="net-head">
          <span className="dim">
            Per-domain exit-node routing — regex rules + default (first matching rule wins; rules apply even while a node
            is selected on the Connection page)
          </span>
          <span className="spacer"></span>
          <button id="new-group" className="ghost" disabled={meshOnly} onClick={() => setShowNewGroup(true)}>
            + new group
          </button>
          <button id="add-exit-rule" className="ghost" disabled={meshOnly} onClick={() => d({ type: "add-exit-rule" })}>
            + add rule
          </button>
          <button id="save-exit-nodes" className="primary" disabled={meshOnly} onClick={() => void saveExitNodes()}>
            save
          </button>
        </div>

        {meshOnly && (
          <p className="dim hint">
            mesh only — per-domain exit routing, groups and DNS observation are ignored while “Full tunnel” is off (the
            Connection page); rules are kept, not applied
          </p>
        )}

        <label style={{ display: "flex", gap: 8, alignItems: "center", marginBottom: 12 }}>
          <input
            type="checkbox"
            id="exit-enabled"
            checked={s.exitEnabled}
            disabled={meshOnly}
            onChange={(e) => void toggleExitEnabled(e.target.checked)}
          />{" "}
          per-domain exit routing{" "}
          <span className="dim">(off = rules are kept but ignored, no DNS observation — applies immediately)</span>
        </label>

        <label htmlFor="exit-default" className="dim">
          default exit-node <span>(follows your pick on the Connection page — stored here when you save)</span>
        </label>
        <input
          id="exit-default"
          readOnly
          placeholder="(auto-pick)"
          spellCheck="false"
          value={defaultId ? gatewayLabel(defaultId, gateways) : ""}
          title={
            !defaultId
              ? "no exit-node selected on the Connection page — unmatched traffic auto-picks"
              : defaultId === LOCAL_EXIT
                ? "this device's own internet (local exit node)"
                : `node ${defaultId}`
          }
        />

        <table id="exit-rules">
          <thead>
            <tr>
              <th style={{ width: "42%" }}>pattern (regex, case-insensitive)</th>
              <th>gateway</th>
              <th></th>
            </tr>
          </thead>
          <tbody>{ruleRows}</tbody>
        </table>
        <p id="exit-rules-empty" className="dim" style={s.exitRules.length ? { display: "none" } : undefined}>
          no rules — all traffic uses the default.
        </p>

        <div
          id="dns-obs"
          className={obs ? undefined : "hidden"}
          style={{ marginTop: 12, padding: "10px 12px", border: "1px solid var(--line,#3a3f4b)", borderRadius: 8, fontSize: 13 }}
        >
          <div>
            <span
              id="dns-obs-dot"
              style={{ display: "inline-block", width: 8, height: 8, borderRadius: "50%", background: obs?.color }}
            ></span>{" "}
            <strong id="dns-obs-head">{obs?.head}</strong>
          </div>
          <div className="dim mono" id="dns-obs-counters">
            {obs?.counters}
          </div>
          <div className="mono dim" id="dns-obs-recent" style={{ marginTop: 6, whiteSpace: "pre-line" }}>
            {recentText}
          </div>
        </div>

        <div
          id="capture"
          style={{ marginTop: 12, padding: "10px 12px", border: "1px solid var(--line,#3a3f4b)", borderRadius: 8, fontSize: 13 }}
        >
          <div className="net-head">
            <strong>Captured domains</strong>
            <span id="capture-count" className={"badge key" + (capCount > 0 ? "" : " hidden")}>
              {String(capCount)}
            </span>
            <span className="spacer"></span>
            <button id="capture-clear" className="ghost" onClick={() => void clearCaptured()}>
              clear list
            </button>
          </div>

          <label style={{ display: "flex", gap: 8, alignItems: "center", marginBottom: 10 }}>
            <input
              type="checkbox"
              id="observe-dns"
              checked={s.observeDns}
              disabled={meshOnly}
              onChange={(e) => void toggleObserveDns(e.target.checked)}
            />{" "}
            observe-only capture{" "}
            <span className="dim">
              (no rules needed — records every name this machine resolves while connected, so a fresh device can start
              capturing before it has anything to rule)
            </span>
          </label>

          <div style={{ display: "flex", gap: 8, marginBottom: 8, alignItems: "center" }}>
            <input
              id="capture-filter"
              placeholder="filter…"
              spellCheck="false"
              style={{ flex: 1 }}
              value={filter}
              onChange={(e) => setFilter(e.target.value)}
            />
            <select id="capture-group" title="target rule group for the new rules" value={capGroup} onChange={(e) => setCapGroup(e.target.value)}>
              <option value="">(no group)</option>
              {s.exitGroups.map((g) => (
                <option key={g.uid} value={g.name}>
                  {g.name}
                </option>
              ))}
            </select>
            <span id="capture-target-note" className={"dim mono" + (targetGroup ? "" : " hidden")}>
              {targetGroup ? `→ ${gatewayLabel(targetGroup.gateway, gateways)}` : ""}
            </span>
            <select
              id="capture-gateway"
              title="gateway for the new ungrouped rules"
              style={targetGroup ? { display: "none" } : undefined}
              value={capGw || firstEnabledGw(st.platform, gateways)}
              onChange={(e) => setCapGw(e.target.value)}
            >
              <LocalExitOption platform={st.platform} />
              {gateways.map((g) => (
                <option key={g.nodeId} value={g.nodeId}>
                  {g.name || g.nodeId?.slice(0, 8)}
                </option>
              ))}
            </select>
            <button
              id="capture-add"
              className="primary"
              disabled={meshOnly} // plan mesh-only-mode: it writes + saves rules — the editor is inert while mesh-only
              onClick={() => void addSelectedToRules({ groupName: capGroup, gateway: capGw })}
            >
              add selected to rules
            </button>
          </div>

          <table id="capture-table">
            <thead>
              <tr>
                <th style={{ width: 24 }}>
                  <input
                    type="checkbox"
                    id="capture-all"
                    title="select all shown families"
                    checked={allShownSelected}
                    onChange={(e) =>
                      d({ type: "capture-set-families", keys: fams.map(({ fam }) => fam.key), on: e.target.checked })
                    }
                  />
                </th>
                <th>domain</th>
                <th className="mono dim">count</th>
                <th className="dim">first seen</th>
                <th className="dim">last seen</th>
              </tr>
            </thead>
            <tbody>{captureRows}</tbody>
          </table>
          <p id="capture-empty" className="dim" style={fams.length ? { display: "none" } : undefined}>
            nothing captured yet — turn on observe-only capture (or add a rule) and run the app whose traffic you want to
            route.
          </p>

          <p className="dim hint">
            Names are grouped into families by registrable domain (<code>mail.google.com</code> and{" "}
            <code>www.google.com</code> under <code>google.com</code>, per the Public Suffix List — so{" "}
            <code>bbc.co.uk</code>, never <code>co.uk</code>). A checked <strong>family</strong> becomes ONE rule{" "}
            <code>(?:^|\.)google\.com$</code> that routes the whole family — the domain and EVERY subdomain, including
            ones not captured yet; a checked <strong>member</strong> row becomes a narrow rule <code>(?:^|\.)domain$</code>{" "}
            for just that name and its own subdomains, never a parent. The header box selects all shown families only;
            members stay individual picks. "add selected" inserts them into the chosen group (or as ungrouped rules for
            the picked gateway) in the table above and saves through the normal path (applies live without reconnect).
            The list is machine-local only (<code>~/.config/idnet/captured-domains.json</code>, 0600 — also read by{" "}
            <code>exit-rules add-from-capture</code>) and starts fresh on every connect.
          </p>
        </div>

        <p className="dim hint">
          Rules match this machine's DNS answers (the client observes its own resolver while at least one rule exists)
          and steer traffic to that exit-node — or to "this device", which sends it out your own internet instead of the
          mesh; unmatched traffic falls through to the default, then auto-pick. A gateway that is offline simply never
          matches — traffic continues via the next candidate. Rules can be collected into named groups (one name + ONE
          exit-node per group, e.g. "Youtube Video") — every pattern in the group leaves through that gateway and is
          tried in table order like everything else; deleting a group keeps its rules as ungrouped ones. Stored locally (
          <code>~/.config/idnet/routing.json</code>) and applied live without reconnect; the CLI's{" "}
          <code>exit-rules</code> command edits the same file.
        </p>
      </section>

      {showNewGroup && <NewGroupModal onClose={() => setShowNewGroup(false)} />}
    </div>
  );
}

// A group header row: rename + gateway pick happen IN PLACE and persist with the one Save click (plan
// exit-node-rule-groups). The name is a local draft committed on blur/Enter — exactly app.js's "change" semantics: empty
// reverts, a duplicate toasts + reverts, a valid rename carries the members along (refs are names). Because any real Save
// click necessarily blurs the input first, the store always holds the committed name at save time.
function GroupHeaderRow({
  g,
  gwOpts,
  onDelete,
}: {
  g: ExitGroup;
  gwOpts: { id: string; label: string }[];
  onDelete: () => void;
}) {
  const { s, d, toast } = useClient();
  const [nameDraft, setNameDraft] = useState(g.name);
  const meshOnly = !s.fullTunnel; // plan mesh-only-mode: the group editor is inert while mesh-only — kept, not applied

  useEffect(() => {
    setNameDraft(g.name);
  }, [g.name]);

  const commit = () => {
    const name = nameDraft.trim();
    if (!name) {
      setNameDraft(g.name); // empty: revert for now — the store rejects it at save time with a message either way
      return;
    }
    if (s.exitGroups.some((x) => x.uid !== g.uid && x.name.toLowerCase() === name.toLowerCase())) {
      toast("a group already has that name", true);
      setNameDraft(g.name);
      return;
    }
    if (name !== g.name) d({ type: "rename-group", uid: g.uid, to: name });
  };

  return (
    <tr className="er-group">
      <td colSpan={3}>
        <div className="er-group-cell">
          <input
            className="er-gname mono"
            value={nameDraft}
            placeholder="group name (e.g. Youtube Video)"
            spellCheck="false"
            disabled={meshOnly}
            onChange={(e) => setNameDraft(e.target.value)}
            onBlur={commit}
            onKeyDown={(e) => {
              if (e.key === "Enter") e.currentTarget.blur(); // Enter commits, like the DOM "change" event
            }}
          />
          <span className="dim">→</span>
          <select
            className="er-gateway er-ggw"
            value={g.gateway}
            disabled={meshOnly}
            onChange={(e) => d({ type: "set-group-gateway", uid: g.uid, gateway: e.target.value })}
          >
            <LocalExitOption platform={s.st.platform} />
            {gwOpts.map((o) => (
              <option key={o.id} value={o.id}>
                {o.label}
              </option>
            ))}
          </select>
          <button
            className="ghost"
            disabled={meshOnly}
            onClick={() =>
              // a manual pattern straight into this group's block (gateway inherited from the header)
              d({ type: "add-rules", rules: [{ id: "", pattern: "", gateway: g.gateway, group: g.name }] })
            }
          >
            + pattern
          </button>
          <button className="danger ghost" disabled={meshOnly} onClick={onDelete}>
            delete group
          </button>
        </div>
      </td>
    </tr>
  );
}

// The new-group modal (app.js's openNewGroupModal): the group starts empty — its block renders with no rows until
// patterns land in it from the capture section or "+ pattern".
function NewGroupModal({ onClose }: { onClose: () => void }) {
  const { s, d } = useClient();
  const [name, setName] = useState("");
  const [gw, setGw] = useState(() => s.st.activeGateway || firstEnabledGw(s.st.platform, s.st.gateways));
  const [err, setErr] = useState("");
  const gwOpts = gatewayOptions(s.st.gateways, s.exitRules, s.exitDefault);

  const create = () => {
    const n = name.trim();
    if (!n) {
      setErr("give the group a name");
      return;
    }
    if (s.exitGroups.some((g) => g.name.toLowerCase() === n.toLowerCase())) {
      setErr(`a group named “${n}” already exists`);
      return;
    }
    d({ type: "add-group", uid: nextUid(), name: n, gateway: gw }); // empty for now — its block renders with no rows until patterns land in it
    onClose(); // the capture section's target picker offers this group too (it re-renders from the store)
  };

  return (
    <Modal onClose={onClose}>
      <h2>New rule group</h2>
      <div className="field">
        <label>
          name <span className="dim">(unique — e.g. "Youtube Video")</span>
        </label>
        <input id="ng-name" placeholder="group name" value={name} onChange={(e) => setName(e.target.value)} />
      </div>
      <div className="field">
        <label>exit-node for the whole group</label>
        <select id="ng-gateway" value={gw} onChange={(e) => setGw(e.target.value)}>
          <LocalExitOption platform={s.st.platform} />
          {gwOpts.map((o) => (
            <option key={o.id} value={o.id}>
              {o.label}
            </option>
          ))}
        </select>
      </div>
      <p className="dim hint">
        Every pattern in this group leaves through that gateway. Fill it from Captured domains below (pick this group as
        the target) or with “+ pattern” on its row — nothing is stored until you press save.
      </p>
      <div className="btns">
        <button id="ng-save" className="primary" onClick={create}>
          create
        </button>
        <button id="ng-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="ng-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}
