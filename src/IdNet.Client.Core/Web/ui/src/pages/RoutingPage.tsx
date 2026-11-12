// The Routing page (Traffic): Traffic rules | DNS observation, with the page head, policy strip and
// Local subnets below the sub-tab panels. Every panel stays mounted; only .hidden moves.
import DnsObservationPanel from "./routing/DnsObservationPanel";
import LocalSubnetsCard from "./routing/LocalSubnetsCard";
import TrafficRulesPanel from "./routing/TrafficRulesPanel";
import { NavBar, PageHeader, Section, Stack, SummaryStrip, SummaryTile } from "@idnet/ui";
import { useClient } from "../client";
import { routingInertHint } from "./connection/meshOnly";
import { shallowEqual, type RoutingSub, useStore } from "../store";

const SUB_TABS: { sub: RoutingSub; label: string }[] = [
  { sub: "rules", label: "Traffic rules" },
  { sub: "dns", label: "DNS observation" },
];

function TrafficPolicyStrip() {
  const policy = useStore((x) => ({
    appOn: x.appRulesEnabled,
    domainOn: x.domainRulesEnabled,
    apps: x.apps.length,
    rules: x.exitRules.length,
    gateways: x.st.gateways || [],
    routeMode: x.routeMode,
  }), shallowEqual);
  return (
    <SummaryStrip>
      <SummaryTile label="App rules" value={policy.appOn ? "on" : "off"} tone={policy.appOn ? "accent" : "neutral"} detail={`${policy.apps} apps in ${policy.gateways.length} sections`} />
      <SummaryTile label="Domain rules" value={policy.domainOn ? "on" : "off"} tone={policy.domainOn ? "accent" : "neutral"} detail={`${policy.rules} regex patterns`} />
      <SummaryTile label="Exit sections" value={`${policy.gateways.length}/${policy.gateways.length}`} detail="0 offline · kept editable" />
      <SummaryTile label="Mode" value={policy.routeMode === "mesh" ? "Mesh only" : "Full tunnel"} detail={policy.routeMode === "mesh" ? "rules stored, not applied" : "live on this session"} />
    </SummaryStrip>
  );
}

export default function RoutingPage({ hidden }: { hidden: boolean }) {
  const { d } = useClient();
  const routingSub = useStore((x) => x.routingSub);
  const inertHint = useStore((x) => routingInertHint(x.routeMode, x.st.platform));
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
        <LocalSubnetsCard />
      </Stack>
    </div>
  );
}
