// The Routing page (Traffic): Traffic rules | DNS observation, with the page head and the policy strip above the
// sub-tab panels. Plan one-routing-table #283: the Internet filter card is gone — a block row is that feature now,
// inside the one table; the Local network card (spec #345) came back on this page (#352 retired the DNS page it rode
// on) — a focused editor over the table's `ip → local` rows, below the rules panel, with its own save/discard.
// Every panel stays mounted; only .hidden moves.
import DnsObservationPanel from "./routing/DnsObservationPanel";
import LocalNetworkCard from "./routing/LocalNetworkCard";
import TrafficRulesPanel from "./routing/TrafficRulesPanel";
import { InlineNotice, NavBar, PageHeader, Section, Stack, SummaryStrip, SummaryTile } from "@idnet/ui";
import { useClient } from "../client";
import { exitRoleBanner } from "./connection/exitRole";
import { routingInertHint } from "./connection/routingInert";
import { shallowEqual, type RoutingSub, useStore } from "../store";

const SUB_TABS: { sub: RoutingSub; label: string }[] = [
  { sub: "rules", label: "Traffic rules" },
  { sub: "dns", label: "DNS observation" },
];

function TrafficPolicyStrip() {
  // The saved table's shape at a glance (never the draft): rows split by what they do, the Default, and the live
  // refusal counter (stats drops.refusedFilter) the block rows drive.
  const policy = useStore((x) => ({
    rules: x.exitSaved.rules,
    exitDefault: x.exitDefault,
    refused: x.stats?.cumulative?.drops?.refusedFilter ?? 0,
  }), shallowEqual);
  const on = policy.rules.filter((r) => r.enabled);
  const direct = on.filter((r) => r.action === "local").length;
  const blocked = on.filter((r) => r.action === "block").length;
  const defaultLabel = policy.exitDefault === "" ? "auto" : policy.exitDefault === "local" ? "this device" : policy.exitDefault === "block" ? "block" : "exit node";
  return (
    <SummaryStrip>
      <SummaryTile label="Rows" value={`${on.length}`} tone={on.length ? "accent" : "neutral"} detail={`${policy.rules.length} stored · ${direct} direct · ${blocked} block`} />
      <SummaryTile label="Default" value={defaultLabel} tone={policy.exitDefault === "block" ? "warn" : "neutral"} detail="unmatched traffic" />
      {/* the block rows' applied truth — refused packets this session, from the stats frame */}
      <SummaryTile label="Refused" value={policy.refused.toLocaleString()} tone={policy.refused ? "warn" : "neutral"} detail="by block rows" />
    </SummaryStrip>
  );
}

export default function RoutingPage({ hidden }: { hidden: boolean }) {
  const { d } = useClient();
  const routingSub = useStore((x) => x.routingSub);
  const inertHint = useStore((x) => routingInertHint(x.st.platform));
  // Plan exit-node-role honesty (#181): under the exit ROLE the whole page is informational — one disabled <fieldset>
  // natively disables every control inside (sub-tabs, the table — rows stay VISIBLE, nothing is applied),
  // and the banner names --exit-node, the restart-to-leave path and any recorded NAT degradation. No child edits, no page CSS.
  const exitRole = useStore((x) => x.st.exitNode === true);
  const banner = useStore((x) => exitRoleBanner(x.st));
  return (
    <div id="page-routing" className={"single page" + (hidden ? " hidden" : "")}>
      <PageHeader title="Traffic" subtitle="One ordered rule table: first match wins, direct rows lead. One save writes the whole working set." />
      <Stack gap="md">
        <TrafficPolicyStrip />
        {banner && <InlineNotice tone="warn" title="Exit node">{banner}</InlineNotice>}
        <fieldset id="routing-role-gate" className="role-gate" disabled={exitRole} style={{ border: 0, margin: 0, padding: 0, minWidth: 0 }}>
          <Stack gap="md">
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
              {/* Spec #345 (kept across #352): the LAN bypass editor below the rules table — its own save/discard,
                  the card's rows ARE the table's `ip → local` rows. */}
              <LocalNetworkCard />
            </div>
            <div id="routing-panel-dns" role="tabpanel" data-routing-panel="dns" aria-labelledby="subtab-dns" className={routingSub === "dns" ? undefined : " hidden"}>
              <DnsObservationPanel />
            </div>
            </Section>
          </Stack>
        </fieldset>
      </Stack>
    </div>
  );
}
