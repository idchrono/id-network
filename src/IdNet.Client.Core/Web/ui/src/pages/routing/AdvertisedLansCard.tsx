// The Routing page's Advertised LANs card (plan exit-node-lan-access): CIDRs this device's exit node announces. Shown only
// while this device runs as an exit node; the draft re-syncs from the store on routingRev like the other routing drafts.
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../../store";
import type { RoutingResponse } from "../../types";
import Hint from "../../components/Hint";

export default function AdvertisedLansCard() {
  const { api } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ exitNode: x.st.exitNode, advertisedSubnets: x.advertisedSubnets, routingRev: x.routingRev }), shallowEqual);

  const [draft, setDraft] = useState(() => s.advertisedSubnets.join(", "));
  useEffect(() => {
    setDraft(s.advertisedSubnets.join(", "));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  const save = async () => {
    const list = draft.split(",").map((x) => x.trim()).filter(Boolean);
    // the server validates each CIDR — a bad one is a 400 with its reason, nothing saved
    await putRouting(
      { advertisedSubnets: list },
      "advertised LANs saved — peers pick them up at the next re-registration", // captured into Register on (re)connect, not pushed live in v1
      async () => {
        const data = await api<RoutingResponse>("/api/routing");
        // re-read: entries come back in canonical form ("192.168.50.7/24" → "192.168.50.0/24") and deduped —
        // and ONLY this field is re-synced; other drafts stay untouched, like app.js's renderAdvertisedSubnets().
        const canon = data.advertisedSubnets || [];
        setDraft(canon.join(", "));
        return { advertisedSubnets: canon };
      },
    );
  };

  return (
    <section id="advertised-lans-card" className={"card-block" + (s.exitNode ? "" : " hidden")}>
      {/* a non-exit device never advertises — don't offer the field at all */}
      {/* collapsed by default: the summary shows the current state; a closed <details> keeps every id below queryable (UpdatesCard precedent) */}
      <details>
        <summary>{`advertised LANs: ${s.advertisedSubnets.length}`}</summary>
        {/* card-head unification: the .net-head pattern — title left, save right via .spacer */}
        <div className="net-head">
          <h2>
            Advertised LANs <ApplyBadge kind="re-register" />
          </h2>
          <span className="dim">
            CIDRs this device's exit node can reach — other mesh devices route to them through here (plan:
            exit-node-lan-access)
          </span>
          <span className="spacer"></span>
          <button id="save-advertised-subnets" className="primary" onClick={() => void save()}>
            save
          </button>
        </div>
        <input
          id="advertised-subnets"
          aria-label="advertised LANs (comma-separated CIDRs)"
          placeholder="192.168.50.0/24, 10.10.0.0/16"
          spellCheck="false"
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
        />
        <Hint>
          Comma-separated CIDRs of the physical networks behind this machine (its LAN, a second NIC's network…). While
          this device runs as an exit node they are announced in the mesh directory at registration, and peers send
          traffic for those subnets here — longest prefix wins when several gateways advertise. A change takes effect on
          the next re-registration; stored locally (<code>~/.config/idnet/routing.json</code>). Hosts inside them must be
          addressed by IP (their DNS names do not resolve through the mesh in v1).
        </Hint>
      </details>
    </section>
  );
}
