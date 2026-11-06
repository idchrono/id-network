// The Routing page's Advertised LANs card (plan exit-node-lan-access): CIDRs this device's exit node announces. Shown only
// while this device runs as an exit node; the draft re-syncs from the store on routingRev like the other routing drafts.
import { useEffect, useState } from "react";
import { ApplyBadge, Button, Hint, Input, Section, SectionHead } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../../store";
import type { RoutingResponse } from "../../types";
import { cidrDraftDirty, validateCidrList } from "../../utils";

export default function AdvertisedLansCard() {
  const { api, d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ exitNode: x.st.exitNode, advertisedSubnets: x.advertisedSubnets, routingRev: x.routingRev }), shallowEqual);

  const [draft, setDraft] = useState(() => s.advertisedSubnets.join(", "));
  useEffect(() => {
    setDraft(s.advertisedSubnets.join(", "));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  // The unsaved guard (plan #74): keep store.draftDirty.advertisedLans exactly "this draft differs from the stored
  // truth" on every edit, re-sync and save (the save's re-read patches the canonical list back into the draft + store).
  const dirty = cidrDraftDirty(draft, s.advertisedSubnets);
  useEffect(() => {
    d({ type: "draft-dirty", key: "advertisedLans", dirty });
  }, [d, dirty]);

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

  // inline gate (plan 72-state-to-action task 07): the server's own LanCidr refusal for the first bad segment, before any 400 round-trip
  const err = validateCidrList(draft);

  return (
    <Section id="advertised-lans-card" className={s.exitNode ? undefined : "hidden"}>
      {/* a non-exit device never advertises — don't offer the field at all */}
      {/* collapsed by default: the summary shows the current state; a closed <details> keeps every id below queryable (UpdatesCard precedent) */}
      <details>
        <summary>{`advertised LANs: ${s.advertisedSubnets.length}`}</summary>
        {/* card-head unification: kit SectionHead — title left, save right */}
        <SectionHead
          title={
            <>
              Advertised LANs <ApplyBadge kind="re-register" />
            </>
          }
          actions={
            <Button id="save-advertised-subnets" variant="primary" disabled={!!err} onClick={() => void save()}>
              save
            </Button>
          }
        >
          <span className="dim">
            CIDRs this device's exit node can reach — other mesh devices route to them through here (plan:
            exit-node-lan-access)
          </span>
        </SectionHead>
        <Input
          id="advertised-subnets"
          aria-label="advertised LANs (comma-separated CIDRs)"
          placeholder="192.168.50.0/24, 10.10.0.0/16"
          spellCheck="false"
          className={err ? "input-error" : undefined}
          aria-invalid={err ? true : undefined}
          title={err ?? undefined}
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
        />
        {err && <p id="advertised-subnets-error" className="warn-text">{err}</p>}
        <Hint>
          Comma-separated CIDRs of the physical networks behind this machine (its LAN, a second NIC's network…). While
          this device runs as an exit node they are announced in the mesh directory at registration, and peers send
          traffic for those subnets here — longest prefix wins when several gateways advertise. A change takes effect on
          the next re-registration; stored locally (<code>~/.config/idnet/routing.json</code>). Hosts inside them must be
          addressed by IP (their DNS names do not resolve through the mesh in v1).
        </Hint>
      </details>
    </Section>
  );
}
