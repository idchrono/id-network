// The Devices page (#page-devices): a pure peer list — the search box, the all/online chips, the "online first"
// sort and the peer table (name / overlay ip / status), client-only choices kept in localStorage. The per-peer
// access rules and the port forwards left with #361 (every port to every peer is open — allow-all, no
// configurable exceptions); the row's block/unblock toggle went with them, and an old "#/firewall" bookmark
// lands here through store.ts's LEGACY_PAGES.
import { useState } from "react";
import { PageHeader, Section } from "@idnet/ui";
import { Badge, ChipGroup, CopyButton, EmptyState, GridToolbar, Input, Table, TableWrap, Td, Tr } from "@idnet/ui";
import { useStore } from "../store";
import type { PeerInfo } from "../types";
import { PEER_VIEW_KEY, type PeerChip, type PeerView, filterPeers, parsePeerView, sortPeers } from "../utils";

const PEER_CHIPS: PeerChip[] = ["all", "online"];

export default function DevicesPage({ hidden }: { hidden: boolean }) {
  const s = useStore((x) => x.st.peers); // not stats, not logs, no rules — the rules left with #361
  const [view, setView] = useState<PeerView>(() => parsePeerView(localStorage.getItem(PEER_VIEW_KEY)));
  const patchView = (patch: Partial<PeerView>) => {
    const next = { ...view, ...patch };
    setView(next);
    localStorage.setItem(PEER_VIEW_KEY, JSON.stringify(next)); // client-only preference — never sent to the server
  };

  const peers = s || [];
  const shownPeers = sortPeers(filterPeers(peers, view), view.onlineFirst);

  return (
    <div id="page-devices" className={"single page" + (hidden ? " hidden" : "")}>
      <PageHeader title="Devices" subtitle="Peers on this mesh." />
      <Section>
        {/* plan #125 C3: kit grid-toolbar — the search fills, the chip groups hold their own tracks */}
        <GridToolbar className="peer-bar">
          <Input
            id="peer-search"
            className="gt-fill"
            type="search"
            aria-label="search devices by name, overlay IP or dns name"
            placeholder="search name / ip / dns…"
            spellCheck="false"
            value={view.query}
            onChange={(e) => patchView({ query: e.target.value })}
          />
          <ChipGroup
            options={PEER_CHIPS.map((c) => ({ value: c, label: c }))}
            value={view.chip}
            onChange={(chip) => patchView({ chip: chip as PeerChip })}
            label="show"
          />
          {/* the sort toggle is its own one-chip ChipGroup (the id hook it carried — #peer-sort — was only a test selector; chips are found by text) */}
          <ChipGroup
            options={[{ value: "online-first", label: "online first", title: "sort: online first, then by name (off = the server's order)" }]}
            value={view.onlineFirst ? "online-first" : null}
            onChange={() => patchView({ onlineFirst: !view.onlineFirst })}
            label="sort"
          />
        </GridToolbar>
        <TableWrap>
          {/* .wide (plan #100): the nowrap columns clipped at 768 px (audit: actions off-screen) —
              responsive.css turns the table into cards below 840 and pins the actions column above it.
              plan #102 dedupe: the "dns name" column is gone — the dns name rides the name cell as a dim suffix.
              plan #206: the overlay ip column fits a full IPv4 (its cell copies on click).
              #361: the rules and the forwards cards left — this is the whole page; the row's block/unblock
              action column went with them, so the columns are name / overlay ip / status. */}
          <Table id="peers" className="wide" fixed widths={["minmax(0, 1fr)", "148px", "76px"]} columns={["name", "overlay ip", "status"]}>
            {shownPeers.map((p) => (
              <PeerRow key={p.nodeId} p={p} />
            ))}
          </Table>
        </TableWrap>
        {peers.length === 0 && (
          <EmptyState id="peers-empty">
            no other devices connected yet.
          </EmptyState>
        )}
        {peers.length > 0 && shownPeers.length === 0 && (
          <p id="peers-none-shown" className="dim">
            no devices match the search / filter.
          </p>
        )}
      </Section>
    </div>
  );
}

function PeerRow({ p }: { p: PeerInfo }) {
  // plan #102 dedupe: ONE name per row — the dns name rides the name cell as a dim mono suffix (its part beyond the display
  // name; the full string when it is not a prefix of the dns name), and an unnamed peer with a dns name shows just that.
  const displayName = p.name || p.dnsName || (p.nodeId ? p.nodeId.slice(0, 8) + "…" : "?");
  const dnsSuffix = !p.dnsName || !p.name ? "" : p.dnsName.toLowerCase().startsWith(p.name.toLowerCase()) ? p.dnsName.slice(p.name.length) : " " + p.dnsName;
  // plan tcp-badge #186: the badge tells what a direct path CAN do — green while both sides are UDP, grey the moment a
  // tcp side rules it out by design (the tooltip says so); absent sameSubnet still means no badge at all (#178 unchanged).
  const lanDirect = p.directEligible !== false;
  const lanTooltip = lanDirect ? (p.directActive ? "same local network — direct path active" : "same local network") : "same local network — direct needs UDP on both sides";
  return (
    <Tr>
      <Td label="name" className="name">
        {displayName}
        {dnsSuffix ? <span className="dim mono">{dnsSuffix}</span> : null}
        {p.gateway ? ' ' : null}
        {p.gateway ? <Badge tone="accent">exit</Badge> : null}
        {p.sameSubnet ? <Badge tone={lanDirect ? "accent" : "neutral"} title={lanTooltip}>LAN</Badge> : null}
        {p.version ? (
          <span className="dim mono ver">
            {" "}
            v{p.version}
          </span>
        ) : null}
      </Td>
      <Td label="overlay ip" className="mono">
        {/* plan #206: the address itself is the copy control (the Connection hero's CopyButton idiom, kit
            .copy-plain renders it as plain text); the old "ip"/"ssh" row buttons are gone */}
        {p.overlayIp ? <CopyButton className="copy-plain" text={p.overlayIp} title="copy overlay IP">{p.overlayIp}</CopyButton> : "—"}
      </Td>
      <Td label="status">
        {p.online ? (
          <Badge tone="accent">online</Badge>
        ) : (
          <Badge title={p.lastSeenUtc || ""}>
            offline
          </Badge>
        )}
      </Td>
    </Tr>
  );
}
