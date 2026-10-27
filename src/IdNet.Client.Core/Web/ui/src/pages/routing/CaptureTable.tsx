// The captured-domains working surface (plan exit-node-domain-capture / captured-domains-grouping) inside the "Exit nodes"
// card: the observe-only switch, the filter + target pickers, and the family/member table fed by the ~2 s /api/domains
// poll. Its local UI state survives polls and page switches (the page stays mounted, just .hidden). A family/member whose
// suggested pattern is already a rule in the working set carries a "ruled" badge; the sort choice lives in localStorage.
import { useEffect, useMemo, useState, type ReactNode } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import TableWrap from "../../components/TableWrap";
import { useClient } from "../../client";
import { useOptimisticRoutingFlag } from "../../hooks/useOptimisticRoutingFlag";
import { shallowEqual, useStore } from "../../store";
import { CAPTURE_RENDER_CAP, CAPTURE_SORT_KEY, type CaptureSort, famCount, famLastSeen, fmtTime, gatewayLabel, isRuled, rulePatternSet, sortVisibleFamilies, visibleFamilies } from "../../utils";
import Hint from "../../components/Hint";
import { routingInertHint } from "../connection/meshOnly";

const ruledBadge = <span className="badge" title="a rule with exactly this pattern is already in the table above">ruled</span>;
const loadSort = (): CaptureSort => (localStorage.getItem(CAPTURE_SORT_KEY) === "count" ? "count" : "last");

// The live capture counter comes from the 1 Hz stats frame — its own tiny subscriber, so a frame never re-renders the table.
function CaptureCount() {
  const capCount = useStore((x) => x.stats?.dns?.capturedDomainCount || 0);
  return (
    <span id="capture-count" className={"badge key" + (capCount > 0 ? "" : " hidden")}>
      {String(capCount)}
    </span>
  );
}

