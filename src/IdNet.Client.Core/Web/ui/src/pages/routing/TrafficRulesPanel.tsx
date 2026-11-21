// The Routing page's Traffic rules sub-tab — ONE ordered table (plan one-routing-table #283). Every routing mechanism
// the client has is a row here: app / domain / ip matchers, gateway / local / block actions, first match wins in the
// order you see. The editor has three parts: the pinned DIRECT group (rows whose action is `local` — the OS applies
// "off the tunnel" before any tunnel code runs, so the store keeps them leading and the group says so), the flow rows
// below it, and the toolbar: "+ add row" buttons, the Default selector (the fall-through every unmatched packet takes),
// the Observe DNS switch (the capture the domain rows steer by, plan exit-node-domain-capture), and a dry-run test box
// (domain and/or ip → the winning row, POST /api/routing/check — advisory, never a gate on save).
//
// One Save / Discard bar for the whole sub-tab: the ROWS and the Default are a draft (isTrafficDirty → the dirty class
// on save, the discard confirm, the nav dot via UnsavedDot); only the observation switch writes immediately, like the
// card it came from. Save is ONE PUT /api/routing { rules, default? } validated atomically — `default` present only when
// the select moved — a 400 writes nothing and keeps the draft. A debounced useRoutingCheck outlines rows the server
// rejects, keyed by client uid, and answers the test box. On hosts without per-destination routing the domain/ip rows
// are kept, not applied (the page-level #routing-inert banner says why; app rows still steer the membership) — the
// editor stays usable, exactly like the old Apps card.
import { useMemo, useState } from "react";
import {
  ApplyBadge,
  Badge,
  Button,
  ChevronDownIcon,
  ChevronUpIcon,
  EmptyState,
  GridToolbar,
  Hint,
  IconButton,
  Input,
  RuleGroup,
  RuleMember,
  SectionHead,
  Select,
  Switch,
  TrashIcon,
  useConfirm,
} from "@idnet/ui";
import { useClient } from "../../client";
import { useOptimisticRoutingFlag } from "../../hooks/useOptimisticRoutingFlag";
import { useRoutingCheck } from "../../hooks/useRoutingCheck";
import { shallowEqual, useStore } from "../../store";
import {
  AUTO_OPTION_LABEL,
  AUTO_TARGET,
  LOCAL_EXIT,
  LOCAL_OPTION_LABEL,
  RULE_ACTION_LABEL,
  checkResultLine,
  gatewayLabel,
  isTrafficDirty,
  localEnd,
  localTargetOffered,
} from "../../utils";
import type { AppEntry, Rule, RuleAction, RuleKind } from "../../types";
import AddAppModal from "./AddAppModal";

// One action option list per kind — the ip row's law (no gateway target in this cut) reads straight off the picker,
// and an action stored from a host that allowed it (or a pending platform change) stays renderable.
const actionsFor = (kind: RuleKind, localOk: boolean, current: RuleAction): RuleAction[] =>
  (["gateway", "local", "block"] as const).filter((a) => {
    if (a === "gateway") return kind !== "ip" || current === "gateway";
    if (a === "local") return localOk || current === "local";
    return true;
  });

