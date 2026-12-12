// The Connection page (old #page-connection): the status hero (state, summary, overlay IP, exit line, live rates), then
// the card with the machine-wide setting lines (Transport, Exit node — the tunnel's target picker, a line of the card since
// plan exit-node-picker-in-connection-card) and the device's ONE profile (#351: the static ProfileCard with its re-import
// door — the Profiles page and the profile pick/rename/delete management are retired). The DNS card and the Updates card moved back
// from their retired tabs onto this page (plan #124 collapsed the eight tabs into four — settings-shaped cards belong with the
// settings card; the update offer stays visible via the nav badge). No exit-node card is left beside the Connection card. Markup
// ids/classes are the old index.html's verbatim so the carried-over style.css keeps applying. A thin composition: every card under
// ./connection (and the moved dns/updates cards) subscribes to its own store slices; the page owns only the import modal.
import { useState } from "react";
import { Button, Section, Split, Stack } from "@idnet/ui";
import { useStore } from "../store";
import ConnectionHero from "./connection/ConnectionHero";
import ConnectionSettings from "./connection/ConnectionSettings";
import ImportModal from "./connection/ImportModal";
import DnsSummary from "./connection/DnsSummary";
import { ProfileCardConnected } from "./connection/ProfileCard";
import UpdatePanel from "./updates/UpdatePanel";

export default function ConnectionPage({ hidden }: { hidden: boolean }) {
  const [importing, setImporting] = useState(false); // the one door: import (empty state) or re-import (ProfileCard) — #351
  const profiles = useStore((x) => x.profiles);

  return (
    <div id="page-connection" className={"single page" + (hidden ? " hidden" : "")}>
      <ConnectionHero />

      {profiles.length === 0 ? (
        <Section>
          <div id="profiles-empty" className="profiles-empty">
            <h3>No profile yet</h3>
            <p className="dim">Import the one-time config the server's web UI generates for this device.</p>
            <Button id="profiles-empty-import" variant="primary" onClick={() => setImporting(true)}>import config</Button>
          </div>
        </Section>
      ) : (
        <Split ratio="wide-left">
          <ConnectionSettings />
          <Stack gap="md">
            <ProfileCardConnected onReimport={() => setImporting(true)} />
            <DnsSummary />
            <UpdatePanel />
          </Stack>
        </Split>
      )}

      {importing && <ImportModal onClose={() => setImporting(false)} />}
    </div>
  );
}
