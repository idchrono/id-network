// The Connection card's "Exit node" setting line — since plan full-tunnel-app-domain-rules the tunnel's TARGET picker: where traffic goes
// that no row of the ONE routing table claims (the table is the Routing page's Traffic rules, plan one-routing-table #283;
// app / domain / ip rows, first match wins). Options: "auto (first available)", the mesh exit-nodes, and "this device (direct)"
// where the host can send traffic out its own internet — per-destination routing (platform.localExit) or a per-app tunnel
// (platform.apps; on Android "this device" means only the selected apps use the tunnel).
// A pick is PERSISTED as ExitNodes.Default (PUT /api/routing { default }: null = auto, "local", a node id) — and that is all
// it does (spec #347): the session's target freezes at connect, so a saved change applies at the NEXT connect (a connected
// session raises the shell's reconnect banner; the picker's row carries the static next-connect ApplyBadge). A collapsed Hint carries
// the one-liner pointing at Routing → Traffic rules — that card's Hint owns the full explanation (plan #102 dedupe), plus this pick's own
// apply semantics (stored, applies at the next connect).
// Plan exit-node-picker-in-connection-card: this was the separate Exit Node card (a section.card-block with its own .net-head and "Exit Node"
// h2, pinned to column 2 of the wide grid), then a single .conn-settings line. Plan #74 (dedupe-hints-glossary-hierarchy) splits the one
// component in two by its `part` prop, mounted and memo()'d separately: "picker" is the label.conn-setting "Exit node" row wrapping
// #gateway-select (the label names the select — no aria-label of its own), rendered inside #connect-bar next to the primary action;
// "status" is #gateway-status / #gateway-local-hint / #gateways-empty as dim hint lines
// plus the explanatory Hint, still in the Connection card's .conn-settings. Each mount keeps the same store
// subscription (the state frame) and its host memo()'s it, so the card's 1 Hz DNS-mode line never re-renders the status lines, a bar
// frame reaches only what it changed, and a state frame never re-renders the card. The picker's row carries a static
// next-connect ApplyBadge (#347): the pick saves and applies at the next connect on every platform now, so a fixed glyph tells the truth.
import { ApplyBadge, EmptyState, Hint, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { AUTO_TARGET, LOCAL_EXIT, gatewayLabel, gatewayStatusLine, localTargetOffered, unmatchedTarget, unmatchedTargetLabel } from "../../utils";
import { exitRoleActive } from "./exitRole";
import { heroExitLine } from "./StatusHero";

// the old visible label ("Unmatched traffic goes to") survives as the line's tooltip; the line itself reads "Exit node"
export const TITLE = "Where unmatched traffic goes — traffic no row of the routing table claims";

export default function ExitNodeSetting({ part }: { part: "picker" | "status" | "control" }) {
  const { d, api, toast, getState } = useClient();
  const s = useStore((x) => ({ st: x.st, exitDefault: x.exitDefault }), shallowEqual);

  const st = s.st;
  // Plan exit-node-role honesty (#181): the ROLE forwards — it never picks an exit target. Every part of this setting
  // (ConnectBar picker, settings control, status mirror) renders nothing while the role stands; the hero's EXIT NODE chip
  // is the honest mode indicator instead. A role that cannot meaningfully differ from "nothing to configure" here.
  if (exitRoleActive(st)) {
    return null;
  }

  const up = st.state === "connected";
  const gateways = st.gateways || [];
  const localOffered = localTargetOffered(st.platform);
  const appsOnlyLocal = localOffered && st.platform?.localExit !== true; // Android: "this device" = only the selected apps use the tunnel

  const target = unmatchedTarget(s.exitDefault);
  // keep a stored target renderable: a currently offline node, or "this device" stored where this host cannot offer it
  const offlineDefault = target !== AUTO_TARGET && target !== LOCAL_EXIT && !gateways.some((g) => g.nodeId === target) ? target : null;
  const showLocal = localOffered || target === LOCAL_EXIT;
  // auto: what the live session actually picked (shared with the status hero's exit line); an explicit target: that target
  const live = target === AUTO_TARGET ? gatewayStatusLine(st) : "";
  const gatewayStatus = live || `unmatched traffic → ${unmatchedTargetLabel(target, gateways)}`;
  // plan #92 dedupe, fixed by plan #101 C-5: the hero prints gatewayStatusLine(st) for ANY target, so the mirror defers to the
  // hero's own exported rule (heroExitLine — connected, non-empty line) instead of the old auto-target-only guess that left
  // the explicit target printed three times. Everything the hero hides (idle, or a connected frame whose line is
  // empty) keeps its single card copy.
  const heroShowsLive = heroExitLine(st) !== "";

  const pickTarget = async (id: string) => {
    const def = id === AUTO_TARGET ? null : id;
    const saved = getState().exitSaved.default; // the server's Default as the store last read it — read BEFORE the persist below moves it
    try {
      await api("/api/routing", { method: "PUT", body: JSON.stringify({ default: def }) }); // plan one-routing-table #283: the table's Default — the routing page's toolbar writes the same slot
      d({ type: "routing-default-persisted", value: def ?? "" }); // written NOW: the table's folded Save must not see it as its own unsaved Default
      // #347: the target froze at connect — a saved change rides the shell's banner (the reducer ignores it while idle).
      // A re-pick of what is ALREADY saved is server-silent: the next connect freezes the same target, so it raises
      // nothing — the same gate the toolbar's Save uses for its Default slot (App.tsx `defaultMoved`).
      if ((def ?? "") !== saved) d({ type: "reconnect-pending", reason: "exit-node" });
      toast("exit node saved — applies at the next connect");
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  const select = (
    <Select id="gateway-select" aria-label="exit node" value={target} onChange={(e) => void pickTarget(e.target.value)}>
      <option value={AUTO_TARGET}>auto (first available)</option>
      {gateways.map((g) => (
        <option key={g.nodeId} value={g.nodeId}>
          {g.name || g.nodeId?.slice(0, 8) || g.nodeId} ({g.overlayIp || ""})
        </option>
      ))}
      {offlineDefault && <option value={offlineDefault}>{gatewayLabel(offlineDefault, gateways)} (offline)</option>}
      {showLocal && (
        <option
          value={LOCAL_EXIT}
          disabled={!localOffered}
          title={
            !localOffered
              ? `not available on ${st.platform?.name || "this device"}${st.platform?.localExitReason ? ` — ${st.platform.localExitReason.trim()}` : ""}`
              : appsOnlyLocal
                ? "only the selected apps use the tunnel"
                : "this device's own internet — direct, outside the mesh"
          }
        >
          this device (direct)
        </option>
      )}
    </Select>
  );

  if (part === "picker") {
    return (
      <label htmlFor="gateway-select" className="conn-setting" title={TITLE}>
        Exit node {select}
      </label>
    );
  }
  // #347: the settings row's picker carries the static next-connect ApplyBadge — the pick saves and applies at the next
  // connect on every platform now (the same cell shape the Transport row's badge rides).
  if (part === "control")
    return (
      <>
        {select} <ApplyBadge kind="next-connect" />
      </>
    );

  return (
    <>
      {/* the status keeps its mono look (like #dns-mode-line); the other two are plain dim hint lines.
          The hero's #hero-exit carries the exit line whenever heroExitLine shows it (any target) — no second copy here (plan #101). */}
      {!heroShowsLive && (
        <p id="gateway-status" className="dim hint mono">
          {gatewayStatus}
        </p>
      )}
      {appsOnlyLocal && (
        <p id="gateway-local-hint" className="dim hint">
          this device (direct): only the selected apps use the tunnel
        </p>
      )}
      {up && gateways.length === 0 && target !== LOCAL_EXIT && (
        <EmptyState id="gateways-empty" className="hint">
          no exit-nodes in the mesh right now — traffic for the tunnel has nowhere to leave.
        </EmptyState>
      )}
      <Hint>
        One ordered table decides: the first row that matches takes the traffic, and everything no row claims goes to the
        target picked here — the Default of Routing → Traffic rules, the whole explanation lives there. The pick saves and
        applies at the next connect; a connected session keeps the target it connected with until you reconnect. On connection
        loss internet stays blocked (LAN only) while a tunnel exit is selected — “this device” never blocks.
      </Hint>
    </>
  );
}
