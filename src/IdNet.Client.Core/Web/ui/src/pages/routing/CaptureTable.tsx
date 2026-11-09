// The captured-domains working surface (plan exit-node-domain-capture / captured-domains-grouping) inside the "Exit nodes"
// card: the observe-only switch, the filter + target pickers, and the family/member table fed by the ~2 s /api/domains
// poll. Its local UI state survives polls and page switches (the page stays mounted, just .hidden). A family/member whose
// suggested pattern is already a rule in the working set carries a "ruled" badge; the sort choice lives in localStorage.
import { useEffect, useMemo, useState, type ReactNode } from "react";
import { ApplyBadge, Badge, Button, EmptyState, Hint, Input, Section, SectionHead, Select, SettingLine, Table, TableWrap, Td, Th, Tr, TrSection } from "@idnet/ui";
import { useClient } from "../../client";
import { useOptimisticRoutingFlag } from "../../hooks/useOptimisticRoutingFlag";
import { shallowEqual, useStore } from "../../store";
import { downloadBlob, isNativeMode } from "../../transport";
import { CAPTURE_RENDER_CAP, CAPTURE_SORT_KEY, type CaptureSort, famCount, famLastSeen, fmtTime, gatewayLabel, isRuled, rulePatternSet, sortVisibleFamilies, visibleFamilies } from "../../utils";
import { routingInertHint } from "../connection/meshOnly";

const ruledBadge = <Badge title="a rule with exactly this pattern is already in the table above">ruled</Badge>;
const loadSort = (): CaptureSort => (localStorage.getItem(CAPTURE_SORT_KEY) === "count" ? "count" : "last");
const stamp = (): string => new Date().toISOString().replace(/[:.]/g, "-"); // the kit LogManagement's download-stamp shape

