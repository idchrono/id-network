// The Routing page's Traffic rules panel — ONE ordered table (plan one-routing-table #283). Every routing mechanism
// the client has is a row here: app / domain / ip matchers, gateway / local / block actions, first match wins in the
// order you see. The table renders as labeled BANDS (issue #368): one kit RuleGroup per contiguous section of the
// flat order — the pinned DIRECT band for the leading `local` rows (the OS applies them "off the tunnel" before any
// tunnel code runs, so the store keeps them leading and the band says so), a band per exit node named after it, and
// one BLOCK band. The grouping is display-only — utils.ts `sectionize` derives the bands at render time, never
// reordering the rows (the order IS the match priority) — and every band, the Direct one included, folds away behind
// its head chevron (user-directed extension of #368): the collapse pick is ephemeral component state, keyed per band,
// never persisted to the store, routing.json or the wire. The toolbar rides along: "+ add row" buttons, the
// Default selector (the fall-through every unmatched packet takes) and a dry-run test box (domain and/or ip → the
// winning row, POST /api/routing/check — advisory, never a gate on save).
// (#353 retired the Observe DNS switch with the capture surface — observation rides the domain rows themselves.)
//
// One Save / Discard bar for the whole panel: the ROWS and the Default are a draft (isTrafficDirty → the dirty class
// on save, the discard confirm, the nav dot via UnsavedDot). Save is ONE PUT /api/routing { rules, default? } validated
// atomically — `default` present only when the select moved — a 400 writes nothing and keeps the draft. A debounced
// useRoutingCheck outlines rows the server rejects, keyed by client uid, and answers the test box. On hosts without
// per-destination routing the domain/ip rows are kept, not applied (the page-level #routing-inert banner says why; app
// rows still steer the membership) — the editor stays usable, exactly like the old Apps card.
//
// Text mode (issue #366): a table|text toggle on the same panel shows the whole table as grouped plain text
// (pages/routing/routingText.ts — a pure grammar) and accepts edits there; a valid parse compiles WHOLESALE into the
// one draft this bar writes (`rules-replace`), so Save, the dirty bar and the dry run are unchanged — the table editor
// stays, the toggle is a view, not a replacement. The pick persists per browser (localStorage), default table; Save is
// disabled while the text has errors and the table toggle stays blocked until it parses; Discard re-serializes the text
// from the saved snapshot.
import { useEffect, useMemo, useRef, useState } from "react";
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
  InlineNotice,
  Input,
  RuleGroup,
  RuleMember,
  SectionHead,
  SegmentedControl,
  Select,
  Switch,
  Textarea,
  TrashIcon,
  useConfirm,
} from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingCheck } from "../../hooks/useRoutingCheck";
import { shallowEqual, useStore } from "../../store";
import {
  AUTO_OPTION_LABEL,
  AUTO_TARGET,
  LOCAL_EXIT,
  LOCAL_OPTION_LABEL,
  RULE_ACTION_LABEL,
  capacityVerdict,
  checkResultLine,
  gatewayLabel,
  isTrafficDirty,
  localTargetOffered,
  sectionize,
  type RuleSection,
} from "../../utils";
import type { AppEntry, Rule, RuleAction, RuleKind } from "../../types";
import AddAppModal from "./AddAppModal";
import { parseRoutingText, serializeRoutingTable, type ParseError } from "./routingText";

// Text mode (issue #366): the table|text pick persists per browser — the key reads like every other client-only
// preference (store.ts TOKEN_KEY, utils.ts PEER_VIEW_KEY); anything but "text" reads as the table default.
export const RULES_MODE_KEY = "idnet.client.rulesTextMode";
type RulesMode = "table" | "text";

const NO_GATEWAYS: { nodeId: string; name?: string | null }[] = []; // a stable empty list — the selector's null must not churn the parse memos
const NO_ERRORS: ParseError[] = [];
const NO_OVERFLOW: string[] = []; // spec #370: a stable empty list — the state frame's null appSlotOverflow must not churn the row memos