function RuleRow({
  rule,
  index,
  total,
  error,
  gateways,
  localOk,
  appBlockReason,
  onBrowseApp,
}: {
  rule: Rule;
  index: number;
  total: number;
  error?: string;
  gateways: { nodeId: string; name?: string | null }[] | null | undefined;
  localOk: boolean;
  appBlockReason: string | null; // plan refuse-app-block-on-linux #285: this host's block gate reason — the app row's block option is disabled with it as the hint
  onBrowseApp?: (uid: string) => void;
}) {
  const { d } = useClient();
  const nodeIds = new Set((gateways || []).map((g) => g.nodeId));
  const offlineNode = rule.action === "gateway" && !!rule.nodeId && !nodeIds.has(rule.nodeId); // a stored node kept renderable while offline
  return (
    <RuleMember
      className={rule.enabled ? undefined : "off"}
      id={`rule-row-${rule.uid}`}
      actions={
        <>
          <IconButton className="ghost" label="move row up" title="move row up" disabled={index === 0} onClick={() => d({ type: "rule-move", uid: rule.uid, dir: -1 })}><ChevronUpIcon /><span className="btn-label">move row up</span></IconButton>
          <IconButton className="ghost" label="move row down" title="move row down" disabled={index === total - 1} onClick={() => d({ type: "rule-move", uid: rule.uid, dir: 1 })}><ChevronDownIcon /><span className="btn-label">move row down</span></IconButton>
          <IconButton className="danger" label="delete" title="delete this row" onClick={() => d({ type: "rule-remove", uid: rule.uid })}><TrashIcon /><span className="btn-label">delete</span></IconButton>
        </>
      }
    >
      <Switch
        size="sm"
        ariaLabel="row enabled"
        checked={rule.enabled}
        title={rule.enabled ? "row applies" : "row kept, not applied"}
        onChange={(on) => d({ type: "rule-update", uid: rule.uid, patch: { enabled: on } })}
      />
      <Select
        className="rr-kind"
        aria-label="row kind"
        value={rule.kind}
        title="what this row matches by — an ip row sends local or block only"
        onChange={(e) => {
          const kind = e.target.value as RuleKind;
          const patch: Partial<Pick<Rule, "kind" | "action">> = { kind };
          if (kind === "ip" && rule.action === "gateway") patch.action = "local"; // the store's law: an ip row never sends to a node
          d({ type: "rule-update", uid: rule.uid, patch });
        }}
      >
        <option value="app">app</option>
        <option value="domain">domain</option>
        <option value="ip">ip</option>
      </Select>
      <span className="rr-matchwrap">
        <Input
          className={"rr-match mono" + (error ? " input-error" : "")}
          aria-label={`${rule.kind} row match`}
          aria-invalid={error ? true : undefined}
          title={error}
          value={rule.match}
          placeholder={rule.kind === "app" ? "org.example.app" : rule.kind === "domain" ? "example\\.ru|mail\\." : "192.168.1.0/24"}
          spellCheck="false"
          onChange={(e) => d({ type: "rule-update", uid: rule.uid, patch: { match: e.target.value } })}
        />
        {rule.kind === "app" && onBrowseApp && (
          <Button variant="ghost" className="rr-browse" onClick={() => onBrowseApp(rule.uid)}>browse…</Button>
        )}
      </span>
      <span className="rr-arrow dim" aria-hidden>→</span>
      <Select
        className="rr-action"
        aria-label="row action"
        value={rule.action}
        onChange={(e) => d({ type: "rule-update", uid: rule.uid, patch: { action: e.target.value as RuleAction } })}
      >
        {actionsFor(rule.kind, localOk, rule.action).map((a) => {
          const blockGated = a === "block" && rule.kind === "app" && !!appBlockReason; // plan refuse-app-block-on-linux #285: the editor never offers what the save 400s — the option stays visible, disabled, naming why (a stored block row from a host that allowed it keeps rendering, selected)
          return (
            <option key={a} value={a} disabled={blockGated || undefined} title={blockGated ? appBlockReason : undefined}>
              {RULE_ACTION_LABEL[a]}
            </option>
          );
        })}
      </Select>
      {rule.action === "gateway" && (
        <Select
          className="rr-node"
          aria-label="row exit node"
          value={rule.nodeId ?? ""}
          onChange={(e) => d({ type: "rule-update", uid: rule.uid, patch: { nodeId: e.target.value || null } })}
        >
          <option value="">choose exit node…</option>
          {(gateways || []).map((g) => (
            <option key={g.nodeId} value={g.nodeId}>{gatewayLabel(g.nodeId, gateways)}</option>
          ))}
          {offlineNode && <option value={rule.nodeId!}>{gatewayLabel(rule.nodeId!, gateways)} — offline</option>}
        </Select>
      )}
      {!rule.enabled && <Badge tone="neutral">off</Badge>}
      {error && <div className="rr-error">{error}</div>}
    </RuleMember>
  );
}

