// The Routing page (Traffic): Traffic rules | DNS observation, with the page head, policy strip, the Internet filter
// card and Local subnets below the sub-tab panels. Every panel stays mounted; only .hidden moves.
import DnsObservationPanel from "./routing/DnsObservationPanel";
import InternetFilterCard from "./routing/InternetFilterCard";
import LocalSubnetsCard from "./routing/LocalSubnetsCard";
import TrafficRulesPanel from "./routing/TrafficRulesPanel";
import { NavBar, PageHeader, Section, Stack, SummaryStrip, SummaryTile } from "@idnet/ui";
import { useClient } from "../client";
import { routingInertHint } from "./connection/routingInert";
import { shallowEqual, type RoutingSub, useStore } from "../store";

const SUB_TABS: { sub: RoutingSub; label: string }[] = [
  { sub: "rules", label: "Traffic rules" },
  { sub: "dns", label: "DNS observation" },
];

// The SummaryTile's spec-voice labels for the four methodologies (plan internet-filter #161).
const FILTER_MODE_LABEL: Record<string, string> = { off: "Off", all: "All", whitelist: "WhiteList", blacklist: "BlackList" };

function TrafficPolicyStrip() {
  const policy = useStore((x) => ({
    appOn: x.appRulesEnabled,
    domainOn: x.domainRulesEnabled,
    apps: x.apps.length,
    rules: x.exitRules.length,
    gateways: x.st.gateways || [],
    filterMode: x.internetFilter.mode,
    filterEntries: x.internetFilter.domains.length + x.internetFilter.cidrs.length,
    refused: x.stats?.cumulative?.drops?.refusedFilter ?? 0,
  }), shallowEqual);
  return (
    <SummaryStrip>
      <SummaryTile label="App rules" value={policy.appOn ? "on" : "off"} tone={policy.appOn ? "accent" : "neutral"} detail={`${policy.apps} apps in ${policy.gateways.length} sections`} />
      <SummaryTile label="Domain rules" value={policy.domainOn ? "on" : "off"} tone={policy.domainOn ? "accent" : "neutral"} detail={`${policy.rules} regex patterns`} />
      <SummaryTile label="Exit sections" value={`${policy.gateways.length}/${policy.gateways.length}`} detail="0 offline · kept editable" />
      {/* the saved filter + its refusal counter (stats drops.refusedFilter) — the applied truth, never the card's draft */}
      <SummaryTile label="Internet filter" value={FILTER_MODE_LABEL[policy.filterMode] || "Off"} tone={policy.filterMode === "off" ? "neutral" : "accent"} detail={`${policy.filterEntries} entries · ${policy.refused.toLocaleString()} refused`} />
    </SummaryStrip>
  );
}

export default function RoutingPage({ hidden }: { hidden: boolean }) {
  const { d } = useClient();
  const routingSub = useStore((x) => x.routingSub);
  const inertHint = useStore((x) => routingInertHint(x.st.platform));
  return (
    <div id="page-routing" className={"single page" + (hidden ? " hidden" : "")}>
      <PageHeader title="Traffic" subtitle="App rules first, then domain rules, then the target picked on Connection. One save writes the whole working set." />
      <Stack gap="md">
        <TrafficPolicyStrip />
        {inertHint && <p id="routing-inert" className="dim hint">{inertHint}</p>}
        <Section>
        <NavBar
          tag="div"
          className="subtabs"
          role="tablist"
          ariaLabel="routing sections"
          items={SUB_TABS.map((t) => ({ id: t.sub, label: t.label, attrs: { id: "subtab-" + t.sub, "data-routing-sub": t.sub } }))}
          current={routingSub}
          onSelect={(id) => d({ type: "page", page: "routing", routingSub: id as RoutingSub })}
        />
        <div id="routing-panel-rules" role="tabpanel" data-routing-panel="rules" aria-labelledby="subtab-rules" className={routingSub === "rules" ? undefined : " hidden"}>
          <TrafficRulesPanel />
        </div>
        <div id="routing-panel-dns" role="tabpanel" data-routing-panel="dns" aria-labelledby="subtab-dns" className={routingSub === "dns" ? undefined : " hidden"}>
          <DnsObservationPanel />
        </div>
        </Section>
        {/* the Internet filter card sits OUTSIDE the sub-tabs: its own one-block save, visible under both sub-tabs */}
        <InternetFilterCard />
        <LocalSubnetsCard />
      </Stack>
    </div>
  );
}