// A parse against the draft it would replace — same rows in the same order (kind / match / action / node / enabled;
// the match compared trimmed, the grammar trims what the table input may hold untrimmed) and the same Default. Ids
// are NOT compared: parsed rows never carry one, and a compile that changes nothing must not churn the draft's uids
// (entering the mode, an external re-sync, a discard, a comment typed — all land here and keep the dirty bar quiet).
function sameAsDraft(res: { rows: { kind: RuleKind; match: string; action: RuleAction; nodeId: string | null; enabled: boolean }[]; default: string }, rules: readonly Rule[], exitDefault: string): boolean {
  return (
    res.default === (exitDefault ?? "") &&
    res.rows.length === rules.length &&
    res.rows.every((r, i) => {
      const d = rules[i]!;
      return r.kind === d.kind && r.match === d.match.trim() && r.action === d.action && (r.nodeId ?? "") === (d.nodeId ?? "") && r.enabled === d.enabled;
    })
  );
}

// One action option list per kind — the ip row's law (no gateway target in this cut) reads straight off the picker,
// and an action stored from a host that allowed it (or a pending platform change) stays renderable.
const actionsFor = (kind: RuleKind, localOk: boolean, current: RuleAction): RuleAction[] =>
  (["gateway", "local", "block"] as const).filter((a) => {
    if (a === "gateway") return kind !== "ip" || current === "gateway";
    if (a === "local") return localOk || current === "local";
    return true;
  });

