// The Traffic page's Local network card (spec #345; it moved here from the retired DNS page, #352): a focused editor
// over the leading `ip → local` rows of the ONE routing table — those rows are the kernel's LAN bypass
// (RoutePolicy.Plan().DirectCidrs → the connect-time carve-out that keeps the listed ranges off the tunnel under ANY
// exit target). The card owns a draft of its rows and saves the WHOLE table in one PUT /api/routing — its
// `ip → local` rows leading (the ordering law), every other row preserved verbatim — then re-reads the server truth so
// new rows carry their minted ids (the saveTrafficRules precedent). The carve-out installs at connect, so a save while
// connected applies at the NEXT connect.
import { useEffect, useState } from "react";
import { ApplyBadge, Badge, Button, GridToolbar, InlineNotice, Input, OrderedListEditor, Panel } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import type { Rule, WireRule } from "../../types";

// The card's one row: a stored row keeps its id (the save never re-mints an unchanged row), a new one carries "".
interface DraftRow {
  id: string;
  match: string;
}

const localRowsOf = (rules: readonly Rule[]): DraftRow[] =>
  rules.filter((r) => r.kind === "ip" && r.action === "local").map((r) => ({ id: r.id, match: r.match }));

// The save body's rules: the card's rows LEAD (local rows first — the store's ordering law, which the server 400s
// otherwise), every non-`ip → local` store row follows verbatim (ids kept). A hand-edited file with an out-of-order
// `ip → local` row is normalized into the leading run by this save — such a file loads with a warning anyway.
// A stored row's enabled flag rides through untouched: a draft row that came from a stored row (its id matches one)
// keeps that row's flag — a card save must never silently re-enable a row the user disabled on the Traffic page —
// while a NEW row (no stored match, id "") rides enabled: true. The draft never edits `enabled`, so the card's
// dirty comparison (id/match only) stays exact.
function mergeLocalNetworks(draft: readonly DraftRow[], store: readonly Rule[]): WireRule[] {
  const storedEnabled = (id: string) => store.find((r) => r.kind === "ip" && r.action === "local" && r.id === id)?.enabled ?? true;
  return [
    ...draft.map((r) => ({ id: r.id, kind: "ip" as const, match: r.match, action: "local" as const, nodeId: null, enabled: storedEnabled(r.id) })),
    ...store.filter((r) => !(r.kind === "ip" && r.action === "local")).map((r) => ({ id: r.id, kind: r.kind, match: r.match, action: r.action, nodeId: r.nodeId, enabled: r.enabled })),
  ];
}

export default function LocalNetworkCard() {
  const { d, api, toast, refreshRoutingSettings } = useClient();
  const s = useStore((x) => ({ rules: x.exitSaved.rules, routingRev: x.routingRev }), shallowEqual);
  const saved = localRowsOf(s.rules);
  const [draft, setDraft] = useState<DraftRow[]>(() => saved);
  const [adding, setAdding] = useState("");
  const [saving, setSaving] = useState(false);

  // Re-sync on routingRev — any other writer's save (the rules table, the CLI, a re-fetch) replaces the draft with the
  // new server truth.
  const reset = () => setDraft(localRowsOf(s.rules));
  useEffect(() => {
    reset();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  const dirty = draft.length !== saved.length || draft.some((r, i) => r.id !== saved[i]!.id || r.match !== saved[i]!.match);
  useEffect(() => {
    d({ type: "draft-dirty", key: "localSubnets", dirty });
  }, [d, dirty]);

  // Light client checks only — the server validates the CIDRs (a 400 names the bad row and writes nothing).
  const addingTrim = adding.trim();
  const dup = addingTrim !== "" && draft.some((r) => r.match === addingTrim);
  const canAdd = addingTrim !== "" && !dup;
  const add = () => {
    if (!canAdd) return;
    setDraft([...draft, { id: "", match: addingTrim }]);
    setAdding("");
  };

  const save = async () => {
    setSaving(true);
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ rules: mergeLocalNetworks(draft, s.rules) }) });
      toast("local networks saved — applied at the next connect");
      d({ type: "reconnect-pending", reason: "subnets" });
      await refreshRoutingSettings(); // minted ids + the server truth; the routingRev bump re-syncs this card and the Traffic table
    } catch (e) {
      toast((e as Error).message, true); // the server's reason verbatim — the draft stays as typed
    } finally {
      setSaving(false);
    }
  };

  return (
    <Panel
      id="local-network-card"
      title="Local network"
      subtitle={<>Network ranges kept off the tunnel — LAN devices stay reachable under any exit node.</>}
      actions={
        <>
          <ApplyBadge kind="next-connect" />
          <Badge>{draft.length}</Badge>
          {dirty && <Button id="discard-local-networks" variant="ghost" onClick={reset}>discard</Button>}
          <Button id="save-local-networks" variant="primary" disabled={!dirty || saving} onClick={() => void save()}>save</Button>
        </>
      }
    >
      <OrderedListEditor
        items={draft}
        ariaLabel="Local networks"
        getKey={(r, i) => `${i}:${r.id}:${r.match}`}
        renderItem={(r) => <span className="mono">{r.match}</span>}
        onRemove={(i) => setDraft(draft.filter((_, k) => k !== i))}
        empty={<span className="dim">no local networks yet</span>}
      />
      <GridToolbar>
        <Input
          id="local-network-cidr"
          aria-label="local network CIDR"
          className="gt-fill mono"
          placeholder="192.168.1.0/24"
          value={adding}
          spellCheck={false}
          onChange={(e) => setAdding(e.target.value)}
        />
        <Button id="local-network-add" disabled={!canAdd} onClick={add}>add</Button>
      </GridToolbar>
      {draft.length === 0 && (
        <InlineNotice tone="warn">Under a remote exit node, devices on your LAN are unreachable without a local network row — the bypass installs at the next connect.</InlineNotice>
      )}
      <InlineNotice tone="info">
        Each row is an <code>ip → local</code> rule of the routing table (the rules table above edits the same rows). The LAN bypass installs at connect — after saving, reconnect to apply it.
      </InlineNotice>
    </Panel>
  );
}
