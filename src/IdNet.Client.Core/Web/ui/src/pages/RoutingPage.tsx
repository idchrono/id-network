// The Routing page (old #page-routing): Traffic rules | DNS observation | Capture as a segmented control first (plan
// full-tunnel-app-domain-rules hierarchy flip — task #74 moved it above the collapsed sections), then local subnets and advertised LANs
// as collapsed sections below (plan exit-node-lan-access). Traffic rules: the app groups and the per-domain
// exit-node rule editor under ONE Save bar (plan traffic-rules-app-groups merged the old Rules and Apps sub-tabs into Traffic rules;
// an old "#/routing/apps" link lands there too), the DNS-observation panel, and the captured-domains working surface (plan
// exit-node-domain-capture / captured-domains-grouping). All three sub-tab contents stay MOUNTED; an inactive one
// only gets .hidden — exactly how App.tsx hides pages — so component-local drafts survive every tab switch and every id
// (#exit-rules, #app-groups, #capture-table, dns-obs ids) stays queryable at any time. The active sub lives in the store (routingSub),
// mirrored into "#/routing/<sub>" by App's hash effects; a thin composition: every card subscribes to its own store slices,
// so a stats frame re-renders only the DNS-observation panel and a capture poll only the capture table. Text-input drafts
// are card-local and re-sync from the store on routingRev — exactly the moments app.js re-rendered them from state. Plan
// full-tunnel-app-domain-rules: everything here acts in Full tunnel and is inert in Mesh only — plan #74: ONE page-level #routing-inert
// banner carries the why (Mesh only, or a host without per-destination routing), the sections only disable their controls.
import AdvertisedLansCard from "./routing/AdvertisedLansCard";
import CaptureTable from "./routing/CaptureTable";
import DnsObservationPanel from "./routing/DnsObservationPanel";
import LocalSubnetsCard from "./routing/LocalSubnetsCard";
import TrafficRulesPanel from "./routing/TrafficRulesPanel";
import { NavBar, Section } from "@idnet/ui";
import { useClient } from "../client";
import { routingInertHint } from "./connection/meshOnly";
import { type RoutingSub, useStore } from "../store";

const SUB_TABS: { sub: RoutingSub; label: string }[] = [
  { sub: "rules", label: "Traffic rules" },
  { sub: "dns", label: "DNS observation" },
  { sub: "capture", label: "Capture" },
];

export default function RoutingPage({ hidden }: { hidden: boolean }) {
  const { d } = useClient();
  const routingSub = useStore((x) => x.routingSub); // App's capture poll keys off the same field — one source of truth
  // The ONE inert reason for the whole page (plan #74): Mesh only, or Full tunnel on a host without per-destination routing.
  // Every gated control still computes its own `inert` locally — only the duplicated text lived here once.
  const inertHint = useStore((x) => routingInertHint(x.routeMode, x.st.platform));
  return (
    <div id="page-routing" className={"single page" + (hidden ? " hidden" : "")}>
      {inertHint && (
        <p id="routing-inert" className="dim hint">
          {inertHint}
        </p>
      )}

      <Section>
        <NavBar
          tag="div"
          className="subtabs"
          role="tablist"
          ariaLabel="routing sections"
          items={SUB_TABS.map((t) => ({ id: t.sub, label: t.label, attrs: { id: "subtab-" + t.sub, "data-routing-sub": t.sub } }))}
          current={routingSub}
          onSelect={(id) => d({ type: "page", page: "routing", routingSub: id as RoutingSub })} // the hash effect mirrors it into "#/routing/<sub>" (bare for rules)
        />

        {/* all three panels stay mounted; only .hidden moves — drafts and DOM identity survive every switch. Traffic rules: the one
            Save / Discard bar, the unmatched-traffic line, App rules (the app groups, whose /api/apps fetch waits for this panel's
            first show), the domain rules, one hint */}
        <div id="routing-panel-rules" role="tabpanel" data-routing-panel="rules" aria-labelledby="subtab-rules" className={routingSub === "rules" ? undefined : " hidden"}>
          <TrafficRulesPanel />
        </div>

        {/* no extra disclosure here — the tab itself is the DNS-observation one (plan dashboard redesign, item 6) */}
        <div id="routing-panel-dns" role="tabpanel" data-routing-panel="dns" aria-labelledby="subtab-dns" className={routingSub === "dns" ? undefined : " hidden"}>
          <DnsObservationPanel />
        </div>

        <div id="routing-panel-capture" role="tabpanel" data-routing-panel="capture" aria-labelledby="subtab-capture" className={routingSub === "capture" ? undefined : " hidden"}>
          <CaptureTable />
        </div>
      </Section>

      {/* collapsed sections below the sub-tabs (plan #74 flip): each card is a closed-by-default <details> whose summary shows its current state */}
      <LocalSubnetsCard />
      <AdvertisedLansCard />
    </div>
  );
}
