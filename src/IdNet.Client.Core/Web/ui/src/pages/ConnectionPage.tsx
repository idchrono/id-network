// The Connection page (old #page-connection): the status hero (state, summary, overlay IP, exit line, live rates), then
// the hoisted ConnectBar (profile picker + THE connect toggle — sticky at desktop widths), then the card with the machine-wide setting lines
// (Routing mode, Transport, Exit node — Full tunnel's target picker, a line of the card since plan exit-node-picker-in-connection-card; it was
// its own Exit Node card in column 2) and the clickable profile table with edit/delete. The DNS card and the Updates card moved back
// from their retired tabs onto this page (plan #124 collapsed the eight tabs into four — settings-shaped cards belong with the
// settings card; the update offer stays visible via the nav badge). No exit-node card is left beside the Connection card. Markup
// ids/classes are the old index.html's verbatim so the carried-over style.css keeps applying. A thin composition: every card under
// ./connection (and the moved dns/updates cards) subscribes to its own store slices; the page owns only which modal is open.
import { useState } from "react";
import { Button, Section } from "@idnet/ui";
import type { Profile } from "../types";
import { useStore } from "../store";
import ConnectBar from "./connection/ConnectBar";
import ConnectionCard from "./connection/ConnectionCard";
import ImportModal from "./connection/ImportModal";
import ProfileModal from "./connection/ProfileModal";
import StatusHero from "./connection/StatusHero";
import DnsSummary from "./connection/DnsSummary";
import { ProfileSelectConnected } from "./connection/ProfileSelect";
import UpdatePanel from "./updates/UpdatePanel";

export default function ConnectionPage({ hidden }: { hidden: boolean }) {
  const [modal, setModal] = useState<null | { kind: "profile"; profile: Profile } | { kind: "import" }>(null); // "profile" = rename an existing one (plan import-only-profiles: no create)
  const profiles = useStore((x) => x.profiles);

  return (
    <div id="page-connection" className={"single page" + (hidden ? " hidden" : "")}>
      <StatusHero onImport={() => setModal({ kind: "import" })}>
        <ConnectBar />
      </StatusHero>

      {profiles.length === 0 ? (
        <Section>
          <div id="profiles-empty" className="profiles-empty">
            <h3>No profile yet</h3>
            <p className="dim">Import the one-time config the server's web UI generates for this device.</p>
            <Button id="profiles-empty-import" variant="primary" onClick={() => setModal({ kind: "import" })}>import config</Button>
          </div>
        </Section>
      ) : (
        <div className="connection-grid">
          <Section className="col col-main">
            <ConnectionCard onImport={() => setModal({ kind: "import" })} />
          </Section>
          <div className="col col-side">
            <ProfileSelectConnected />
            <DnsSummary />
            <UpdatePanel />
          </div>
        </div>
      )}

      {modal?.kind === "profile" && <ProfileModal profile={modal.profile} onClose={() => setModal(null)} />}
      {modal?.kind === "import" && <ImportModal onClose={() => setModal(null)} />}
    </div>
  );
}