// The table's Default — the same routing.json slot the Connection page's target picker reads and writes. Since the Save
// fold (plan one-routing-table #283, AC4) the pick is a DRAFT here: it rides this bar's one PUT /api/routing (present
// only when it moved), isTrafficDirty counts it, Discard reverts it. The Connection page keeps writing the slot immediately.
function DefaultPicker() {
  const { d } = useClient();
  const s = useStore((x) => ({ exitDefault: x.exitDefault, gateways: x.st.gateways, platform: x.st.platform }), shallowEqual);
  const gateways = s.gateways || [];
  const localOk = localTargetOffered(s.platform);
  const offlineDefault = s.exitDefault && s.exitDefault !== LOCAL_EXIT && !gateways.some((g) => g.nodeId === s.exitDefault) ? s.exitDefault : null;

  const set = (id: string) => d({ type: "routing-patch", patch: { exitDefault: id === AUTO_TARGET ? "" : id } });

  return (
    <span className="tb-item">
      <label htmlFor="routing-default-select" className="dim">Default</label>{" "}
      <Select id="routing-default-select" aria-label="table default" value={s.exitDefault || AUTO_TARGET} onChange={(e) => set(e.target.value)}>
        <option value={AUTO_TARGET}>{AUTO_OPTION_LABEL}</option>
        {gateways.map((g) => (
          <option key={g.nodeId} value={g.nodeId}>{gatewayLabel(g.nodeId, gateways)}</option>
        ))}
        <option value="block">block — refuse everything unmatched</option>
        {localOk && <option value={LOCAL_EXIT}>{LOCAL_OPTION_LABEL}</option>}
        {offlineDefault && <option value={offlineDefault}>{gatewayLabel(offlineDefault, gateways)} — offline</option>}
      </Select>
    </span>
  );
}

// Observation is DERIVED on the server (an enabled domain row starts the capture hot); this switch adds the explicit
// wish to capture without domain rows too, optimistic like the capture panel's own copy of it.
function ObserveSwitch() {
  const s = useStore((x) => ({ observeDns: x.observeDns }), shallowEqual);
  const toggle = useOptimisticRoutingFlag("observeDns", "observeDns", (on) => (on ? "DNS observation on — names are captured" : "DNS observation off — domain rows still capture while they stand"));
  return (
    <span className="tb-item">
      <Switch
        size="sm"
        id="routing-observe-dns"
        ariaLabel="observe DNS"
        checked={s.observeDns}
        title="capture resolved names even without domain rows — the DNS observation panel lists them"
        onChange={(on) => void toggle(on)}
      />{" "}
      <label htmlFor="routing-observe-dns">Observe DNS</label>
    </span>
  );
}

