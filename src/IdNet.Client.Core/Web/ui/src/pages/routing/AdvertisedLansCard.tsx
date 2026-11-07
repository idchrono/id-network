// The Routing page's Advertised LANs card (plan exit-node-lan-access): CIDRs this device's exit node announces. The
// draft/gate/save flow lives in CidrListCard (plan #92 code-twin consolidation); this adapter keeps what this side
// owns: the exit-node visibility wrapper (a non-exit device never advertises — don't offer the field at all) and the
// post-save canonical re-read.
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import type { RoutingResponse } from "../../types";
import CidrListCard from "./CidrListCard";

export default function AdvertisedLansCard() {
  const { api } = useClient();
  const s = useStore((x) => ({ exitNode: x.st.exitNode }), shallowEqual);

  return (
    <CidrListCard
      field="advertisedSubnets"
      dirtyKey="advertisedLans"
      summaryNoun="advertised LANs"
      title="Advertised LANs"
      applyKind="re-register"
      headHint="CIDRs this device's exit node can reach — other mesh devices route to them through here (plan: exit-node-lan-access)"
      saveId="save-advertised-subnets"
      savedToast="advertised LANs saved — peers pick them up at the next re-registration" // captured into Register on (re)connect, not pushed live in v1
      patch={(advertisedSubnets) => ({ advertisedSubnets })}
      reread={(setList) => async () => {
        const data = await api<RoutingResponse>("/api/routing");
        // re-read: entries come back in canonical form ("192.168.50.7/24" → "192.168.50.0/24") and deduped —
        // and ONLY this field is re-synced; other drafts stay untouched, like app.js's renderAdvertisedSubnets().
        const canon = data.advertisedSubnets || [];
        setList(canon);
        return { advertisedSubnets: canon };
      }}
      inputId="advertised-subnets"
      inputAriaLabel="advertised LANs (comma-separated CIDRs)"
      placeholder="192.168.50.0/24, 10.10.0.0/16"
      hint={
        <>
          Comma-separated CIDRs of the physical networks behind this machine (its LAN, a second NIC's network…). While
          this device runs as an exit node they are announced in the mesh directory at registration, and peers send
          traffic for those subnets here — longest prefix wins when several gateways advertise. A change takes effect on
          the next re-registration; stored locally (<code>~/.config/idnet/routing.json</code>). Hosts inside them must be
          addressed by IP (their DNS names do not resolve through the mesh in v1).
        </>
      }
      sectionId="advertised-lans-card"
      sectionClassName={s.exitNode ? undefined : "hidden"}
    />
  );
}
