// The Connection page (old #page-connection): the status hero (state, summary, overlay IP, exit line, live rates), then
// the hoisted ConnectBar (profile picker + THE connect toggle — sticky at desktop widths), then the card with the machine-wide setting lines
// (Routing mode, Transport, Exit node — Full tunnel's target picker, a line of the card since plan exit-node-picker-in-connection-card; it was
// its own Exit Node card in column 2) and the clickable profile table with edit/delete. The DNS card and the Updates card moved back
// from their retired tabs onto this page (plan #124 collapsed the eight tabs into four — settings-shaped cards belong with the
// settings card; the update offer stays visible via the nav badge). No exit-node card is left beside the Connection card. Markup
// ids/classes are the old index.html's verbatim so the carried-over style.css keeps applying. A thin composition: every card under
// ./connection (and the moved dns/updates cards) subscribes to its own store slices; the page owns only which modal is open.
import { useState } from "react";
import { Section } from "@idnet/ui";
import type { Profile } from "../types";
import ConnectBar from "./connection/ConnectBar";
import ConnectionCard from "./connection/ConnectionCard";
import ImportModal from "./connection/ImportModal";
import ProfileModal from "./connection/ProfileModal";
import ProfilesTable from "./connection/ProfilesTable";
import StatusHero from "./connection/StatusHero";
import DnsCard from "./dns/DnsCard";
import UpdatesCard from "./updates/UpdatesCard";

export default function ConnectionPage({ hidden }: { hidden: boolean }) {
  const [modal, setModal] = useState<null | { kind: "profile"; profile: Profile } | { kind: "import" }>(null); // "profile" = rename an existing one (plan import-only-profiles: no create)

  return (
    <div id="page-connection" className={"single page" + (hidden ? " hidden" : "")}>
      <StatusHero onImport={() => setModal({ kind: "import" })} />

      <ConnectBar />

      {/* plan #74: the profiles list comes first after the connect bar, the card below it — first paint shows the list above the fold */}
      <Section>
        <ProfilesTable onEdit={(profile) => setModal({ kind: "profile", profile })} onImport={() => setModal({ kind: "import" })} />
        <ConnectionCard onImport={() => setModal({ kind: "import" })} />
      </Section>

      {/* plan #124: the DNS card, then the Updates card last — the lowest-frequency block, availability carried by the nav badge;
          the page stays mounted while hidden, so the cards' drafts and the 10 s /api/update poll run regardless of the open tab */}
      <DnsCard />
      <UpdatesCard />

      {modal?.kind === "profile" && <ProfileModal profile={modal.profile} onClose={() => setModal(null)} />}
      {modal?.kind === "import" && <ImportModal onClose={() => setModal(null)} />}
    </div>
  );
}