export default function TrafficRulesPanel() {
  const { d, saveTrafficRules, api } = useClient();
  const ask = useConfirm();
  const s = useStore(
    (x) => ({
      rules: x.rules,
      exitDefault: x.exitDefault,
      platform: x.st.platform,
      gateways: x.st.gateways,
      appBlockReason: x.appBlockReason,
    }),
    shallowEqual,
  );
  const dirty = useStore(isTrafficDirty); // memoized on (rules, exitDefault, exitSaved) references — 1 Hz frames cost one pointer compare
  const [testDomain, setTestDomain] = useState("");
  const [testIp, setTestIp] = useState("");
  const [appRow, setAppRow] = useState<string | null>(null); // the app row the inventory picker fills, or "new"
  const [inventory, setInventory] = useState<AppEntry[] | null>(null);

  const localOk = localTargetOffered(s.platform);
  const check = useRoutingCheck(s.rules, s.exitDefault, testDomain, testIp); // the row outlines AND the test verdict: one debounced request
  const asked = testDomain.trim() !== "" || testIp.trim() !== "";
  const { direct, flow } = useMemo(() => {
    const e = localEnd(s.rules);
    return { direct: s.rules.slice(0, e), flow: s.rules.slice(e) };
  }, [s.rules]);

  const openBrowse = async (uid: string) => {
    setAppRow(uid);
    if (inventory === null) {
      try {
        const r = await api<{ apps?: AppEntry[] }>("/api/apps");
        setInventory(r.apps || []);
      } catch {
        setInventory([]); // the modal's empty posture: the row keeps its free-text match anyway
      }
    }
  };

  const discard = async () => {
    const ok = await ask({
      title: "Discard unsaved routing rows?",
      message: "Every row — added, edited, moved, switched — and the Default go back to the last saved table; the observation switch keeps its current value.",
      confirmLabel: "discard",
      danger: true,
    });
    if (ok) d({ type: "discard-exit-edits" });
  };

  return (
    <>
      {/* card-head unification (kit SectionHead): title left, the sub-tab's only save / discard right */}
      <SectionHead
        id="traffic-rules-bar"
        title={<>Traffic rules <ApplyBadge kind="on-save" /></>}
        actions={
          <>
            {dirty && (
              <Button id="discard-traffic-rules" variant="ghost" onClick={() => void discard()}>discard</Button>
            )}
            <Button
              id="save-traffic-rules"
              variant="primary"
              className={dirty ? "dirty" : undefined}
              title={dirty ? "unsaved changes" : "nothing to save"}
              disabled={!dirty}
              onClick={() => void saveTrafficRules()}
            >
              save
            </Button>
          </>
        }
      />

      <GridToolbar className="rules-toolbar">
        <Button id="add-rule-app" variant="ghost" onClick={() => (s.platform?.apps === true ? void openBrowse("new") : d({ type: "rule-add", kind: "app" }))}>+ app row</Button>
        <Button id="add-rule-domain" variant="ghost" onClick={() => d({ type: "rule-add", kind: "domain" })}>+ domain row</Button>
        <Button id="add-rule-ip" variant="ghost" onClick={() => d({ type: "rule-add", kind: "ip" })}>+ ip row</Button>
        <DefaultPicker />
        <ObserveSwitch />
      </GridToolbar>

      <GridToolbar className="er-test" id="rules-test">
        <Input id="test-domain" aria-label="test domain" className="gt-fill" value={testDomain} placeholder="test a domain…" spellCheck="false" onChange={(e) => setTestDomain(e.target.value)} />
        <Input id="test-ip" aria-label="test ip" className="gt-fill mono" value={testIp} placeholder="or an ip…" spellCheck="false" onChange={(e) => setTestIp(e.target.value)} />
        {/* the result line is a permanent auto cell (kit C3: the track shape never changes) — quiet until a test is asked */}
        <span className="dim small" id="test-result">
          {asked ? (check.test ? checkResultLine(check.test.match, s.exitDefault, s.gateways) : "…") : ""}
        </span>
      </GridToolbar>

      <div id="routing-table">
        {direct.length > 0 && (
          <RuleGroup id="rules-direct" title="Direct" meta={<span className="dim small">applied to the destination before the tunnel</span>} enabled expanded>
            {direct.map((r, i) => (
              <RuleRow key={r.uid} rule={r} index={i} total={direct.length} error={check.errors[r.uid]} gateways={s.gateways} localOk={localOk} appBlockReason={s.appBlockReason ?? null} onBrowseApp={s.platform?.apps === true ? (uid) => void openBrowse(uid) : undefined} />
            ))}
          </RuleGroup>
        )}
        {flow.map((r, i) => (
          <RuleRow key={r.uid} rule={r} index={i} total={flow.length} error={check.errors[r.uid]} gateways={s.gateways} localOk={localOk} appBlockReason={s.appBlockReason ?? null} onBrowseApp={s.platform?.apps === true ? (uid) => void openBrowse(uid) : undefined} />
        ))}
        {s.rules.length === 0 && (
          <EmptyState id="rules-empty">
            no rows — every connection leaves through the Default. Add a row to steer, block, or send something out this device.
          </EmptyState>
        )}
      </div>

      <Hint>
        First matching row wins, top to bottom — the order <em>is</em> the policy. Direct rows lead because the OS applies
        them before the tunnel exists; a disabled row is kept and edited but never matches. Rows apply to the live session
        without reconnect, except on hosts without per-destination routing, where they apply at the next connect. Stored
        locally (<code>~/.config/idnet/routing.json</code>); the CLI&apos;s <code>rules</code> command edits the same table.
      </Hint>

      {appRow && (
        <AddAppModal
          inventory={inventory}
          taken={[]}
          gatewayLabel="the routing table"
          failed={false}
          appPaths={s.platform?.appPaths === true}
          onAdd={(id) => {
            if (appRow === "new") d({ type: "rule-add", kind: "app", match: id });
            else d({ type: "rule-update", uid: appRow, patch: { match: id } });
          }}
          onClose={() => setAppRow(null)}
        />
      )}
    </>
  );
}
