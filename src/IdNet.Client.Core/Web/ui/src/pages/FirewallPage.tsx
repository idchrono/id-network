// The Firewall page (old #page-firewall): the peer table with its per-peer block toggle + copy helpers, the
// overlapping-advertised-LAN warning (plan exit-node-lan-access) and the access-rule table with its add modal. The peer
// list has a search box, all/online/blocked chips and an "online first" sort — client-only choices kept in localStorage.
import { useState } from "react";
import { useConfirm } from "../components/Confirm";
import Hint from "../components/Hint";
import { CheckIcon, CopyIcon, ShieldOffIcon, TrashIcon } from "../components/icons";
import Modal from "../components/Modal";
import TableWrap from "../components/TableWrap";
import { useClient } from "../client";
import { shallowEqual, useStore } from "../store";
import type { AccessRule, PeerInfo, PortForward, PortRange } from "../types";
import {
  ALL_NODES,
  PEER_VIEW_KEY,
  type PeerChip,
  type PeerView,
  allNodesLabel,
  filterPeers,
  fmtForwardTarget,
  fmtPorts,
  lanCollisionWarning,
  parsePeerView,
  parsePortSpecs,
  peerDefaultAction,
  sortPeers,
  validatePortForward,
} from "../utils";

const PEER_CHIPS: PeerChip[] = ["all", "online", "blocked"];

const isAllNodesRule = (nodeId: string): boolean => String(nodeId || "").trim() === ALL_NODES; // trim-tolerant, as the matcher is for hand-edited files

