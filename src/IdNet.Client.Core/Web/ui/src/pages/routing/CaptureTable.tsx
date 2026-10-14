// The captured-domains working surface (plan exit-node-domain-capture / captured-domains-grouping) inside the "Exit nodes"
// card: the observe-only switch, the filter + target pickers, and the family/member table fed by the ~2 s /api/domains
// poll. Its local UI state survives polls and page switches (the page stays mounted, just .hidden). A family/member whose
// suggested pattern is already a rule in the working set carries a "ruled" badge; the sort choice lives in localStorage.
import { useEffect, useMemo, useState, type ReactNode } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { LocalExitOption } from "../../components/GatewayOptions";
import TableWrap from "../../components/TableWrap";
import { useClient } from "../../client";
import { useOptimisticRoutingFlag } from "../../hooks/useOptimisticRoutingFlag";
import { shallowEqual, useStore } from "../../store";
import {
  CAPTURE_RENDER_CAP,
  CAPTURE_SORT_KEY,
  type CaptureSort,
  famCount,
  famLastSeen,
  firstEnabledGw,
  fmtTime,
  gatewayLabel,
  isRuled,
  rulePatternSet,
  sortVisibleFamilies,
  visibleFamilies,
} from "../../utils";
import Hint from "../../components/Hint";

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
      platform: x.st.platform,
      activeGateway: x.st.activeGateway,
      fullTunnel: x.fullTunnel,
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
  const [capGw, setCapGw] = useState("");
  const [sort, setSort] = useState<CaptureSort>(loadSort);
  const pickSort = (v: CaptureSort) => {
    setSort(v);
    localStorage.setItem(CAPTURE_SORT_KEY, v); // client-only preference — never sent to the server
  };

  const gateways = s.gateways || [];
  const meshOnly = !s.fullTunnel; // plan mesh-only-mode: observation and capture-adds are inert while mesh-only

  // A deleted group's pick must not linger in the target selector (vanilla rebuilt the options and kept prev only if present).
  const capGroupExists = !capGroup || s.exitGroups.some((g) => g.name === capGroup);
  useEffect(() => {
    if (!capGroupExists) setCapGroup("");
  }, [capGroupExists]);

  // syncCaptureTarget's prefill: nothing picked yet → the live Connection-page choice, exactly like before groups.
  const targetGroup = capGroup ? s.exitGroups.find((g) => g.name === capGroup) : undefined;
  useEffect(() => {
    if (!targetGroup && capGw === "") setCapGw(s.activeGateway || "");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [capGroup, capGw, s.activeGateway]);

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
        <tr className="cap-family" key={"f" + fam.key}>
          <td>
            <input
              type="checkbox"
              className="cap-gcheck"
              aria-label={`select family ${fam.key}`}
              checked={!!captureGroupSelected[fam.key]}
              title={`one rule for ${fam.key} and ALL its subdomains`}
              onChange={(e) => d({ type: "capture-toggle", familyKey: fam.key, on: e.target.checked })}
            />
          </td>
          <td className="mono">
            <strong>{fam.key}</strong> <span className="dim">×{fam.members.length}</span>
            {isRuled(fam.pattern, ruled) && <> {ruledBadge}</>}
          </td>
          <td className="mono dim">{famCount(fam)}</td>
          <td className="dim mono">{fmtTime(first)}</td>
          <td className="dim mono">{fmtTime(famLastSeen(fam))}</td>
        </tr>,
      );
      for (const dd of shown) {
        if (built >= CAPTURE_RENDER_CAP) {
          hiddenCount++;
          continue;
        }
        built++;
        rows.push(
          <tr className="cap-member" key={"m" + dd.domain}>
            <td>
              <input
                type="checkbox"
                className="cap-check"
                aria-label={`select ${dd.domain}`}
                checked={!!captureSelected[dd.domain]}
                onChange={(e) => d({ type: "capture-toggle", domain: dd.domain, on: e.target.checked })}
              />
            </td>
            <td className="mono">
              {dd.domain}
              {isRuled(dd.suggestedPattern, ruled) && <> {ruledBadge}</>}
            </td>
            <td className="mono dim">{dd.count}</td>
            <td className="dim mono">{fmtTime(dd.firstSeenUtc)}</td>
            <td className="dim mono">{fmtTime(dd.lastSeenUtc)}</td>
          </tr>,
        );
      }
    }
    if (hiddenCount)
      rows.push(
        <tr key="more">
          <td colSpan={5} className="dim">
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
          disabled={meshOnly}
          onChange={(e) => void toggleObserveDns(e.target.checked)}
        />{" "}
        observe-only capture{" "}
        <span className="dim">
          (no rules needed — records every name this machine resolves while connected, so a fresh device can start
          capturing before it has anything to rule)
        </span>{" "}
        <ApplyBadge kind="live" />
      </label>

      <div className="capture-bar">
        <input id="capture-filter" aria-label="filter captured domains" placeholder="filter…" spellCheck="false" value={filter} onChange={(e) => setFilter(e.target.value)} />
        <select id="capture-sort" aria-label="sort captured domains" title="sort families and their members" value={sort} onChange={(e) => pickSort(e.target.value as CaptureSort)}>
          <option value="last">last seen ↓</option>
          <option value="count">count ↓</option>
        </select>
        <select id="capture-group" aria-label="target rule group" title="target rule group for the new rules" value={capGroup} onChange={(e) => setCapGroup(e.target.value)}>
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
        {!targetGroup && (
          // a group target implies its own gateway — this picker is only for new ungrouped rules
          <select
            id="capture-gateway"
            aria-label="gateway for the new ungrouped rules"
            title="gateway for the new ungrouped rules"
            value={capGw || firstEnabledGw(s.platform, gateways)}
            onChange={(e) => setCapGw(e.target.value)}
          >
            <LocalExitOption platform={s.platform} />
            {gateways.map((g) => (
              <option key={g.nodeId} value={g.nodeId}>
                {g.name || g.nodeId?.slice(0, 8)}
              </option>
            ))}
          </select>
        )}
        <button
          id="capture-add"
          className="primary"
          disabled={meshOnly} // plan mesh-only-mode: it writes + saves rules — the editor is inert while mesh-only
          onClick={() => void addSelectedToRules({ groupName: capGroup, gateway: capGw })}
        >
          add selected to rules
        </button>
      </div>

      <TableWrap>
        <table id="capture-table">
          <thead>
            <tr>
              <th className="cap-check-col">
                <input
                  type="checkbox"
                  id="capture-all"
                  aria-label="select all shown families"
                  title="select all shown families"
                  checked={allShownSelected}
                  onChange={(e) => d({ type: "capture-set-families", keys: fams.map(({ fam }) => fam.key), on: e.target.checked })}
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
        members stay individual picks. "add selected" inserts them into the chosen group (or as ungrouped rules for
        the picked gateway) in the table above and saves through the normal path (applies live without reconnect).
        The list is machine-local only (<code>~/.config/idnet/captured-domains.json</code>, 0600 — also read by{" "}
        <code>exit-rules add-from-capture</code>) and starts fresh on every connect.
      </Hint>
    </div>
  );
}