// F2 (issue #366): the table→text gate's reasons. The switch round-trips the draft through the grammar first
// (serializeRoutingTable → parseRoutingText); a table-legal draft the grammar rejects — an empty match (a fresh
// "+ app row"), a domain regex that does not compile, an ip match that is not a CIDR, a gateway row on a node the
// list no longer knows and the id is not hex — would otherwise land in text mode with a standing parse error and a
// blocked toggle. When the round trip is not clean the panel stays in the table and names the offending row(s) here.
// The parse speaks in TEXT lines; serializeRoutingTable emits one indented row line per draft row in table order, so
// each error's line maps back to the row the table editor shows (a section-header error names every row under it).
interface GateReason {
  rows: number[]; // 1-based draft row numbers the problem is about (empty when no single row — e.g. the Default line)
  message: string;
}
// F3 (issue #366): a refusal's reasons travel WITH the draft they name. The clear effect below lifts them by
// reference once that draft moves under them (an edit, a new fetch); while the draft stands they stay — so the
// mount and re-sync refusals, which snapshot the very draft they refuse, survive the same-flush clear run instead
// of being wiped the instant the external draft change lands.
interface TextGate {
  reasons: GateReason[];
  rules: readonly Rule[]; // the draft the reasons name — the clear's reference comparison
  exitDefault: string;
}
function textGateReasons(ser: string, errors: ParseError[]): GateReason[] {
  const rowAtLine = new Map<number, number>(); // text line → draft row index (0-based)
  const rowsUnderSection = new Map<number, number[]>(); // section-header line → draft row indices below it
  let rowIdx = 0;
  let section: number | null = null;
  const lines = ser.split("\n");
  for (let i = 0; i < lines.length; i++) {
    const raw = lines[i]!;
    const line = i + 1;
    if (raw.trim() === "" || /^\s*#/.test(raw)) continue; // blank / whole-line comment — never a row
    if (/^\s/.test(raw)) {
      rowAtLine.set(line, rowIdx); // an indented row line is the next draft row (serialize writes rows in table order)
      if (section !== null) rowsUnderSection.get(section)!.push(rowIdx);
      rowIdx++;
      continue;
    }
    const content = raw.trim();
    if (/^node\b/.test(content) || content === "this device" || content === "block") {
      section = line; // a section header opens a band of rows
      if (!rowsUnderSection.has(line)) rowsUnderSection.set(line, []);
    } else {
      section = null; // the `default …` line (or anything else at column 0) carries no rows
    }
  }
  return errors.map((e) => {
    const hit = rowAtLine.get(e.line);
    if (hit !== undefined) return { rows: [hit + 1], message: e.message };
    const under = rowsUnderSection.get(e.line);
    if (under && under.length > 0) return { rows: under.map((r) => r + 1), message: e.message };
    return { rows: [], message: e.message };
  });
}

function RuleRow({
  rule,
  canUp,
  canDown,
  error,
  gateways,
  localOk,
  appBlockReason,
  slotOverflow,
  onBrowseApp,
}: {
  rule: Rule;
  canUp: boolean; // the move pair's disabled state rides the GLOBAL order, not the band (issue #368) — the panel's moves memo
  canDown: boolean;
  error?: string;
  gateways: { nodeId: string; name?: string | null }[] | null | undefined;
  localOk: boolean;
  appBlockReason: string | null; // plan refuse-app-block-on-linux #285: this host's block gate reason — the app row's block option is disabled with it as the hint
  slotOverflow: string[]; // spec #370: the LIVE session's slotless node ids (state's appSlotOverflow) — an app row naming one wears the marker
  onBrowseApp?: (uid: string) => void;
}) {
  const { d } = useClient();
  const nodeIds = new Set((gateways || []).map((g) => g.nodeId));
  const offlineNode = rule.action === "gateway" && !!rule.nodeId && !nodeIds.has(rule.nodeId); // a stored node kept renderable while offline
  // spec #370: an APP row whose node got no port slot in the live session — the marker's title carries the banner's
  // own explanation ("their apps follow the domain rules and the Connection page target"), so row and banner say one thing.
  const slotless = rule.kind === "app" && rule.action === "gateway" && !!rule.nodeId && slotOverflow.includes(rule.nodeId);
  return (
    <RuleMember
      className={rule.enabled ? undefined : "off"}
      id={`rule-row-${rule.uid}`}
      actions={
        <>
          <IconButton className="ghost" label="move row up" title="move row up" disabled={!canUp} onClick={() => d({ type: "rule-move", uid: rule.uid, dir: -1 })}><ChevronUpIcon /><span className="btn-label">move row up</span></IconButton>
          <IconButton className="ghost" label="move row down" title="move row down" disabled={!canDown} onClick={() => d({ type: "rule-move", uid: rule.uid, dir: 1 })}><ChevronDownIcon /><span className="btn-label">move row down</span></IconButton>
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
      {slotless && (
        <Badge tone="warn" className="rr-slotless" title="no port slot this session — their apps follow the domain rules and the Connection page target">
          no port slot
        </Badge>
      )}
      {!rule.enabled && <Badge tone="neutral">off</Badge>}
      {error && <div className="rr-error">{error}</div>}
    </RuleMember>
  );
}

// The band's title and meta line (issue #368) — the table's own canonical wordings: the Direct band keeps its words,
// a node band wears the node's display name (gatewayLabel — the id's short form while the node is offline/unknown),
// the unpicked gateway band names the auto target, and the block band says what it refuses.
function bandTitle(sec: RuleSection, gateways: { nodeId: string; name?: string | null }[]): string {
  if (sec.action === "local") return "Direct";
  if (sec.action === "block") return "Block";
  return sec.nodeId ? gatewayLabel(sec.nodeId, gateways) : "Exit node";
}

function bandMeta(sec: RuleSection): string {
  if (sec.action === "local") return "applied to the destination before the tunnel";
  if (sec.action === "block") return "traffic matching these rows is refused";
  return sec.nodeId ? "through exit node" : "no node picked yet — it chooses at connect";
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

export default function TrafficRulesPanel() {
  const { d, saveTrafficRules, api, getState } = useClient();
  const ask = useConfirm();
  const s = useStore(
    (x) => ({
      rules: x.rules,
      exitDefault: x.exitDefault,
      platform: x.st.platform,
      gateways: x.st.gateways,
      appBlockReason: x.appBlockReason,
      appSlotOverflow: x.st.appSlotOverflow,
    }),
    shallowEqual,
  );
  const dirty = useStore(isTrafficDirty); // memoized on (rules, exitDefault, exitSaved) references — 1 Hz frames cost one pointer compare
  const [testDomain, setTestDomain] = useState("");
  const [testIp, setTestIp] = useState("");
  const [appRow, setAppRow] = useState<string | null>(null); // the app row the inventory picker fills, or "new"
  const [inventory, setInventory] = useState<AppEntry[] | null>(null);

  // Text mode (issue #366): the table|text pick reads once at mount (localStorage, default table); the textarea holds
  // the text. Two refs keep the two disciplines apart: `lastSerialized` is the text the panel last WROTE by
  // serializing the draft (the untouched-text anchor — an external draft change re-serializes only while the box still
  // holds exactly that), `lastCompiled` is the text last compiled into the draft (so a gateway-list refresh never
  // re-compiles text that already compiled, and re-entering text mode with an unchanged draft stays silent).
  // F3 (issue #366): the persisted pick round-trips the draft AT MOUNT like the explicit switch does — ONE
  // mount-only serialize∘parse feeds the mode, the seed and the gate reason together, so the three can never
  // disagree. A draft the grammar cannot represent (an out-of-band write left a row it rejects) lands in the TABLE
  // with the gate's named reason instead of opening in text mode with a standing parse error, Save disabled and the
  // table toggle blocked — the refusal switchMode below already gives, at the door. In the current app flow the
  // panel mounts BEFORE the routing fetch lands (the seed is the empty draft), so the refusal that fires for an
  // out-of-band draft is the re-sync's below; this gate covers a mount that lands with a draft already in the
  // store, so the invariant holds wherever text mode is entered.
  const [mount] = useState<{ pick: boolean; seed: string; gate: TextGate | null }>(() => {
    const pick = localStorage.getItem(RULES_MODE_KEY) === "text";
    if (!pick) return { pick, seed: "", gate: null };
    const st = getState();
    const gw = st.st.gateways ?? NO_GATEWAYS;
    const ser = serializeRoutingTable(st.rules, st.exitDefault, gw);
    const round = parseRoutingText(ser, gw);
    return round.ok
      ? { pick, seed: ser, gate: null }
      : { pick, seed: "", gate: { reasons: textGateReasons(ser, round.errors), rules: st.rules, exitDefault: st.exitDefault } };
  });
  const [mode, setMode] = useState<RulesMode>(mount.pick && !mount.gate ? "text" : "table");
  const [text, setText] = useState(() => (mode === "text" ? mount.seed : ""));
  // F2 (issue #366): the table→text gate's inline reasons — set when a switch to text is refused because the draft
  // does not round-trip through the grammar, shown over the table so the offending row(s) can be fixed there. null =
  // nothing refused (the common case); cleared as soon as the draft moves (below) so a stale reason never lingers.
  // F3 (issue #366): the MOUNT snapshot (above) starts here and survives the clear effect's mount run (the snapshot
  // IS the current draft, so the reference comparison keeps it).
  const [textGate, setTextGate] = useState<TextGate | null>(mount.gate);
  // A mount that lands in text mode (the persisted pick, the draft round-trips) seeds the box from the draft before
  // any fetch lands — the two refs START at that text: the untouched-text discipline re-serializes when the routing
  // fetch arrives, and the compile effect's content-identity check keeps the empty draft clean (its parse changes
  // nothing, so nothing lands).
  const lastSerialized = useRef<string | null>(mode === "text" ? text : null);
  const lastCompiled = useRef<string | null>(mode === "text" ? text : null);
  const uidLines = useRef<Map<string, number>>(new Map()); // check-error uid → text line, from the parse that produced the current draft
  const gateways = s.gateways ?? NO_GATEWAYS;

  const localOk = localTargetOffered(s.platform);
  // spec #370 — the two slot moments, both derived here: the DRAFT's verdict (the advisory band's ceiling comes from the
  // host's appExitNodeSlots, never hardcoded) and the LIVE session's slotless nodes (the state frame's appSlotOverflow).
  const slots = s.platform?.appExitNodeSlots ?? null;
  const slotOverflow = s.appSlotOverflow ?? NO_OVERFLOW;
  const verdict = useMemo(() => capacityVerdict(s.rules, slots), [s.rules, slots]);
  const check = useRoutingCheck(s.rules, s.exitDefault, testDomain, testIp); // the row outlines AND the test verdict: one debounced request
  const asked = testDomain.trim() !== "" || testIp.trim() !== "";
  // The bands (issue #368): sectionize partitions the flat draft into contiguous (action, nodeId) runs — display-only,
  // the rows keep their table order. The move pair's disabled state rides the GLOBAL order, not the bands: a row swaps
  // with its neighbour unless the swap would leave the table or cross the Direct boundary (the store's own law —
  // rule-move no-ops exactly here), so a middle-band row keeps working move buttons across band boundaries.
  const sections = useMemo(() => sectionize(s.rules), [s.rules]);
  const moves = useMemo(() => {
    const out = new Map<string, { up: boolean; down: boolean }>();
    s.rules.forEach((r, i) => {
      const prev = i > 0 ? s.rules[i - 1]! : null;
      const next = i < s.rules.length - 1 ? s.rules[i + 1]! : null;
      out.set(r.uid, {
        up: prev !== null && (prev.action === "local") === (r.action === "local"),
        down: next !== null && (next.action === "local") === (r.action === "local"),
      });
    });
    return out;
  }, [s.rules]);

  // The bands' collapse pick (user-directed extension of #368): EVERY band — the leading Direct one included —
  // toggles its body from the kit RuleGroup's head chevron. Ephemeral UI state ONLY — a Set of band identities held
  // here, never in the store, routing.json or the wire; a band absent from the Set is expanded (the default).
  // Identity is the uid of the band's LEADING row: stable while the run keeps its head (row adds/edits/moves inside
  // the band never touch it), distinct for two separate runs of the same node (two bands, two picks), and a band
  // that loses or gains its head row starts expanded instead of inheriting another band's pick — a collapsed band
  // can never flip a different one. (uids are minted per draft load, so a save re-fetch or a wholesale text compile
  // resets the picks to expanded — fine for view state that never leaves the browser.)
  const [collapsedBands, setCollapsedBands] = useState<Set<string>>(new Set());
  const toggleBand = (bandId: string) =>
    setCollapsedBands((prev) => {
      const next = new Set(prev);
      if (next.has(bandId)) next.delete(bandId);
      else next.add(bandId);
      return next;
    });

  // The text's own parse — the error list under the box and the Save/table-toggle gate. Recomputed per edit and per
  // gateway refresh; the dispatch below is what compiles, and it guards on the text reference.
  const parsed = useMemo(() => (mode === "text" ? parseRoutingText(text, gateways) : null), [mode, text, gateways]);
  const textErrors = parsed?.errors ?? NO_ERRORS;
  const textInvalid = mode === "text" && textErrors.length > 0;

  // Every edit in text mode compiles through the grammar: a valid parse lands WHOLESALE in the draft (`rules-replace`
  // — isTrafficDirty, saveTrafficRules and useRoutingCheck then work unchanged, the draft IS the parsed text), an
  // invalid one keeps the last-good draft and shows its lines under the box. A parse that changes NOTHING — entering
  // the mode, an external re-sync, a discard, a comment typed — is recognized by content (sameAsDraft) and NOT
  // dispatched: the dispatch would mint fresh uids for every row — each row loses its DOM and the check hook's
  // uid-keyed errors move — while the content stays put.
  // The uid→line map follows the draft either way, so the check hook's errors stay readable.
  useEffect(() => {
    if (mode !== "text" || text === lastCompiled.current) return;
    lastCompiled.current = text;
    const res = parseRoutingText(text, s.gateways ?? NO_GATEWAYS);
    if (!res.ok) return; // the errors show; the last-good draft stays
    const st = getState();
    if (!sameAsDraft(res, st.rules, st.exitDefault)) {
      d({
        type: "rules-replace",
        rules: res.rows.map((r) => ({ id: "", kind: r.kind, match: r.match, action: r.action, nodeId: r.nodeId, enabled: r.enabled })),
        exitDefault: res.default,
      });
    }
    uidLines.current = new Map(getState().rules.map((r, i) => [r.uid, res.rows[i]?.line ?? 0]));
    // s.gateways rides the parse but not the deps on purpose: a state frame refreshing the gateway list must not
    // re-compile text that already compiled — the guard above holds, and the next edit resolves against the fresh list.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mode, text, d, getState]);

  // The untouched-text discipline (issue #366): while the box still holds exactly what the last serialize wrote, an
  // external draft change — a discard, a save re-fetch, a Default pick on the Connection page — re-serializes the
  // textarea; text the user edited is never overwritten.
  // R2-F1: the draft is read FRESH (getState), NOT from this render's closure. The compile effect above runs FIRST
  // in the same passive-effect flush and may have JUST dispatched the panel's own compile into the store — an
  // edit→revert lands here with text === lastSerialized while the closure still holds the PRE-dispatch draft.
  // Re-serializing that stale draft would overwrite the user's revert, and the two effects would trade stale
  // serializations forever (a non-converging loop). Against the fresh draft the panel's own dispatch serializes
  // back to the very text the box holds — serialize∘parse is the identity on serialized text — so it is a no-op,
  // while a genuinely external change still re-serializes. The closure deps below stay the TRIGGER: the effect
  // re-runs when the store frame it rendered against moved, and the dispatch is synchronous, so by the time this
  // effect runs getState() already sees the compile effect's dispatch.
  useEffect(() => {
    if (mode !== "text" || text !== lastSerialized.current) return;
    const st = getState();
    const gw = st.st.gateways ?? NO_GATEWAYS;
    const ser = serializeRoutingTable(st.rules, st.exitDefault, gw);
    if (ser !== text) {
      // F3 (issue #366): the re-sync is about to write the new draft's serialization into the box — round-trip it
      // first. A draft the grammar cannot represent (an out-of-band write left a row it rejects) must not land in
      // the box as a standing parse error with Save disabled and the table toggle blocked: the panel falls back to
      // the TABLE and names the offending row(s), exactly like the refused switch. The reasons snapshot the draft
      // they name, so the clear effect's same-flush run KEEPS them (it only lifts a reason whose draft moved).
      const round = parseRoutingText(ser, gw);
      if (!round.ok) {
        setTextGate({ reasons: textGateReasons(ser, round.errors), rules: st.rules, exitDefault: st.exitDefault });
        setMode("table");
        return;
      }
      setText(ser);
      lastSerialized.current = ser;
    }
    // s.rules / s.exitDefault / gateways are in the deps ON PURPOSE — they are the trigger that re-runs this effect
    // when the store frame it rendered against moved; the body reads the FRESH draft (getState) instead, so the
    // compile effect's same-flush dispatch is already reflected here.
  }, [mode, text, s.rules, s.exitDefault, gateways, getState]);

  // F2 (issue #366): the gate reason is a snapshot of the draft at the refusal — clear it as soon as the draft MOVES
  // under it (the user edits or removes the offending row) so a stale reason never lingers over the table. F3 (issue
  // #366): "moves under it" is the reference comparison against the draft the reason snapshotted (TextGate) — the
  // MOUNT and re-sync refusals snapshot the very draft they refuse, so the same-flush clear run KEEPS the fresh
  // reason; only a draft that moved since the refusal (a new reference) lifts it. The mount run compares equal and
  // keeps the mount snapshot; a StrictMode double-mount clears nothing either.
  useEffect(() => {
    setTextGate((g) => (g !== null && g.rules === s.rules && g.exitDefault === s.exitDefault ? g : null));
  }, [s.rules, s.exitDefault]);

  // The lines the box complains about: the parse's own errors, then the dry-run check's complaints keyed by uid —
  // mapped through the parse that produced the dispatched draft reference (the hook's sequence counter already drops
  // stale responses; a uid the map never saw renders nowhere). While the text itself has parse errors only those
  // show: the check's complaints key on the LAST-GOOD draft, whose lines belong to the text before the bad edit.
  const lineErrors = useMemo(() => {
    if (textInvalid) return textErrors;
    const out = [...textErrors];
    for (const [uid, message] of Object.entries(check.errors)) {
      const line = uidLines.current.get(uid);
      if (line !== undefined) out.push({ line, message });
    }
    return out.sort((a, b) => a.line - b.line);
  }, [textErrors, textInvalid, check.errors]);

  const switchMode = (next: RulesMode) => {
    if (next === mode) return;
    if (next === "table" && textErrors.length > 0) return; // the table toggle is blocked while the text has errors — fix them or stay
    if (next === "text") {
      // F2 (issue #366): the table→text switch round-trips the draft through the grammar first. A table-legal draft the
      // grammar rejects would land in text mode with a standing parse error and a blocked toggle — stay in the table and
      // name the offending row(s) inline so the user can fix or remove them where the table controls are.
      const ser = serializeRoutingTable(s.rules, s.exitDefault, gateways);
      const round = parseRoutingText(ser, gateways);
      if (!round.ok) {
        setTextGate({ reasons: textGateReasons(ser, round.errors), rules: s.rules, exitDefault: s.exitDefault });
        return;
      }
      setTextGate(null);
      localStorage.setItem(RULES_MODE_KEY, next);
      setText(ser);
      lastSerialized.current = ser; // the compile effect below picks the fresh text up (it guards on the reference)
      setMode(next);
      return;
    }
    localStorage.setItem(RULES_MODE_KEY, next);
    setMode(next);
  };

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
      message: "Every row — added, edited, moved, switched — and the Default go back to the last saved table.",
      confirmLabel: "discard",
      danger: true,
    });
    if (ok) {
      d({ type: "discard-exit-edits" });
      if (mode === "text") {
        // Discard in text mode re-serializes the box from the restored snapshot (issue #366): the text shows the
        // saved table again, and the check map follows the restored draft's fresh uids.
        const st = getState();
        const gw = st.st.gateways ?? NO_GATEWAYS;
        const ser = serializeRoutingTable(st.rules, st.exitDefault, gw);
        setText(ser);
        lastSerialized.current = ser;
        const res = parseRoutingText(ser, gw);
        if (res.ok) uidLines.current = new Map(st.rules.map((r, i) => [r.uid, res.rows[i]?.line ?? 0]));
      }
    }
  };

  return (
    <>
      {/* spec #370 — the two slot moments, panel-level so BOTH the table and the text mode show them. The advisory band
          (draft time): the draft's distinct app→gateway nodes cross this host's slot count — advisory only, Save stays
          enabled (the check endpoint's philosophy: "advisory — never a gate on save"). The overflow banner (runtime):
          the LIVE session's slotless nodes, wording equal to the kernel's own warning (AppGatewaySlots) so log and UI
          say one thing. Both sit above the Save bar; the marker rides the rows they name. */}
      {verdict && (
        <InlineNotice id="rules-capacity" tone="warn">
          {verdict.exceeded + verdict.max} exit nodes — this host gives {verdict.max} of them their own port slot; the rest follow the domain rules and the Connection target
        </InlineNotice>
      )}
      {slotOverflow.length > 0 && slots != null && (
        <InlineNotice id="rules-slot-overflow" tone="warn">
          app groups use more than {slots} exit nodes (routing.json edited by hand?) — {slotOverflow.join(", ")} get no port slot this session: their apps follow the domain rules and the Connection page target
        </InlineNotice>
      )}

      {/* card-head unification (kit SectionHead): title left, the table's only save / discard right */}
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
              title={textInvalid ? "fix the text errors first — the draft keeps the last good parse" : dirty ? "unsaved changes" : "nothing to save"}
              disabled={!dirty || textInvalid}
              onClick={() => void saveTrafficRules()}
            >
              save
            </Button>
          </>
        }
      />

      {/* the table|text toggle (issue #366) leads the toolbar in BOTH modes; the row-add buttons and the Default
          picker are the TABLE editor's controls — in text mode the rows and the `default` line are edited in the
          box instead, so they step aside. The table option stays disabled while the text has errors: fix them or
          stay in text mode. */}
      <GridToolbar className="rules-toolbar">
        <SegmentedControl
          id="rules-mode"
          value={mode}
          ariaLabel="routing table view"
          onChange={switchMode}
          options={[
            { value: "table", label: "table", title: textInvalid ? "fix the text errors first — the table stays blocked" : "edit row by row", disabled: textInvalid },
            { value: "text", label: "text", title: "edit the table as grouped plain text" },
          ]}
        />
        {mode === "table" && (
          <>
            <Button id="add-rule-app" variant="ghost" onClick={() => (s.platform?.apps === true ? void openBrowse("new") : d({ type: "rule-add", kind: "app" }))}>+ app row</Button>
            <Button id="add-rule-domain" variant="ghost" onClick={() => d({ type: "rule-add", kind: "domain" })}>+ domain row</Button>
            <Button id="add-rule-ip" variant="ghost" onClick={() => d({ type: "rule-add", kind: "ip" })}>+ ip row</Button>
            <DefaultPicker />
          </>
        )}
      </GridToolbar>

      {/* F2 (issue #366): the table→text switch is refused while the draft does not round-trip through the grammar —
          the panel stays in the table and names the offending row(s) here, so the user fixes or removes them with the
          table controls right above. Wears the text mode's error list (err colour + 12 px) under the toolbar. */}
      {mode === "table" && textGate && textGate.reasons.length > 0 && (
        <ul className="rules-text-errors" id="rules-text-gate" aria-live="polite">
          {textGate.reasons.map((g, i) => (
            <li key={`${g.rows.join(",")}:${g.message}:${i}`}>
              {g.rows.length === 1 ? `row ${g.rows[0]}: ` : g.rows.length > 1 ? `rows ${g.rows.join(", ")}: ` : ""}
              {g.message}
            </li>
          ))}
        </ul>
      )}

      <GridToolbar className="er-test" id="rules-test">
        <Input id="test-domain" aria-label="test domain" className="gt-fill" value={testDomain} placeholder="test a domain…" spellCheck="false" onChange={(e) => setTestDomain(e.target.value)} />
        <Input id="test-ip" aria-label="test ip" className="gt-fill mono" value={testIp} placeholder="or an ip…" spellCheck="false" onChange={(e) => setTestIp(e.target.value)} />
        {/* the result line is a permanent auto cell (kit C3: the track shape never changes) — quiet until a test is asked */}
        <span className="dim small" id="test-result">
          {asked ? (check.test ? checkResultLine(check.test.match, s.exitDefault, s.gateways) : "…") : ""}
        </span>
      </GridToolbar>

      {mode === "text" ? (
        <>
          {/* the box holds the text verbatim — the compile runs per edit (the effect above); a valid parse lands in
              the draft, an invalid one keeps the last-good draft and lists its lines below. aria-label: the sweep. */}
          <Textarea
            id="rules-text"
            aria-label="routing table as text"
            className="rules-text"
            value={text}
            spellCheck={false}
            rows={18}
            aria-invalid={textInvalid || undefined}
            onChange={(e) => setText(e.target.value)}
          />
          {lineErrors.length > 0 && (
            <ul className="rules-text-errors" id="rules-text-errors" aria-live="polite">
              {lineErrors.map((e, i) => (
                <li key={`${e.line}:${e.message}:${i}`}>line {e.line}: {e.message}</li>
              ))}
            </ul>
          )}
        </>
      ) : (
        <div id="routing-table">
          {/* one band per contiguous section (issue #368) — display-only grouping over the flat order, the rows keep
              their table order inside it. The leading local band keeps the pinned #rules-direct; every other band
              wears a rules-band-<n> id. Every band — Direct included — collapses/expands from its head chevron
              (user-directed extension of #368): the kit RuleGroup's own toggle, keyed by the band's leading-row uid
              (collapsedBands above); the band switch stays rendered but disabled, as before. */}
          {sections.map((sec, i) => {
            const bandId = sec.rows[0]!.uid; // the band's identity for the collapse pick — see collapsedBands above
            return (
              <RuleGroup
                key={`${i}:${sec.key}`}
                id={i === 0 && sec.action === "local" ? "rules-direct" : `rules-band-${i}`}
                dataSection={sec.key}
                title={bandTitle(sec, gateways)}
                meta={<span className="dim small">{bandMeta(sec)}</span>}
                enabled
                expanded={!collapsedBands.has(bandId)}
                onToggleExpanded={() => toggleBand(bandId)}
              >
                {sec.rows.map((r) => (
                  <RuleRow key={r.uid} rule={r} canUp={moves.get(r.uid)!.up} canDown={moves.get(r.uid)!.down} error={check.errors[r.uid]} gateways={s.gateways} localOk={localOk} appBlockReason={s.appBlockReason ?? null} slotOverflow={slotOverflow} onBrowseApp={s.platform?.apps === true ? (uid) => void openBrowse(uid) : undefined} />
                ))}
              </RuleGroup>
            );
          })}
          {s.rules.length === 0 && (
            <EmptyState id="rules-empty">
              no rows — every connection leaves through the Default. Add a row to steer, block, or send something out this device.
            </EmptyState>
          )}
        </div>
      )}

      <Hint>
        First matching row wins, top to bottom — the order <em>is</em> the policy. Direct rows lead because the OS applies
        them before the tunnel exists; a disabled row is kept and edited but never matches. Rows apply to the live session
        without reconnect, except on hosts without per-destination routing; the Default applies at the next connect on every
        host. Stored locally (<code>~/.config/idnet/routing.json</code>); the CLI&apos;s <code>rules</code> command edits the same table.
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
