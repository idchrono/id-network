// The Routing page (old #page-routing): local subnets, advertised LANs (plan exit-node-lan-access), the per-domain
// exit-node rule editor with groups (plan exit-node-rule-groups) + the DNS-observation panel, and the captured-domains
// working surface (plan exit-node-domain-capture / captured-domains-grouping). A thin composition: every card under
// ./routing subscribes to its own store slices, so a stats frame re-renders only the DNS-observation panel and a capture
// poll only the capture table. Text-input drafts are card-local and re-sync from the store on routingRev — exactly the
// moments app.js re-rendered them from state.
import AdvertisedLansCard from "./routing/AdvertisedLansCard";
import CaptureTable from "./routing/CaptureTable";
import DnsObservationPanel from "./routing/DnsObservationPanel";
import ExitRulesEditor from "./routing/ExitRulesEditor";
import LocalSubnetsCard from "./routing/LocalSubnetsCard";
import Hint from "../components/Hint";

export default function RoutingPage({ hidden }: { hidden: boolean }) {
  return (
    <div id="page-routing" className={"single page" + (hidden ? " hidden" : "")}>
      <LocalSubnetsCard />
      <AdvertisedLansCard />

      <section className="card-block">
        <ExitRulesEditor />
        <DnsObservationPanel />
        <CaptureTable />

        <Hint>
          Rules match this machine's DNS answers (the client observes its own resolver while at least one rule exists)
          and steer traffic to that exit-node — or to "this device", which sends it out your own internet instead of the
          mesh; unmatched traffic falls through to the default, then auto-pick. A gateway that is offline simply never
          matches — traffic continues via the next candidate. Rules can be collected into named groups (one name + ONE
          exit-node per group, e.g. "Youtube Video") — every pattern in the group leaves through that gateway and is
          tried in table order like everything else; deleting a group keeps its rules as ungrouped ones. Stored locally (
          <code>~/.config/idnet/routing.json</code>) and applied live without reconnect; the CLI's{" "}
          <code>exit-rules</code> command edits the same file.
        </Hint>
      </section>
    </div>
  );
}
