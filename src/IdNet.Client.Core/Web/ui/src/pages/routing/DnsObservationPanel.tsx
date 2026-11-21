// The DNS-observation panel inside the "Exit nodes" card: a health dot + headline, the resolver counters and the last few
// observed names. Rendered from the live 1 Hz stats frame — the one routing card that subscribes to stats; without a live `dns` slice (no session) it shows the kit EmptyState instead of the old hidden blank. On a host
// without per-destination routing the page-level #routing-inert banner explains the gate (plan #74 — no per-section hint
// any more). Plan one-routing-table #283: the "rows" count is what the engine observes for — the SAVED enabled domain
// rows (observedRowCount), never the draft and never a disabled row.
import { useMemo } from "react";
import { EmptyState, Section } from "@idnet/ui";
import { shallowEqual, useStore } from "../../store";
import { dnsObsView, observedRowCount } from "../../utils";

export default function DnsObservationPanel() {
  const s = useStore((x) => ({ dns: x.stats?.dns, observeDns: x.observeDns, ruleCount: observedRowCount(x.exitSaved) }), shallowEqual);

  const { obs, recentText } = useMemo(() => {
    const obs = dnsObsView(s.dns, s.observeDns, s.ruleCount);
    const now = Date.now(); // newest first; the ring is capped server-side at IpDomainMap.RecentLimit
    const recentText = obs
      ? (s.dns?.recent || [])
          .slice(0, 5)
          .map((r) => {
            const age = Math.max(0, Math.round((now - new Date(r.atUtc).getTime()) / 1000));
            return `${r.domain} → ${r.firstIp} · ${age}s ago`;
          })
          .join("\n") || "(no observations yet)"
      : "";
    return { obs, recentText };
  }, [s.dns, s.observeDns, s.ruleCount]);

  return (
    <>
      {obs ? (
        <Section inset id="dns-obs">
          <div>
            {/* the dot colour is the one dynamic inline style — it follows the observation health */}
            <span id="dns-obs-dot" style={{ background: obs?.color }}></span> <strong id="dns-obs-head">{obs?.head}</strong>
          </div>
          <div className="dim mono" id="dns-obs-counters">
            {obs?.counters}
          </div>
          <div className="mono dim" id="dns-obs-recent">
            {recentText}
          </div>
        </Section>
      ) : (
        // no stats `dns` slice yet (no session / resolver not running): explain what fills the panel instead of the old hidden blank (plan state-to-action)
        <EmptyState id="dns-obs-empty">DNS observation starts with a session — once the tunnel is live, names resolved through the local resolver show up here.</EmptyState>
      )}
    </>
  );
}