// The live capture counter comes from the 1 Hz stats frame — its own tiny subscriber, so a frame never re-renders the table.
function CaptureCount() {
  const capCount = useStore((x) => x.stats?.dns?.capturedDomainCount || 0);
  return (
    <Badge id="capture-count" tone="accent" className={capCount > 0 ? undefined : "hidden"}>
      {String(capCount)}
    </Badge>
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
  const inert = routingInertHint(s.routeMode, s.platform) !== null; // plan full-tunnel-app-domain-rules: observation and capture-adds act in Full tunnel, not in Mesh only (plan #74: the why is the page-level #routing-inert banner)

  // The target is always an EXISTING group now (a group implies its own gateway — there is no separate picker): a deleted or
  // renamed pick must not linger, and with nothing valid picked the selector falls back to the FIRST group, like the old
  // uncontrolled select auto-showed its first option. Zero groups → the picker is replaced by the "create a group in Domain
  // rules →" control and "add selected" is disabled; App's "create a group first" toast guard stays as the stale-pick backstop.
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

  // The export of the CURRENT filter of the captured list (plan #74 approach 7): one line per member
  // `domain<TAB>count<TAB>suggestedPattern` with a `# family<TAB>family pattern` header line — drop the # lines and the rest
  // is clean TSV. The bridge seam (spec #99) goes first: in the native shell downloadBlob streams those bytes to the shell —
  // that WebView silently drops blob: anchor clicks — while a browser (isNativeMode() false, exactly what downloadBlob
  // answers false to) runs the anchor dance below synchronously, exactly as it always did (object URL + click + revoke,
  // like the kit LogManagement's downloads). A bridge FAILURE only toasts once: the seam already aborted the half-saved
  // session, and an anchor retry must never add a second save. Purely local and writes nothing, so it is NOT gated by
  // `inert` — only by having nothing to export (nothing captured, or the filter shows nothing).
  const exportCaptured = (): void => {
    const lines: string[] = [];
    for (const { fam, shown } of fams) {
      lines.push(`# ${fam.key}\t${fam.pattern}`);
      for (const dd of shown) lines.push(`${dd.domain}\t${String(dd.count)}\t${dd.suggestedPattern}`);
    }
    const blob = new Blob([lines.join("\n") + "\n"], { type: "text/plain;charset=utf-8" });
    const fileName = `idnet-captured-${stamp()}.txt`;
    if (isNativeMode()) {
      void downloadBlob(fileName, "text/plain;charset=utf-8", blob).catch((e) => toast(`download failed: ${(e as Error).message}`, true));
      return; // the bridge owns the save from here — the anchor dance below is browser-only
    }
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  };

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
        // a family row is the kit TrSection (its rt-section class is the compact card-layout hook); its members below are the cards
        <TrSection className="cap-family" key={"f" + fam.key}>
          <Td>
            <Input
              type="checkbox"
              className="cap-gcheck"
              aria-label={`select family ${fam.key}`}
              checked={!!captureGroupSelected[fam.key]}
              title={`one rule for ${fam.key} and ALL its subdomains`}
              onChange={(e) => d({ type: "capture-toggle", familyKey: fam.key, on: e.target.checked })}
            />
          </Td>
          <Td label="domain" className="mono">
            <strong>{fam.key}</strong> <span className="dim">×{fam.members.length}</span>
            {isRuled(fam.pattern, ruled) && <> {ruledBadge}</>}
          </Td>
          <Td label="count" className="mono dim">{famCount(fam)}</Td>
          <Td label="first seen" className="dim mono">{fmtTime(first)}</Td>
          <Td label="last seen" className="dim mono">{fmtTime(famLastSeen(fam))}</Td>
        </TrSection>,
      );
      for (const dd of shown) {
        if (built >= CAPTURE_RENDER_CAP) {
          hiddenCount++;
          continue;
        }
        built++;
        rows.push(
          <Tr className="cap-member" key={"m" + dd.domain}>
            <Td>
              <Input
                type="checkbox"
                className="cap-check"
                aria-label={`select ${dd.domain}`}
                checked={!!captureSelected[dd.domain]}
                onChange={(e) => d({ type: "capture-toggle", domain: dd.domain, on: e.target.checked })}
              />
            </Td>
            <Td label="domain" className="mono">
              {dd.domain}
              {isRuled(dd.suggestedPattern, ruled) && <> {ruledBadge}</>}
            </Td>
            <Td label="count" className="mono dim">{dd.count}</Td>
            <Td label="first seen" className="dim mono">{fmtTime(dd.firstSeenUtc)}</Td>
            <Td label="last seen" className="dim mono">{fmtTime(dd.lastSeenUtc)}</Td>
          </Tr>,
        );
      }
    }
    if (hiddenCount)
      rows.push(
        <Tr key="more">
          <Td colSpan={5} className="dim">
            …and {hiddenCount} more — narrow the filter
          </Td>
        </Tr>,
      );
    return rows;
  }, [d, fams, captureSelected, captureGroupSelected, ruled]);

  return (
    <Section inset id="capture">
      <SectionHead
        title="Captured domains"
        actions={
          <>
            <Button id="capture-export" variant="ghost" disabled={fams.length === 0} title="the list as shown (current filter) as a .txt — domain, count, suggested pattern per line" onClick={exportCaptured}>
              export
            </Button>
            <Button id="capture-clear" variant="ghost" onClick={() => void clearCaptured()}>
              clear list
            </Button>
          </>
        }
      >
        <CaptureCount />
      </SectionHead>

      <SettingLine>
        <Input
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
      </SettingLine>

      <div className="capture-bar">
        <Input id="capture-filter" aria-label="filter captured domains" placeholder="filter…" spellCheck="false" value={filter} onChange={(e) => setFilter(e.target.value)} />
        <Select id="capture-sort" aria-label="sort captured domains" title="sort families and their members" value={sort} onChange={(e) => pickSort(e.target.value as CaptureSort)}>
          <option value="last">last seen ↓</option>
          <option value="count">count ↓</option>
        </Select>
        {/* existing groups only — every rule belongs to a group, and the picked group's gateway applies to every new row.
            Zero groups: there is nothing to pick, so the select and its gateway note give way to a control that walks the
            user to Domain rules (plan #74) — dispatched through the store's own sub-tab path, exactly the NavBar's onSelect */}
        {s.exitGroups.length > 0 ? (
          <>
            <Select id="capture-group" aria-label="target rule group" title="target rule group for the new rules (its exit-node applies)" value={capGroup} onChange={(e) => setCapGroup(e.target.value)}>
              {s.exitGroups.map((g) => (
                <option key={g.uid} value={g.name}>
                  {g.name}
                </option>
              ))}
            </Select>
            <span id="capture-target-note" className={"dim mono" + (targetGroup ? "" : " hidden")}>
              {targetGroup ? `→ ${gatewayLabel(targetGroup.gateway, gateways)}` : ""}
            </span>
          </>
        ) : (
          <Button
            id="capture-create-group"
            variant="ghost"
            title="until the first group exists there is nowhere to add a rule — opens Traffic rules, where groups are made"
            onClick={() => d({ type: "page", page: "routing", routingSub: "rules" })}
          >
            create a group in Domain rules →
          </Button>
        )}
        <Button
          id="capture-add"
          variant="primary"
          disabled={inert || s.exitGroups.length === 0} // it writes + saves rules — inert in Mesh only (plan full-tunnel-app-domain-rules); zero groups → nothing to add to, the button itself says so (App's "create a group first" toast stays as the stale-pick backstop)
          onClick={() => void addSelectedToRules({ groupName: capGroup })}
        >
          add selected to rules
        </Button>
      </div>

      <TableWrap>
        <Table
          id="capture-table"
          columns={[
            <Th className="cap-check-col">
              <Input
                type="checkbox"
                id="capture-all"
                aria-label="select all shown families"
                title="select all shown families"
                checked={allShownSelected}
                onChange={(e) => d({ type: "capture-set-families", keys: fams.map(({ fam }) => fam.key), on: e.target.checked })}
              />
            </Th>,
            "domain",
            <Th className="mono dim">count</Th>,
            <Th className="dim">first seen</Th>,
            <Th className="dim">last seen</Th>,
          ]}
        >
          {captureRows}
        </Table>
      </TableWrap>
      {fams.length === 0 && (
        <EmptyState id="capture-empty">
          nothing captured yet — turn on observe-only capture (or add a rule) and run the app whose traffic you want to
          route.
        </EmptyState>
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
    </Section>
  );
}
