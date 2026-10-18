// The Updates page (plan web-ui-dns-updates-pages): the self-update card on its own tab, split out of the Connection page.
// A thin wrapper — UpdatesCard owns everything; like every other page this stays mounted while hidden, so its 10 s /api/update
// poll and the SSE updateRev refetch keep running regardless of which tab is visible (unchanged from when it lived on Connection).
import UpdatesCard from "./updates/UpdatesCard";

export default function UpdatesPage({ hidden }: { hidden: boolean }) {
  return (
    <div id="page-updates" className={"single page" + (hidden ? " hidden" : "")}>
      <UpdatesCard />
    </div>
  );
}
