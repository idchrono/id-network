// The Routing page (old #page-routing): local subnets and advertised LANs as collapsed sections on top (plan
// exit-node-lan-access), then Rules | DNS observation | Capture as a segmented control — the per-domain exit-node rule
// editor with groups (plan exit-node-rule-groups), the DNS-observation panel, and the captured-domains working surface
// (plan exit-node-domain-capture / captured-domains-grouping). All three sub-tab contents stay MOUNTED; an inactive one
// only gets .hidden — exactly how App.tsx hides pages — so component-local drafts survive every tab switch and every id
// (#exit-rules, #capture-table, dns-obs ids) stays queryable at any time. The active sub lives in the store (routingSub),
// mirrored into "#/routing/<sub>" by App's hash effects; a thin composition: every card subscribes to its own store slices,
// so a stats frame re-renders only the DNS-observation panel and a capture poll only the capture table. Text-input drafts
// are card-local and re-sync from the store on routingRev — exactly the moments app.js re-rendered them from state.
import AdvertisedLansCard from "./routing/AdvertisedLansCard";
import CaptureTable from "./routing/CaptureTable";
import DnsObservationPanel from "./routing/DnsObservationPanel";
import ExitRulesEditor from "./routing/ExitRulesEditor";
import LocalSubnetsCard from "./routing/LocalSubnetsCard";
import Hint from "../components/Hint";
import { useClient } from "../client";
import { type RoutingSub, useStore } from "../store";

const SUB_TABS: { sub: RoutingSub; label: string }[] = [
  { sub: "rules", label: "Rules" },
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

        {/* all three panels stay mounted; only .hidden moves — drafts and DOM identity survive every switch */}
        <div id="routing-panel-rules" role="tabpanel" data-routing-panel="rules" aria-labelledby="subtab-rules" className={routingSub === "rules" ? undefined : " hidden"}>
          <ExitRulesEditor />

          <Hint>
            Rules apply in Domain routing only (the Routing mode on the Connection page). They match this machine's DNS
            answers (the client observes its own resolver while at least one rule exists) and steer traffic to that
            exit-node — or to "this device", which sends it out your own internet instead of the mesh; unmatched traffic goes
            to the target picked on the Connection page (this device, direct, unless you pick a node). A gateway that is offline simply never
            matches — traffic continues via the next candidate. Rules can be collected into named groups (one name + ONE
            exit-node per group, e.g. "Youtube Video") — every pattern in the group leaves through that gateway and is
            tried in table order like everything else; deleting a group deletes its rules with it. Stored locally (
            <code>~/.config/idnet/routing.json</code>) and applied live without reconnect; the CLI's{" "}
            <code>exit-rules</code> command edits the same file.
          </Hint>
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
