// The Routing page (Traffic): the ONE rules table, with the page head and the policy strip above it. Plan
// one-routing-table #283: the Internet filter card is gone — a block row is that feature now, inside the one table.
// Spec #358 retired the Local network card (spec #345, kept across #352): the `ip → local` rows are edited in the ONE
// table and via the CLI, and the table's save inherited the card's next-connect signal. #353 retired the DNS
// observation sub-tab with the capture surface — the page is the rules table only, no sub-tab NavBar.
import TrafficRulesPanel from "./routing/TrafficRulesPanel";
import { InlineNotice, PageHeader, Section, Stack, SummaryStrip, SummaryTile } from "@idnet/ui";
import { exitRoleBanner } from "./connection/exitRole";
import { routingInertHint } from "./connection/routingInert";
import { shallowEqual, useStore } from "../store";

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
  const inertHint = useStore((x) => routingInertHint(x.st.platform));
  const appInertHint = useStore((x) => x.appRowsInertReason); // issue #662: the server's read-only posture reason — verbatim, nothing when null
  // Plan exit-node-role honesty (#181): under the exit ROLE the whole page is informational — one disabled <fieldset>
  // natively disables every control inside (the table — rows stay VISIBLE, nothing is applied), and the banner names
  // --exit-node, the restart-to-leave path and any recorded NAT degradation. No child edits, no page CSS.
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
            {appInertHint && <p id="routing-app-inert" className="dim hint">{appInertHint}</p>}
            <Section>
              <TrafficRulesPanel />
            </Section>
          </Stack>
        </fieldset>
      </Stack>
    </div>
  );
}
