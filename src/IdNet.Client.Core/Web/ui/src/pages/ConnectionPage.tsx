// The Connection page (old #page-connection): the status hero (state, summary, overlay IP, exit line, live rates), then
// the hoisted ConnectBar (profile picker + THE connect toggle — sticky at desktop widths), then the card with the machine-wide setting lines,
// the clickable profile table with edit/delete and the Exit Node panel. The DNS card and Updates moved to their own tabs
// (plan web-ui-dns-updates-pages). At ≥1200px #page-connection is a two-column grid: hero spans both columns; exit-node flows into column 2 (task 08). Markup ids/classes are the old index.html's verbatim so the carried-over style.css
// keeps applying. A thin composition: every card under
// ./connection subscribes to its own store slices; the page owns only which modal is open.
import { useState } from "react";
import type { Profile } from "../types";
import AppsCard from "./connection/AppsCard";
import ConnectBar from "./connection/ConnectBar";
import ConnectionCard from "./connection/ConnectionCard";
import ExitNodePanel from "./connection/ExitNodePanel";
import ImportModal from "./connection/ImportModal";
import ProfileModal from "./connection/ProfileModal";
import ProfilesTable from "./connection/ProfilesTable";
import StatusHero from "./connection/StatusHero";

export default function ConnectionPage({ hidden }: { hidden: boolean }) {
  const [modal, setModal] = useState<null | { kind: "profile"; profile?: Profile } | { kind: "import" }>(null);

  return (
    <div id="page-connection" className={"single page" + (hidden ? " hidden" : "")}>
      <StatusHero />

      <ConnectBar />

      <section className="card-block">
        <ConnectionCard onImport={() => setModal({ kind: "import" })} onNewProfile={() => setModal({ kind: "profile" })} />
        <ProfilesTable onEdit={(profile) => setModal({ kind: "profile", profile })} />
      </section>

      <ExitNodePanel />

      {/* the App split list (plan route-mode-selector): only in that mode on hosts with an app inventory — renders + fetches nothing elsewhere */}
      <AppsCard />

      {modal?.kind === "profile" && <ProfileModal existing={modal.profile} onClose={() => setModal(null)} />}
      {modal?.kind === "import" && <ImportModal onClose={() => setModal(null)} />}
    </div>
  );
}
