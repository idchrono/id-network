// The Firewall page (old #page-firewall): the peer table with its per-peer block toggle + copy helpers, the
// overlapping-advertised-LAN warning (plan exit-node-lan-access) and the access-rule table with its add modal.
import { useState } from "react";
import Modal from "../components/Modal";
import { useClient } from "../client";
import type { AccessRule, PeerInfo, PortRange } from "../types";
import { ALL_NODES, allNodesLabel, fmtPorts, lanCollisionWarning, parsePortSpecs, peerDefaultAction } from "../utils";

const isAllNodesRule = (nodeId: string): boolean => String(nodeId || "").trim() === ALL_NODES; // trim-tolerant, as the matcher is for hand-edited files

export default function FirewallPage({ hidden }: { hidden: boolean }) {
  const { s, api, toast, refreshAccessRules, togglePeerAccess, copyText } = useClient();
  const [showAddRule, setShowAddRule] = useState(false);

  const peers = s.st.peers || [];
  const warn = lanCollisionWarning(peers); // two gateways claiming overlapping prefixes — surface the collision instead of letting it silently pick one

  const peerNameFor = (nodeId: string): string | null => {
    const p = peers.find((x) => x.nodeId === nodeId);
    return p && p.name ? p.name : null;
  };

  const onDeleteRule = async (r: AccessRule) => {
    if (!confirm("delete this access rule?")) return;
    try {
      await api("/api/access-rules/" + encodeURIComponent(r.id), { method: "DELETE" });
      toast("rule deleted");
      await refreshAccessRules();
    } catch (err) {
      toast((err as Error).message, true);
    }
  };

  return (
    <div id="page-firewall" className={"single page" + (hidden ? " hidden" : "")}>
      <section className="card-block">
        <h2>Devices</h2>
        <table id="peers">
          <thead>
            <tr>
              <th>name</th>
              <th>overlay ip</th>
              <th>dns name</th>
              <th>lan subnets</th>
              <th>status</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {peers.map((p) => (
              <PeerRow key={p.nodeId} p={p} onToggle={() => void togglePeerAccess(p.nodeId)} onCopy={copyText} eff={peerDefaultAction(s.accessRules, p.nodeId)} />
            ))}
          </tbody>
        </table>
        <p id="peers-empty" className="dim" style={peers.length ? { display: "none" } : undefined}>
          no other devices connected yet.
        </p>
        <p id="peers-lan-warn" className={warn ? undefined : "hidden"} style={{ color: "var(--warn)" }}>
          {/* the established inline-warning color — no dedicated class in this stylesheet yet */}
          {warn || ""}
        </p>

        <h3 style={{ margin: "16px 0 8px" }}>Access rules</h3>
        <div className="net-head">
          <span className="dim">Per-peer or all-nodes allow/block for direct mesh traffic (default: allow all; a specific-node rule always outranks an all-nodes one)</span>
          <span className="spacer"></span>
          <button id="add-access-rule" className="ghost" onClick={() => setShowAddRule(true)}>
            + add rule
          </button>
        </div>
        <table id="access-rules">
          <thead>
            <tr>
              <th>node</th>
              <th>action</th>
              <th>ports</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {s.accessRules.map((r) => (
              <tr key={r.id}>
                <td className="mono" title={isAllNodesRule(r.nodeId) ? "this rule applies to every mesh peer — " + allNodesLabel() : undefined}>
                  {isAllNodesRule(r.nodeId) ? (
                    <span className="badge key">{allNodesLabel()}</span>
                  ) : (
                    <>
                      {peerNameFor(r.nodeId) || r.nodeId.slice(0, 12) + "…"}
                      <span className="dim"> {r.nodeId.slice(0, 8)}</span>
                    </>
                  )}
                </td>
                <td>
                  <span className={"badge " + (r.action === "block" ? "err-badge" : "key")}>{r.action}</span>
                </td>
                <td className="mono dim">{fmtPorts(r.ports)}</td>
                <td className="row-actions">
                  <button className="danger" onClick={() => void onDeleteRule(r)}>
                    delete
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
        <p id="access-rules-empty" className="dim" style={s.accessRules.length ? { display: "none" } : undefined}>
          no access rules — all peers are allowed.
        </p>
        <p className="dim hint">
          Rules apply to direct peer-to-peer traffic only (full-tunnel exit routing is unaffected). Blocked packets are
          dropped silently and counted in Statistics as lost. Rules live on this machine (
          <code>~/.config/idnet/access-rules.json</code>) — the CLI's <code>access-rules</code> command edits the same
          file.
        </p>
      </section>

      {showAddRule && <AccessRuleModal peers={peers} onClose={() => setShowAddRule(false)} />}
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
    <tr>
      <td className="name">
        {name}
        {p.gateway ? ' ' : null}
        {p.gateway ? <span className="badge key">exit</span> : null}
        {p.version ? (
          <span className="dim mono" style={{ fontWeight: 400 }}>
            {" "}
            v{p.version}
          </span>
        ) : null}
      </td>
      <td className="mono">{p.overlayIp || "—"}</td>
      <td className="mono dim">{p.dnsName || "—"}</td>
      <td
        className="mono dim"
        title={p.gateway ? "LAN subnets this exit node advertises reaching — peers route them here (longest prefix wins)" : ""}
      >
        {(p.lanSubnets || []).length ? (p.lanSubnets || []).join(", ") : "—"}
      </td>
      <td>
        {p.online ? (
          <span className="badge key">online</span>
        ) : (
          <span className="badge" title={p.lastSeenUtc || ""}>
            offline
          </span>
        )}
      </td>
      <td className="row-actions">
        <button className={eff === "block" ? "" : "danger"} onClick={onToggle}>
          {eff === "block" ? "unblock" : "block"}
        </button>
        {p.overlayIp ? (
          <button title="copy overlay IP" onClick={() => void onCopy(p.overlayIp!)}>
            ip
          </button>
        ) : null}
        {sshTarget ? (
          <button title="copy SSH command (replace 'user')" onClick={() => void onCopy("ssh user@" + sshTarget)}>
            {p.dnsName ? "dns+ssh" : "ssh"}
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
    <Modal onClose={onClose}>
      <h2>Add access rule</h2>
      <div className="field">
        <label htmlFor="ar-all-nodes">
          <input id="ar-all-nodes" type="checkbox" checked={allNodes} onChange={(e) => setAllNodes(e.target.checked)} />{" "}
          all nodes — one rule for every mesh peer (a specific-node rule still outranks it)
        </label>
      </div>
      <div className="field">
        <label htmlFor="ar-node">
          peer node id <span className="dim">(pick a connected device or paste its full hex id)</span>
        </label>
        <input id="ar-node" list="ar-peers" placeholder={peers[0]?.nodeId || ""} spellCheck="false" disabled={allNodes} value={nodeId} onChange={(e) => setNodeId(e.target.value)} />
        <datalist id="ar-peers">
          {peers.map((p) => (
            <option key={p.nodeId} value={p.nodeId}>
              {p.name || p.nodeId.slice(0, 8)}
            </option>
          ))}
        </datalist>
      </div>
      <div className="field">
        <label>action</label>
        <select id="ar-action" value={action} onChange={(e) => setAction(e.target.value as "block" | "allow")}>
          <option value="block">block</option>
          <option value="allow">allow</option>
        </select>
      </div>
      <div className="field">
        <label>
          ports <span className="dim">(optional — comma-separated ports and ranges, e.g. 22, 80-90; empty = all)</span>
        </label>
        <input id="ar-ports" placeholder="all" value={ports} onChange={(e) => setPorts(e.target.value)} />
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
