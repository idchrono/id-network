// One CIDR-list card for the Routing page's two CIDR editors (plan #92 code-twin consolidation): LocalSubnetsCard
// and AdvertisedLansCard are thin adapters that pass field / dirty-key / texts / ids. The flow lives here once: the
// text input is a card-local draft (vanilla kept it in the DOM) that re-syncs from the store on routingRev — exactly
// the moments app.js re-rendered it from state. The unsaved guard (plan #74): store.draftDirty[dirtyKey] is kept
// exactly "this draft differs from the stored truth" — the comparison runs on every edit, re-sync and save (the
// save's routing-patch lands the typed list, making it equal). The save goes through useRoutingPut behind the inline
// gate (plan 72-state-to-action task 07): the server's own LanCidr refusal for the first bad segment, before any 400
// round-trip. An adapter can raise a reconnect-pending reason on success (local subnets) and pass a post-save
// canonical re-read (advertised LANs) that re-syncs only this field's draft.
import { useEffect, useState, type ReactNode } from "react";
import { ApplyBadge, Button, Hint, Input, Section, SectionHead, type ApplyKind } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingPut, type RoutingPatch } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore, type DraftDirtyKey, type ReconnectReason } from "../../store";
import { cidrDraftDirty, validateCidrList } from "../../utils";

export interface CidrListCardProps {
  field: "localSubnets" | "advertisedSubnets"; // the store field holding the stored truth
  dirtyKey: DraftDirtyKey; // the unsaved-guard key this card owns
  summaryNoun: string; // the collapsed summary — the card's single name/state line: "<summaryNoun>: N" + the apply badge
  applyKind: ApplyKind;
  saveId: string;
  savedToast: string;
  reconnectReason?: ReconnectReason; // a successful save means the next connect changes something
  patch: (list: string[]) => RoutingPatch; // the PUT body — its keys ARE store fields (useRoutingPut)
  reread?: (setList: (list: string[]) => void) => () => Promise<RoutingPatch>; // post-save canonical re-read; setList re-syncs THIS card's draft
  inputId: string; // the input's id; the inline error reads <inputId>-error
  inputAriaLabel: string;
  placeholder: string;
  hint: ReactNode; // the card's single full explanation (plan #102: no headHint twin — one text per card)
  sectionId?: string; // the wrapper id (advertised-lans-card)
  sectionClassName?: string; // …and its hidden toggle (a non-exit device never advertises)
}

export default function CidrListCard({ field, dirtyKey, summaryNoun, applyKind, saveId, savedToast, reconnectReason, patch, reread, inputId, inputAriaLabel, placeholder, hint, sectionId, sectionClassName }: CidrListCardProps) {
  const { d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ value: x[field], routingRev: x.routingRev }), shallowEqual);

  // Card-local draft (vanilla kept it in the DOM): re-sync only when the store was re-fetched from the server.
  const [draft, setDraft] = useState(() => s.value.join(", "));
  useEffect(() => {
    setDraft(s.value.join(", "));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  // The unsaved guard (plan #74): keep store.draftDirty[dirtyKey] exactly "this draft differs from the stored truth" —
  // the comparison runs on every edit, re-sync and save (the save's routing-patch lands the typed list, making it equal).
  const dirty = cidrDraftDirty(draft, s.value);
  useEffect(() => {
    d({ type: "draft-dirty", key: dirtyKey, dirty });
  }, [d, dirty, dirtyKey]);

  const save = async () => {
    const list = draft.split(",").map((x) => x.trim()).filter(Boolean);
    // the server validates every field — an invalid one is a 400 with its reason, nothing saved
    const ok = await putRouting(patch(list), savedToast, reread ? reread((canon) => setDraft(canon.join(", "))) : undefined);
    if (ok && reconnectReason) d({ type: "reconnect-pending", reason: reconnectReason });
  };

  // inline gate (plan 72-state-to-action task 07): the server's own LanCidr refusal for the first bad segment, before any 400 round-trip
  const err = validateCidrList(draft);

  return (
    <Section id={sectionId} className={sectionClassName}>
      {/* collapsed by default: the summary shows the current state; a closed <details> keeps every id below queryable (UpdatesCard precedent) */}
      {/* plan #102 dedupe: the summary is the card's ONE name/state line (the apply badge rides it, visible collapsed too) — no SectionHead title twin */}
      <details>
        <summary>
          {`${summaryNoun}: ${s.value.length} `}
          <ApplyBadge kind={applyKind} />
        </summary>
        {/* title-less head (UpdatesCard precedent): just the card's save on the right */}
        <SectionHead
          actions={
            <Button id={saveId} variant="primary" disabled={!!err} onClick={() => void save()}>
              save
            </Button>
          }
        />
        <Input
          id={inputId}
          aria-label={inputAriaLabel}
          placeholder={placeholder}
          spellCheck="false"
          className={err ? "input-error" : undefined}
          aria-invalid={err ? true : undefined}
          title={err ?? undefined}
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
        />
        {err && <p id={inputId + "-error"} className="warn-text">{err}</p>}
        <Hint>{hint}</Hint>
      </details>
    </Section>
  );
}
