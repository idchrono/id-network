// The DNS-observation panel inside the "Exit nodes" card: a health dot + headline, the resolver counters and the last few
// observed names. Rendered from the live 1 Hz stats frame — the one routing card that subscribes to stats. Plan
// full-tunnel-app-domain-rules: observation runs in Full tunnel; in Mesh only the panel shows the mesh-only hint instead. Plan
// traffic-rules-switches: the "active rules" count is what the engine observes for — the SAVED rules that apply (appliedRuleCount: Domain
// rules on, the rule's group on), never the draft and never a kept-but-off rule.
import { useMemo } from "react";
import { Section } from "@idnet/ui";
import { shallowEqual, useStore } from "../../store";
import { appliedRuleCount, dnsObsView } from "../../utils";
import { routingInertHint } from "../connection/meshOnly";

export default function DnsObservationPanel() {
  const s = useStore((x) => ({ dns: x.stats?.dns, observeDns: x.observeDns, ruleCount: appliedRuleCount(x.exitSaved), routeMode: x.routeMode, platform: x.st.platform }), shallowEqual);
  const inertHint = routingInertHint(s.routeMode, s.platform);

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
      {inertHint && (
        <p id="dns-obs-inert" className="dim hint">
          {inertHint}
        </p>
      )}
      <Section inset id="dns-obs" className={obs ? undefined : "hidden"}>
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
    </>
  );
}
