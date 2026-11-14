// The Firewall page (old #page-firewall): the peer table with its per-peer block toggle + copy helpers, the
// overlapping-advertised-LAN warning (plan exit-node-lan-access) and the access-rule table with its add modal. The peer
// list has a search box, all/online/blocked chips and an "online first" sort — client-only choices kept in localStorage.
import { useState } from "react";
import { PageHeader, Split, Stack } from "@idnet/ui";
import { Badge, Button, CheckIcon, ChipGroup, CopyIcon, EmptyState, Field, GridToolbar, Hint, IconButton, Input, Modal, ModalFooter, Section, SectionHead, Select, ShieldOffIcon, Switch, Table, TableWrap, Td, TrashIcon, Tr, useConfirm } from "@idnet/ui";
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

  // The rule's target in the node cell's own words: peer name, the ALL NODES badge wording, or the short hex fallback.
  const ruleTargetFor = (r: AccessRule): string =>
    isAllNodesRule(r.nodeId) ? allNodesLabel() : peerNameFor(r.nodeId) || r.nodeId.slice(0, 12) + "…";

  const onDeleteRule = async (r: AccessRule) => {
    if (!(await ask({ title: "Delete access rule", message: `delete the ${r.action} rule for ${ruleTargetFor(r)} (${fmtPorts(r.ports)})?`, confirmLabel: "delete", danger: true }))) return;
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
      <PageHeader
        title="Devices"
        subtitle="Peers, access rules and port forwards on this mesh."
        actions={
          <>
            <Button id="add-access-rule-page" variant="ghost" onClick={() => setShowAddRule(true)}>+ add access rule</Button>
            <Button id="add-port-forward-page" variant="primary" onClick={() => setShowAddForward(true)}>+ add port forward</Button>
          </>
        }
      />
      <Split ratio="wide-left">
        <Section>
        {/* plan #125 C3: kit grid-toolbar — the search fills, the chip groups hold their own tracks */}
        <GridToolbar className="peer-bar">
          <Input
            id="peer-search"
            className="gt-fill"
            type="search"
            aria-label="search devices by name, overlay IP or dns name"
            placeholder="search name / ip / dns…"
            spellCheck="false"
            value={view.query}
            onChange={(e) => patchView({ query: e.target.value })}
          />
          <ChipGroup
            options={PEER_CHIPS.map((c) => ({ value: c, label: c }))}
            value={view.chip}
            onChange={(chip) => patchView({ chip: chip as PeerChip })}
            label="show"
          />
          {/* the sort toggle is its own one-chip ChipGroup (the id hook it carried — #peer-sort — was only a test selector; chips are found by text) */}
          <ChipGroup
            options={[{ value: "online-first", label: "online first", title: "sort: online first, then by name (off = the server's order)" }]}
            value={view.onlineFirst ? "online-first" : null}
            onChange={() => patchView({ onlineFirst: !view.onlineFirst })}
            label="sort"
          />
        </GridToolbar>
        <TableWrap>
          {/* .wide (plan #100): the nowrap columns + the block/ip/dns+ssh actions clipped at 768 px (audit: actions off-screen) —
              responsive.css turns the table into cards below 840 and pins the actions column above it.
              plan #102 dedupe: the "dns name" column is gone — the dns name rides the name cell as a dim suffix */}
          <Table id="peers" className="wide" fixed widths={["minmax(0, 1fr)", "104px", "76px", "124px"]} columns={["name", "overlay ip", "status", ""]}>
            {shownPeers.map((p) => (
              <PeerRow key={p.nodeId} p={p} onToggle={() => void togglePeerAccess(p.nodeId)} onCopy={copyText} eff={peerDefaultAction(s.accessRules, p.nodeId)} />
            ))}
          </Table>
        </TableWrap>
        {peers.length === 0 && (
          <EmptyState id="peers-empty">
            no other devices connected yet.
          </EmptyState>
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
        </Section>
        <Stack gap="md">
      {/* task 08: the access rules live in their own card so at ≥1200px they form the second column beside Devices */}
      <Section>
        <SectionHead
          title="Access rules"
          actions={
            <Button id="add-access-rule" variant="ghost" onClick={() => setShowAddRule(true)}>
              + add rule
            </Button>
          }
        >
          {/* content diet: one-line label (rules are enforced on this machine, toward peers); the lost nuance lives in the Hint below */}
          <span className="dim">allow/block direct traffic to each peer</span>
        </SectionHead>
        <TableWrap>
          <Table id="access-rules" columns={["node", "action", "ports", ""]}>
            {s.accessRules.map((r) => (
              <Tr key={r.id}>
                <Td label="node" className="mono" title={isAllNodesRule(r.nodeId) ? "this rule applies to every mesh peer — " + allNodesLabel() : undefined}>
                  {isAllNodesRule(r.nodeId) ? (
                    <Badge tone="accent">{allNodesLabel()}</Badge>
                  ) : (
                    <>
                      {peerNameFor(r.nodeId) || r.nodeId.slice(0, 12) + "…"}
                      {/* the dim id suffix disambiguates same-named peers; without a name the hex would print twice (plan #92 dedupe) */}
                      {peerNameFor(r.nodeId) && <span className="dim"> {r.nodeId.slice(0, 8)}</span>}
                    </>
                  )}
                </Td>
                <Td label="action">
                  <Badge tone={r.action === "block" ? "err" : "accent"}>{r.action}</Badge>
                </Td>
                <Td label="ports" className="mono dim">{fmtPorts(r.ports)}</Td>
                <Td className="row-actions">
                  <IconButton className="danger" label="delete" title="delete this access rule" onClick={() => void onDeleteRule(r)}>
                    <TrashIcon />
                    <span className="btn-label">delete</span>
                  </IconButton>
                </Td>
              </Tr>
            ))}
          </Table>
        </TableWrap>
        {s.accessRules.length === 0 && (
          <EmptyState id="access-rules-empty">
            no access rules — all peers are allowed.
          </EmptyState>
        )}
        <Hint>
          Default is allow-all; an exact-node rule always outranks an all-nodes one, regardless of action. Rules apply only to traffic addressed to a mesh node (full-tunnel exit routing is unaffected). Blocked packets are
          dropped silently and counted in Statistics as lost. Rules live on this machine (
          <code>~/.config/idnet/access-rules.json</code>) — the CLI's <code>access-rules</code> command edits the same
          file.
        </Hint>
      </Section>

      {/* the forwards card sits BELOW access rules in the same column — the ≥1200px two-column rhythm (Devices | Access+Forwards) stays intact */}
      <Section>
        <SectionHead
          title="Port forwards"
          actions={
            <Button id="add-port-forward" variant="ghost" onClick={() => setShowAddForward(true)}>
              + add forward
            </Button>
          }
        >
          <span className="dim">mesh peers reach local area targets through this device</span>
        </SectionHead>
        <TableWrap>
          <Table id="port-forwards" columns={["listen", "→ target", ""]}>
            {s.portForwards.map((f) => (
              <Tr key={f.id}>
                <Td label="listen" className="mono">{f.listenPort}</Td>
                <Td label="→ target" className="mono">{fmtForwardTarget(f)}</Td>
                <Td className="row-actions">
                  <IconButton className="danger" label="delete" title="delete this port forward" onClick={() => void onDeleteForward(f)}>
                    <TrashIcon />
                    <span className="btn-label">delete</span>
                  </IconButton>
                </Td>
              </Tr>
            ))}
          </Table>
        </TableWrap>
        {s.portForwards.length === 0 && (
          <EmptyState id="port-forwards-empty">
            no port forwards yet.
          </EmptyState>
        )}
        <Hint>
          Listeners exist only while the client is connected and are bound to the overlay IP — reachable by mesh peers
          only, LAN sources are dropped. The target sees this device as the source. Each port must be free on this
          machine: a busy listener stays inactive until its rule is edited or the session reconnects. Rules live on this
          machine (<code>~/.config/idnet/port-forwards.json</code>) — the CLI's <code>port-forwards</code> command edits
          the same file.
        </Hint>
        </Section>
        </Stack>
      </Split>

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
  // plan #102 dedupe: ONE name per row — the dns name rides the name cell as a dim mono suffix (its part beyond the display
  // name; the full string when it is not a prefix of the dns name), and an unnamed peer with a dns name shows just that.
  const displayName = p.name || p.dnsName || (p.nodeId ? p.nodeId.slice(0, 8) + "…" : "?");
  const dnsSuffix = !p.dnsName || !p.name ? "" : p.dnsName.toLowerCase().startsWith(p.name.toLowerCase()) ? p.dnsName.slice(p.name.length) : " " + p.dnsName;
  const sshTarget = p.dnsName || p.overlayIp;
  return (
    <Tr>
      <Td label="name" className="name">
        {displayName}
        {dnsSuffix ? <span className="dim mono">{dnsSuffix}</span> : null}
        {p.gateway ? ' ' : null}
        {p.gateway ? <Badge tone="accent">exit</Badge> : null}
        {p.sameSubnet ? <Badge tone="accent" title={p.directActive ? "same local network — direct path active" : "same local network"}>LAN</Badge> : null}
        {p.version ? (
          <span className="dim mono ver">
            {" "}
            v{p.version}
          </span>
        ) : null}
        {(p.lanSubnets || []).length ? <span className="dim mono" title="LAN subnets this exit node advertises reaching — peers route them here (longest prefix wins)"> · LAN {(p.lanSubnets || []).join(", ")}</span> : null}
      </Td>
      <Td label="overlay ip" className="mono">{p.overlayIp || "—"}</Td>
      <Td label="status">
        {p.online ? (
          <Badge tone="accent">online</Badge>
        ) : (
          <Badge title={p.lastSeenUtc || ""}>
            offline
          </Badge>
        )}
      </Td>
      <Td className="row-actions">
        {/* row icons (plan dashboard-redesign item 8): the old word labels live on as title + aria-label — block/unblock is stateful, so its name must say what the click does */}
        <Button variant={eff === "block" ? undefined : "danger"} aria-label={eff === "block" ? "unblock" : "block"} title={eff === "block" ? "unblock this peer" : "block this peer"} onClick={onToggle}>
          {eff === "block" ? <CheckIcon /> : <ShieldOffIcon />}
          <span className="btn-label">{eff === "block" ? "unblock" : "block"}</span>
        </Button>
        {p.overlayIp ? (
          <IconButton label="ip" title="copy overlay IP" onClick={() => void onCopy(p.overlayIp!)}>
            <CopyIcon />
            <span className="btn-label">ip</span>
          </IconButton>
        ) : null}
        {sshTarget ? (
          <IconButton label={p.dnsName ? "dns+ssh" : "ssh"} title="copy SSH command (replace 'user')" onClick={() => void onCopy("ssh user@" + sshTarget)}>
            <CopyIcon />
            <span className="btn-label">{p.dnsName ? "dns+ssh" : "ssh"}</span>
          </IconButton>
        ) : null}
      </Td>
    </Tr>
  );
}

// The add-access-rule modal (app.js's openAccessRuleModal): pick a connected peer or paste a full hex node id — or tick
// "all nodes" to target every mesh peer with one rule — an action and optional port specs ("22, 80-90"; empty = all ports).
function AccessRuleModal({ peers, onClose }: { peers: PeerInfo[]; onClose: () => void }) {
  const { api, toast, refreshAccessRules } = useClient();
  const [nodeId, setNodeId] = useState("");
  const [allNodes, setAllNodes] = useState(false); // switch — disables the id input and sends nodeId "*" (plan access-rules-all-nodes)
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
      {/* content diet: label parentheticals became tooltips/placeholders — the visible text stays a short label.
          plan #66 P2: the line rides the kit's Field; plan #156: its control is the ui/Switch — the Field label
          names it through htmlFor, ariaLabel carries the same wording (a <button> reads it over the label text) */}
      <Field label="all nodes — one rule for every mesh peer" htmlFor="ar-all-nodes">
        <Switch
          id="ar-all-nodes"
          ariaLabel="all nodes — one rule for every mesh peer"
          checked={allNodes}
          title="one rule for every mesh peer, present and future; a specific-node rule still outranks it"
          onChange={(on) => setAllNodes(on)}
        />
      </Field>
      <Field label="peer node id" htmlFor="ar-node">
        <Input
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
      </Field>
      <Field label="action" htmlFor="ar-action">
        <Select id="ar-action" value={action} onChange={(e) => setAction(e.target.value as "block" | "allow")}>
          <option value="block">block</option>
          <option value="allow">allow</option>
        </Select>
      </Field>
      <Field label="ports" htmlFor="ar-ports">
        {/* the old label parenthetical now lives in the placeholder: format + "empty = all" */}
        <Input id="ar-ports" placeholder="optional — e.g. 22, 80-90 · empty = all ports" value={ports} onChange={(e) => setPorts(e.target.value)} />
      </Field>
      <p className="dim hint">Applies to direct traffic from this machine to that peer{allNodes ? " — i.e. every mesh peer, now and later" : ""} only; full-tunnel exit routing is unaffected.</p>
      <ModalFooter error={err} errorId="ar-error">
        <Button id="ar-cancel" variant="ghost" onClick={onClose}>
          cancel
        </Button>
        <Button id="ar-save" variant="primary" onClick={() => void save()}>
          add
        </Button>
      </ModalFooter>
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
      <Field label="listen port" htmlFor="pf-listen">
        <Input id="pf-listen" data-autofocus placeholder="e.g. 8080" spellCheck="false" value={listenPort} onChange={(e) => setListenPort(e.target.value)} />
      </Field>
      <Field label="target ip" htmlFor="pf-target-ip">
        <Input id="pf-target-ip" placeholder="192.168.1.50" spellCheck="false" value={targetIp} onChange={(e) => setTargetIp(e.target.value)} />
      </Field>
      <Field label="target port" htmlFor="pf-target-port">
        <Input id="pf-target-port" placeholder="e.g. 80" spellCheck="false" value={targetPort} onChange={(e) => setTargetPort(e.target.value)} />
      </Field>
      <p className="dim hint">Peers connecting to this device's overlay IP on the listen port are relayed to the target. Mesh peers only; LAN sources are dropped.</p>
      <ModalFooter error={err} errorId="pf-error">
        <Button id="pf-cancel" variant="ghost" onClick={onClose}>
          cancel
        </Button>
        <Button id="pf-save" variant="primary" onClick={() => void save()}>
          add
        </Button>
      </ModalFooter>
    </Modal>
  );
}
