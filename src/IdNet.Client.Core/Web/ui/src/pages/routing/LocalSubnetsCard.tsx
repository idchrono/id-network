// The Routing page's Local subnets card: CIDRs that bypass the tunnel (LAN, printer, NAS). The text input is a card-local
// draft that re-syncs from the store on routingRev — exactly the moments app.js re-rendered it from state.
import { useEffect, useState } from "react";
import { ApplyBadge, Button, Hint, Input, Section, SectionHead } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../../store";
import { cidrDraftDirty, validateCidrList } from "../../utils";

export default function LocalSubnetsCard() {
  const { d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ localSubnets: x.localSubnets, routingRev: x.routingRev }), shallowEqual);

  // Card-local draft (vanilla kept it in the DOM): re-sync only when the store was re-fetched from the server.
  const [draft, setDraft] = useState(() => s.localSubnets.join(", "));
  useEffect(() => {
    setDraft(s.localSubnets.join(", "));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  // The unsaved guard (plan #74): keep store.draftDirty.localSubnets exactly "this draft differs from the stored truth" —
  // the comparison runs on every edit, re-sync and save (the save's routing-patch lands the typed list, making it equal).
  const dirty = cidrDraftDirty(draft, s.localSubnets);
  useEffect(() => {
    d({ type: "draft-dirty", key: "localSubnets", dirty });
  }, [d, dirty]);

  const save = async () => {
    const list = draft.split(",").map((x) => x.trim()).filter(Boolean);
    if (await putRouting({ localSubnets: list }, "local subnets saved — applied at the next connect"))
      d({ type: "reconnect-pending", reason: "subnets" }); // the bypass routes are installed at connect time
  };

  // inline gate (plan 72-state-to-action task 07): the server's own LanCidr refusal for the first bad segment, before any 400 round-trip
  const err = validateCidrList(draft);

  return (
    <Section>
      {/* collapsed by default: the summary shows the current state; a closed <details> keeps every id below queryable (UpdatesCard precedent) */}
      <details>
        <summary>{`local subnets: ${s.localSubnets.length}`}</summary>
        {/* card-head unification: kit SectionHead — title left, save right */}
        <SectionHead
          title={
            <>
              Local subnets <ApplyBadge kind="next-connect" />
            </>
          }
          actions={
            <Button id="save-local-subnets" variant="primary" disabled={!!err} onClick={() => void save()}>
              save
            </Button>
          }
        >
          <span className="dim">CIDRs that stay on the physical interface — LAN bypass in full-tunnel mode</span>
        </SectionHead>
        <Input
          id="local-subnets"
          aria-label="local subnets (comma-separated CIDRs)"
          placeholder="192.168.1.0/24, 10.0.0.0/8"
          spellCheck="false"
          className={err ? "input-error" : undefined}
          aria-invalid={err ? true : undefined}
          title={err ?? undefined}
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
        />
        {err && <p id="local-subnets-error" className="warn-text">{err}</p>}
        <Hint>
          Comma-separated CIDRs (your LAN, printer, NAS…). Traffic to these destinations never enters the tunnel — it
          stays on this machine's physical interface even in full-tunnel mode. Stored locally (
          <code>~/.config/idnet/routing.json</code>) and applied at connect time.
        </Hint>
      </details>
    </Section>
  );
}