export default function CaptureTable() {
  const { d, api, toast, addSelectedToRules } = useClient();
  const s = useStore(
    (x) => ({
      gateways: x.st.gateways,
      routeMode: x.routeMode,
      platform: x.st.platform,
      observeDns: x.observeDns,
      exitGroups: x.exitGroups,
      exitRules: x.exitRules, // the "ruled" badge — an edit re-renders this table, a stats frame does not
      capturedDomains: x.capturedDomains,
      captureSelected: x.captureSelected,
      captureGroupSelected: x.captureGroupSelected,
    }),
    shallowEqual,
  );

  // Capture section local UI state — survives polls and page switches (the page stays mounted, just .hidden).
  const [filter, setFilter] = useState("");
  const [capGroup, setCapGroup] = useState("");
  const [sort, setSort] = useState<CaptureSort>(loadSort);
  const pickSort = (v: CaptureSort) => {
    setSort(v);
    localStorage.setItem(CAPTURE_SORT_KEY, v); // client-only preference — never sent to the server
  };

  const gateways = s.gateways || [];
  const inertHint = routingInertHint(s.routeMode, s.platform); // plan full-tunnel-app-domain-rules: observation and capture-adds act in Full tunnel, not in Mesh only
  const inert = inertHint !== null;

  // The target is always an EXISTING group now (a group implies its own gateway — there is no separate picker): a deleted or
  // renamed pick must not linger, and with nothing valid picked the selector falls back to the FIRST group, like the old
  // uncontrolled select auto-showed its first option. Zero groups → "" stays selected and "add selected" will toast instead of appending anything.
  useEffect(() => {
    if (!capGroup || !s.exitGroups.some((g) => g.name === capGroup)) setCapGroup(s.exitGroups[0]?.name ?? "");
  }, [capGroup, s.exitGroups]);

  // the picked group's gateway for the "→ …" note next to the picker (its rules all leave through it)
  const targetGroup = capGroup ? s.exitGroups.find((g) => g.name === capGroup) : undefined;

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
  const toggleObserveDns = useOptimisticRoutingFlag("observeDns", "observeDns", (on) =>
    on
      ? "observe-only capture ON — every name this machine resolves is recorded (machine-local only, cleared each connect); a live session picks it up without reconnect"
      : "observe-only capture off",
  );

  const fams = useMemo(() => sortVisibleFamilies(visibleFamilies(s.capturedDomains, filter), sort), [s.capturedDomains, filter, sort]);
  const ruled = useMemo(() => rulePatternSet(s.exitRules), [s.exitRules]);
  const allShownSelected = fams.length > 0 && fams.every(({ fam }) => s.captureGroupSelected[fam.key]);

  const { captureSelected, captureGroupSelected } = s;
  const captureRows = useMemo(() => {
    const rows: ReactNode[] = [];
    let built = 0;
    let hiddenCount = 0;
    for (const { fam, shown } of fams) {
      if (built >= CAPTURE_RENDER_CAP) {
        hiddenCount += shown.length; // a pathological round can hold up to 10k names — never build that many rows at once
        continue;
      }
      const first = fam.members.reduce((m, dd) => (dd.firstSeenUtc < m ? dd.firstSeenUtc : m), fam.members[0].firstSeenUtc);
      rows.push(
        // a family row is a section header in the compact card layout (.rt-section); its members below are the cards
        <tr className="cap-family rt-section" role="row" key={"f" + fam.key}>
          <td role="cell" data-label="">
            <input
              type="checkbox"
              className="cap-gcheck"
              aria-label={`select family ${fam.key}`}
              checked={!!captureGroupSelected[fam.key]}
              title={`one rule for ${fam.key} and ALL its subdomains`}
              onChange={(e) => d({ type: "capture-toggle", familyKey: fam.key, on: e.target.checked })}
            />
          </td>
          <td role="cell" data-label="domain" className="mono">
            <strong>{fam.key}</strong> <span className="dim">×{fam.members.length}</span>
            {isRuled(fam.pattern, ruled) && <> {ruledBadge}</>}
          </td>
          <td role="cell" data-label="count" className="mono dim">{famCount(fam)}</td>
          <td role="cell" data-label="first seen" className="dim mono">{fmtTime(first)}</td>
          <td role="cell" data-label="last seen" className="dim mono">{fmtTime(famLastSeen(fam))}</td>
        </tr>,
      );
      for (const dd of shown) {
        if (built >= CAPTURE_RENDER_CAP) {
          hiddenCount++;
          continue;
        }
        built++;
        rows.push(
          <tr className="cap-member" role="row" key={"m" + dd.domain}>
            <td role="cell" data-label="">
              <input
                type="checkbox"
                className="cap-check"
                aria-label={`select ${dd.domain}`}
                checked={!!captureSelected[dd.domain]}
                onChange={(e) => d({ type: "capture-toggle", domain: dd.domain, on: e.target.checked })}
              />
            </td>
            <td role="cell" data-label="domain" className="mono">
              {dd.domain}
              {isRuled(dd.suggestedPattern, ruled) && <> {ruledBadge}</>}
            </td>
            <td role="cell" data-label="count" className="mono dim">{dd.count}</td>
            <td role="cell" data-label="first seen" className="dim mono">{fmtTime(dd.firstSeenUtc)}</td>
            <td role="cell" data-label="last seen" className="dim mono">{fmtTime(dd.lastSeenUtc)}</td>
          </tr>,
        );
      }
    }
    if (hiddenCount)
      rows.push(
        <tr key="more" role="row">
          <td role="cell" data-label="" colSpan={5} className="dim">
            …and {hiddenCount} more — narrow the filter
          </td>
        </tr>,
      );
    return rows;
  }, [d, fams, captureSelected, captureGroupSelected, ruled]);

  return (
    <div id="capture" className="panel-box">
      <div className="net-head">
        <strong>Captured domains</strong>
        <CaptureCount />
        <span className="spacer"></span>
        <button id="capture-clear" className="ghost" onClick={() => void clearCaptured()}>
          clear list
        </button>
      </div>

      <label className="toggle-line">
        <input
          type="checkbox"
          id="observe-dns"
          checked={s.observeDns}
          disabled={inert}
          onChange={(e) => void toggleObserveDns(e.target.checked)}
        />{" "}
        observe-only capture{" "}
        <span className="dim">
          (no rules needed — records every name this machine resolves while connected, so a fresh device can start
          capturing before it has anything to rule)
        </span>{" "}
        <ApplyBadge kind="live" />
      </label>
      {inert && (
        <p id="capture-inert" className="dim hint">
          {inertHint}
        </p>
      )}

      <div className="capture-bar">
        <input id="capture-filter" aria-label="filter captured domains" placeholder="filter…" spellCheck="false" value={filter} onChange={(e) => setFilter(e.target.value)} />
        <select id="capture-sort" aria-label="sort captured domains" title="sort families and their members" value={sort} onChange={(e) => pickSort(e.target.value as CaptureSort)}>
          <option value="last">last seen ↓</option>
          <option value="count">count ↓</option>
        </select>
        {/* existing groups only — a rule can no longer be ungrouped, and the picked group's gateway applies to every new row */}
        <select id="capture-group" aria-label="target rule group" title="target rule group for the new rules (its exit-node applies)" value={capGroup} onChange={(e) => setCapGroup(e.target.value)}>
          {s.exitGroups.map((g) => (
            <option key={g.uid} value={g.name}>
              {g.name}
            </option>
          ))}
        </select>
        <span id="capture-target-note" className={"dim mono" + (targetGroup ? "" : " hidden")}>
          {targetGroup ? `→ ${gatewayLabel(targetGroup.gateway, gateways)}` : ""}
        </span>
        <button
          id="capture-add"
          className="primary"
          disabled={inert} // it writes + saves rules — the editor is inert in Mesh only (plan full-tunnel-app-domain-rules); with zero groups a click toasts "create a group first" (App.addSelectedToRules) instead of appending anything
          onClick={() => void addSelectedToRules({ groupName: capGroup })}
        >
          add selected to rules
        </button>
      </div>

      <TableWrap>
        <table id="capture-table" className="rt" role="table">
          <thead role="rowgroup">
            <tr role="row">
              <th role="columnheader" className="cap-check-col">
                <input
                  type="checkbox"
                  id="capture-all"
                  aria-label="select all shown families"
                  title="select all shown families"
                  checked={allShownSelected}
                  onChange={(e) => d({ type: "capture-set-families", keys: fams.map(({ fam }) => fam.key), on: e.target.checked })}
                />
              </th>
              <th role="columnheader">domain</th>
              <th role="columnheader" className="mono dim">count</th>
              <th role="columnheader" className="dim">first seen</th>
              <th role="columnheader" className="dim">last seen</th>
            </tr>
          </thead>
          <tbody role="rowgroup">{captureRows}</tbody>
        </table>
      </TableWrap>
      {fams.length === 0 && (
        <p id="capture-empty" className="dim">
          nothing captured yet — turn on observe-only capture (or add a rule) and run the app whose traffic you want to
          route.
        </p>
      )}

      <Hint>
        Names are grouped into families by registrable domain (<code>mail.google.com</code> and{" "}
        <code>www.google.com</code> under <code>google.com</code>, per the Public Suffix List — so{" "}
        <code>bbc.co.uk</code>, never <code>co.uk</code>). A checked <strong>family</strong> becomes ONE rule{" "}
        <code>(?:^|\.)google\.com$</code> that routes the whole family — the domain and EVERY subdomain, including
        ones not captured yet; a checked <strong>member</strong> row becomes a narrow rule <code>(?:^|\.)domain$</code>{" "}
        for just that name and its own subdomains, never a parent. The header box selects all shown families only;
        members stay individual picks. "add selected" inserts them into the chosen group in the table above (its exit-node
        applies to every new rule) and saves through the normal path (applies live without reconnect).
        The list is machine-local only (<code>~/.config/idnet/captured-domains.json</code>, 0600 — also read by{" "}
        <code>exit-rules add-from-capture</code>) and starts fresh on every connect.
      </Hint>
    </div>
  );
}
