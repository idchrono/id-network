// The DNS page (plan web-ui-dns-updates-pages): the machine-wide DNS egress card on its own tab, split out of the Connection
// page exactly like Statistics before it. A thin wrapper — DnsCard owns everything; the shell keeps this mounted and flips
// .hidden, so the card's drafts survive navigation just as they did when it lived under #page-connection.
import DnsCard from "./dns/DnsCard";

export default function DnsPage({ hidden }: { hidden: boolean }) {
  return (
    <div id="page-dns" className={"single page" + (hidden ? " hidden" : "")}>
      <DnsCard />
    </div>
  );
}
