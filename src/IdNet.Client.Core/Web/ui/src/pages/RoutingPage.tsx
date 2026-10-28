// The Routing page (old #page-routing): local subnets and advertised LANs as collapsed sections on top (plan
// exit-node-lan-access), then Traffic rules | DNS observation | Capture as a segmented control — the app groups and the per-domain
// exit-node rule editor under ONE Save bar (plan traffic-rules-app-groups merged the old Rules and Apps sub-tabs into Traffic rules;
// an old "#/routing/apps" link lands there too), the DNS-observation panel, and the captured-domains working surface (plan
// exit-node-domain-capture / captured-domains-grouping). All three sub-tab contents stay MOUNTED; an inactive one
// only gets .hidden — exactly how App.tsx hides pages — so component-local drafts survive every tab switch and every id
// (#exit-rules, #app-groups, #capture-table, dns-obs ids) stays queryable at any time. The active sub lives in the store (routingSub),
// mirrored into "#/routing/<sub>" by App's hash effects; a thin composition: every card subscribes to its own store slices,
// so a stats frame re-renders only the DNS-observation panel and a capture poll only the capture table. Text-input drafts
// are card-local and re-sync from the store on routingRev — exactly the moments app.js re-rendered them from state. Plan
// full-tunnel-app-domain-rules: everything here acts in Full tunnel and is inert (dim hint) in Mesh only.
import AdvertisedLansCard from "./routing/AdvertisedLansCard";
import CaptureTable from "./routing/CaptureTable";
import DnsObservationPanel from "./routing/DnsObservationPanel";
import LocalSubnetsCard from "./routing/LocalSubnetsCard";
import TrafficRulesPanel from "./routing/TrafficRulesPanel";
import { useClient } from "../client";
import { type RoutingSub, useStore } from "../store";

const SUB_TABS: { sub: RoutingSub; label: string }[] = [
  { sub: "rules", label: "Traffic rules" },
  { sub: "dns", label: "DNS observation" },
  { sub: "capture", label: "Capture" },
];

export default function RoutingPage({ hidden }: { hidden: boolean }) {
  const { d } = useClient();
  const routingSub = useStore((x) => x.routingSub); // App's capture poll keys off the same field — one source of truth
  return (
    <div id="page-routing" className={"single page" + (hidden ? " hidden" : "")}>
      {/* collapsed sections above: each card is a closed-by-default <details> whose summary shows its current state */}
      <LocalSubnetsCard />
      <AdvertisedLansCard />

      <section className="card-block">
        <div className="subtabs" role="tablist" aria-label="routing sections">
          {SUB_TABS.map((t) => (
            <button
              key={t.sub}
              id={"subtab-" + t.sub}
              data-routing-sub={t.sub}
              role="tab"
              className={routingSub === t.sub ? "active" : undefined}
              aria-selected={routingSub === t.sub}
              onClick={() => d({ type: "page", page: "routing", routingSub: t.sub })} // the hash effect mirrors it into "#/routing/<sub>" (bare for rules)
            >
              {t.label}
            </button>
          ))}
        </div>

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
      </section>
    </div>
  );
}
