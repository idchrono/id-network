// The DNS-observation panel inside the "Exit nodes" card: a health dot + headline, the resolver counters and the last few
// observed names. Rendered from the live 1 Hz stats frame — the one routing card that subscribes to stats.
import { useMemo } from "react";
import { shallowEqual, useStore } from "../../store";
import { dnsObsView } from "../../utils";

export default function DnsObservationPanel() {
  const s = useStore((x) => ({ dns: x.stats?.dns, observeDns: x.observeDns, ruleCount: x.exitRules.length }), shallowEqual);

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
    <div id="dns-obs" className={"panel-box" + (obs ? "" : " hidden")}>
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
    </div>
  );
}