export default function FirewallPage({ hidden }: { hidden: boolean }) {
  const { api, toast, refreshAccessRules, refreshPortForwards, togglePeerAccess, copyText } = useClient();
  const ask = useConfirm();
  const s = useStore((x) => ({ peers: x.st.peers, accessRules: x.accessRules, portForwards: x.portForwards }), shallowEqual); // not stats, not logs
  const [showAddRule, setShowAddRule] = useState(false);
  const [showAddForward, setShowAddForward] = useState(false);
  const [view, setView] = useState<PeerView>(() => parsePeerView(localStorage.getItem(PEER_VIEW_KEY)));
  const patchView = (patch: Partial<PeerView>) => {
    const next = { ...view, ...patch };
    setView(next);
    localStorage.setItem(PEER_VIEW_KEY, JSON.stringify(next)); // client-only preference — never sent to the server
  };

  const peers = s.peers || [];
  const shownPeers = sortPeers(filterPeers(peers, s.accessRules, view), view.onlineFirst);
  const warn = lanCollisionWarning(peers); // two gateways claiming overlapping prefixes — surface the collision instead of letting it silently pick one

  const peerNameFor = (nodeId: string): string | null => {
    const p = peers.find((x) => x.nodeId === nodeId);
    return p && p.name ? p.name : null;
  };

  const onDeleteRule = async (r: AccessRule) => {
    if (!(await ask({ title: "Delete access rule", message: "delete this access rule?", confirmLabel: "delete", danger: true }))) return;
    try {
      await api("/api/access-rules/" + encodeURIComponent(r.id), { method: "DELETE" });
      toast("rule deleted");
      await refreshAccessRules();
    } catch (err) {
      toast((err as Error).message, true);
    }
  };

  const onDeleteForward = async (f: PortForward) => {
    if (!(await ask({ title: "Delete port forward", message: `delete the forward on listen port ${f.listenPort}?`, confirmLabel: "delete", danger: true }))) return;
    try {
      await api("/api/port-forwards/" + encodeURIComponent(f.id), { method: "DELETE" });
      toast("port forward deleted");
      await refreshPortForwards();
    } catch (err) {
      toast((err as Error).message, true);
    }
  };

  return (
    <div id="page-firewall" className={"single page" + (hidden ? " hidden" : "")}>
      <section className="card-block">
        <h2>Devices</h2>
        <div className="peer-bar">
          <input
            id="peer-search"
            type="search"
            aria-label="search devices by name, overlay IP or dns name"
            placeholder="search name / ip / dns…"
            spellCheck="false"
            value={view.query}
            onChange={(e) => patchView({ query: e.target.value })}
          />
          <span className="chips" role="group" aria-label="show">
            {PEER_CHIPS.map((c) => (
              <button key={c} data-chip={c} className={"chip" + (view.chip === c ? " active" : "")} aria-pressed={view.chip === c} onClick={() => patchView({ chip: c })}>
                {c}
              </button>
            ))}
          </span>
          <button
            id="peer-sort"
            className={"chip" + (view.onlineFirst ? " active" : "")}
            aria-pressed={view.onlineFirst}
            title="sort: online first, then by name (off = the server's order)"
            onClick={() => patchView({ onlineFirst: !view.onlineFirst })}
          >
            online first
          </button>
        </div>
        <TableWrap>
          <table id="peers" className="rt" role="table">
            <thead role="rowgroup">
              <tr role="row">
                <th role="columnheader">name</th>
                <th role="columnheader">overlay ip</th>
                <th role="columnheader">dns name</th>
                <th role="columnheader">lan subnets</th>
                <th role="columnheader">status</th>
                <th role="columnheader"></th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {shownPeers.map((p) => (
                <PeerRow key={p.nodeId} p={p} onToggle={() => void togglePeerAccess(p.nodeId)} onCopy={copyText} eff={peerDefaultAction(s.accessRules, p.nodeId)} />
              ))}
            </tbody>
          </table>
        </TableWrap>
        {peers.length === 0 && (
          <p id="peers-empty" className="dim">
            no other devices connected yet.
          </p>
        )}
        {peers.length > 0 && shownPeers.length === 0 && (
          <p id="peers-none-shown" className="dim">
            no devices match the search / filter.
          </p>
        )}
        {warn && (
          <p id="peers-lan-warn" className="warn-text">
            {warn}
          </p>
        )}
      </section>

      {/* task 08: the access rules live in their own card so at ≥1200px they form the second column beside Devices */}
      <section className="card-block">
        {/* card-head unification: the .net-head pattern — title left, actions right via .spacer */}
        <div className="net-head">
          <h2>Access rules</h2>
          {/* content diet: one-line label (rules are enforced on this machine, toward peers); the lost nuance lives in the Hint below */}
          <span className="dim">allow/block direct traffic to each peer</span>
          <span className="spacer"></span>
          <button id="add-access-rule" className="ghost" onClick={() => setShowAddRule(true)}>
            + add rule
          </button>
        </div>
        <TableWrap>
          <table id="access-rules" className="rt" role="table">
            <thead role="rowgroup">
              <tr role="row">
                <th role="columnheader">node</th>
                <th role="columnheader">action</th>
                <th role="columnheader">ports</th>
                <th role="columnheader"></th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {s.accessRules.map((r) => (
                <tr key={r.id} role="row">
                  <td role="cell" data-label="node" className="mono" title={isAllNodesRule(r.nodeId) ? "this rule applies to every mesh peer — " + allNodesLabel() : undefined}>
                    {isAllNodesRule(r.nodeId) ? (
                      <span className="badge key">{allNodesLabel()}</span>
                    ) : (
                      <>
                        {peerNameFor(r.nodeId) || r.nodeId.slice(0, 12) + "…"}
                        <span className="dim"> {r.nodeId.slice(0, 8)}</span>
                      </>
                    )}
                  </td>
                  <td role="cell" data-label="action">
                    <span className={"badge " + (r.action === "block" ? "err-badge" : "key")}>{r.action}</span>
                  </td>
                  <td role="cell" data-label="ports" className="mono dim">{fmtPorts(r.ports)}</td>
                  <td role="cell" data-label="" className="row-actions">
                    <button className="danger" aria-label="delete" title="delete this access rule" onClick={() => void onDeleteRule(r)}>
                      <TrashIcon />
                      <span className="btn-label">delete</span>
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </TableWrap>
        {s.accessRules.length === 0 && (
          <p id="access-rules-empty" className="dim">
            no access rules — all peers are allowed.
          </p>
        )}
        <Hint>
          Default is allow-all; an exact-node rule always outranks an all-nodes one, regardless of action. Rules apply only to traffic addressed to a mesh node (full-tunnel exit routing is unaffected). Blocked packets are
          dropped silently and counted in Statistics as lost. Rules live on this machine (
          <code>~/.config/idnet/access-rules.json</code>) — the CLI's <code>access-rules</code> command edits the same
          file.
        </Hint>
      </section>

      {/* the forwards card sits BELOW access rules in the same column — the ≥1200px two-column rhythm (Devices | Access+Forwards) stays intact */}
      <section className="card-block">
        <div className="net-head">
          <h2>Port forwards</h2>
          <span className="dim">mesh peers reach local area targets through this device</span>
          <span className="spacer"></span>
          <button id="add-port-forward" className="ghost" onClick={() => setShowAddForward(true)}>
            + add forward
          </button>
        </div>
        <TableWrap>
          <table id="port-forwards" className="rt" role="table">
            <thead role="rowgroup">
              <tr role="row">
                <th role="columnheader">listen</th>
                <th role="columnheader">→ target</th>
                <th role="columnheader"></th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {s.portForwards.map((f) => (
                <tr key={f.id} role="row">
                  <td role="cell" data-label="listen" className="mono">{f.listenPort}</td>
                  <td role="cell" data-label="→ target" className="mono">{fmtForwardTarget(f)}</td>
                  <td role="cell" data-label="" className="row-actions">
                    <button className="danger" aria-label="delete" title="delete this port forward" onClick={() => void onDeleteForward(f)}>
                      <TrashIcon />
                      <span className="btn-label">delete</span>
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </TableWrap>
        {s.portForwards.length === 0 && (
          <p id="port-forwards-empty" className="dim">
            no port forwards yet.
          </p>
        )}
        <Hint>
          Listeners exist only while the client is connected and are bound to the overlay IP — reachable by mesh peers
          only, LAN sources are dropped. The target sees this device as the source. Each port must be free on this
          machine: a busy listener stays inactive until its rule is edited or the session reconnects. Rules live on this
          machine (<code>~/.config/idnet/port-forwards.json</code>) — the CLI's <code>port-forwards</code> command edits
          the same file.
        </Hint>
      </section>

      {showAddRule && <AccessRuleModal peers={peers} onClose={() => setShowAddRule(false)} />}
      {showAddForward && <PortForwardModal onClose={() => setShowAddForward(false)} />}
    </div>
  );
}

function PeerRow({
  p,
  eff,
  onToggle,
  onCopy,
}: {
  p: PeerInfo;
  eff: "allow" | "block";
  onToggle: () => void;
  onCopy: (text: string) => Promise<void>;
}) {
  const name = p.name || (p.nodeId ? p.nodeId.slice(0, 8) + "…" : "?");
  const sshTarget = p.dnsName || p.overlayIp;
  return (
    <tr role="row">
      <td role="cell" data-label="name" className="name">
        {name}
        {p.gateway ? ' ' : null}
        {p.gateway ? <span className="badge key">exit</span> : null}
        {p.version ? (
          <span className="dim mono ver">
            {" "}
            v{p.version}
          </span>
        ) : null}
      </td>
      <td role="cell" data-label="overlay ip" className="mono">{p.overlayIp || "—"}</td>
      <td role="cell" data-label="dns name" className="mono dim">{p.dnsName || "—"}</td>
      <td
        role="cell"
        data-label="lan subnets"
        className="mono dim"
        title={p.gateway ? "LAN subnets this exit node advertises reaching — peers route them here (longest prefix wins)" : ""}
      >
        {(p.lanSubnets || []).length ? (p.lanSubnets || []).join(", ") : "—"}
      </td>
      <td role="cell" data-label="status">
        {p.online ? (
          <span className="badge key">online</span>
        ) : (
          <span className="badge" title={p.lastSeenUtc || ""}>
            offline
          </span>
        )}
      </td>
      <td role="cell" data-label="" className="row-actions">
        {/* row icons (plan dashboard-redesign item 8): the old word labels live on as title + aria-label — block/unblock is stateful, so its name must say what the click does */}
        <button className={eff === "block" ? "" : "danger"} aria-label={eff === "block" ? "unblock" : "block"} title={eff === "block" ? "unblock this peer" : "block this peer"} onClick={onToggle}>
          {eff === "block" ? <CheckIcon /> : <ShieldOffIcon />}
          <span className="btn-label">{eff === "block" ? "unblock" : "block"}</span>
        </button>
        {p.overlayIp ? (
          <button title="copy overlay IP" aria-label="ip" onClick={() => void onCopy(p.overlayIp!)}>
            <CopyIcon />
            <span className="btn-label">ip</span>
          </button>
        ) : null}
        {sshTarget ? (
          <button title={"copy SSH command (replace 'user')"} aria-label={p.dnsName ? "dns+ssh" : "ssh"} onClick={() => void onCopy("ssh user@" + sshTarget)}>
            <CopyIcon />
            <span className="btn-label">{p.dnsName ? "dns+ssh" : "ssh"}</span>
          </button>
        ) : null}
      </td>
    </tr>
  );
}

// The add-access-rule modal (app.js's openAccessRuleModal): pick a connected peer or paste a full hex node id — or tick
// "all nodes" to target every mesh peer with one rule — an action and optional port specs ("22, 80-90"; empty = all ports).
function AccessRuleModal({ peers, onClose }: { peers: PeerInfo[]; onClose: () => void }) {
  const { api, toast, refreshAccessRules } = useClient();
  const [nodeId, setNodeId] = useState("");
  const [allNodes, setAllNodes] = useState(false); // checkbox — disables the id input and sends nodeId "*" (plan access-rules-all-nodes)
  const [action, setAction] = useState<"block" | "allow">("block");
  const [ports, setPorts] = useState("");
  const [err, setErr] = useState("");

  const save = async () => {
    const id = allNodes ? ALL_NODES : nodeId.trim(); // "*" sentinel: one rule for every mesh peer; the id check is skipped while checked
    if (!id) {
      setErr("pick or paste the peer's node id");
      return;
    }
    let parsed: PortRange[] | null = null;
    try {
      parsed = parsePortSpecs(ports.trim());
    } catch (e) {
      setErr((e as Error).message);
      return;
    }
    try {
      await api("/api/access-rules", { method: "POST", body: JSON.stringify({ nodeId: id, action, ports: parsed }) });
      onClose();
      await refreshAccessRules();
      toast("access rule added");
    } catch (e) {
      setErr((e as Error).message);
    }
  };

  return (
    <Modal title="Add access rule" onClose={onClose}>
      <div className="field">
        {/* content diet: label parentheticals became tooltips/placeholders — the visible text stays a short label */}
        <label htmlFor="ar-all-nodes">
          <input
            id="ar-all-nodes"
            type="checkbox"
            checked={allNodes}
            title="one rule for every mesh peer, present and future; a specific-node rule still outranks it"
            onChange={(e) => setAllNodes(e.target.checked)}
          />{" "}
          all nodes — one rule for every mesh peer
        </label>
      </div>
      <div className="field">
        <label htmlFor="ar-node">peer node id</label>
        <input
          id="ar-node"
          data-autofocus
          list="ar-peers"
          title="pick a connected device or paste its full hex id"
          placeholder={peers[0]?.nodeId || ""}
          spellCheck="false"
          disabled={allNodes}
          value={nodeId}
          onChange={(e) => setNodeId(e.target.value)}
        />
        <datalist id="ar-peers">
          {peers.map((p) => (
            <option key={p.nodeId} value={p.nodeId}>
              {p.name || p.nodeId.slice(0, 8)}
            </option>
          ))}
        </datalist>
      </div>
      <div className="field">
        <label htmlFor="ar-action">action</label>
        <select id="ar-action" value={action} onChange={(e) => setAction(e.target.value as "block" | "allow")}>
          <option value="block">block</option>
          <option value="allow">allow</option>
        </select>
      </div>
      <div className="field">
        <label htmlFor="ar-ports">ports</label>
        {/* the old label parenthetical now lives in the placeholder: format + "empty = all" */}
        <input id="ar-ports" placeholder="optional — e.g. 22, 80-90 · empty = all ports" value={ports} onChange={(e) => setPorts(e.target.value)} />
      </div>
      <p className="dim hint">Applies to direct traffic from this machine to that peer{allNodes ? " — i.e. every mesh peer, now and later" : ""} only; full-tunnel exit routing is unaffected.</p>
      <div className="btns">
        <button id="ar-save" className="primary" onClick={() => void save()}>
          add
        </button>
        <button id="ar-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="ar-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}

// The add-port-forward modal (plan port-forwarding), structured like AccessRuleModal: listen port, target IP, target
// port — validated client-side with the SAME messages the API produces, so a body that passes here never 400s.
function PortForwardModal({ onClose }: { onClose: () => void }) {
  const { api, toast, refreshPortForwards } = useClient();
  const [listenPort, setListenPort] = useState("");
  const [targetIp, setTargetIp] = useState("");
  const [targetPort, setTargetPort] = useState("");
  const [err, setErr] = useState("");

  const save = async () => {
    const invalid = validatePortForward({ listenPort, targetIp, targetPort });
    if (invalid) {
      setErr(invalid);
      return;
    }
    try {
      await api("/api/port-forwards", {
        method: "POST",
        body: JSON.stringify({ listenPort: Number(listenPort.trim()), targetIp: targetIp.trim(), targetPort: Number(targetPort.trim()) }),
      });
      onClose();
      await refreshPortForwards();
      toast("port forward added");
    } catch (e) {
      setErr((e as Error).message);
    }
  };

  return (
    <Modal title="Add port forward" onClose={onClose}>
      <div className="field">
        <label htmlFor="pf-listen">listen port</label>
        <input id="pf-listen" data-autofocus placeholder="e.g. 8080" spellCheck="false" value={listenPort} onChange={(e) => setListenPort(e.target.value)} />
      </div>
      <div className="field">
        <label htmlFor="pf-target-ip">target ip</label>
        <input id="pf-target-ip" placeholder="192.168.1.50" spellCheck="false" value={targetIp} onChange={(e) => setTargetIp(e.target.value)} />
      </div>
      <div className="field">
        <label htmlFor="pf-target-port">target port</label>
        <input id="pf-target-port" placeholder="e.g. 80" spellCheck="false" value={targetPort} onChange={(e) => setTargetPort(e.target.value)} />
      </div>
      <p className="dim hint">Peers connecting to this device's overlay IP on the listen port are relayed to the target. Mesh peers only; LAN sources are dropped.</p>
      <div className="btns">
        <button id="pf-save" className="primary" onClick={() => void save()}>
          add
        </button>
        <button id="pf-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="pf-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}
