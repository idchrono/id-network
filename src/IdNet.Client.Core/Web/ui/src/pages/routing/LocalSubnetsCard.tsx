// The Routing page's Local subnets card: CIDRs that bypass the tunnel (LAN, printer, NAS). The text input is a card-local
// draft that re-syncs from the store on routingRev — exactly the moments app.js re-rendered it from state.
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../../store";
import Hint from "../../components/Hint";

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

  const save = async () => {
    const list = draft.split(",").map((x) => x.trim()).filter(Boolean);
    if (await putRouting({ localSubnets: list }, "local subnets saved — applied at the next connect"))
      d({ type: "reconnect-pending", reason: "subnets" }); // the bypass routes are installed at connect time
  };

  return (
    <section className="card-block">
      {/* collapsed by default: the summary shows the current state; a closed <details> keeps every id below queryable (UpdatesCard precedent) */}
      <details>
        <summary>{`local subnets: ${s.localSubnets.length}`}</summary>
        {/* card-head unification: the .net-head pattern — title left, save right via .spacer */}
        <div className="net-head">
          <h2>
            Local subnets <ApplyBadge kind="next-connect" />
          </h2>
          <span className="dim">CIDRs that stay on the physical interface — LAN bypass in full-tunnel mode</span>
          <span className="spacer"></span>
          <button id="save-local-subnets" className="primary" onClick={() => void save()}>
            save
          </button>
        </div>
        <input
          id="local-subnets"
          aria-label="local subnets (comma-separated CIDRs)"
          placeholder="192.168.1.0/24, 10.0.0.0/8"
          spellCheck="false"
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
        />
        <Hint>
          Comma-separated CIDRs (your LAN, printer, NAS…). Traffic to these destinations never enters the tunnel — it
          stays on this machine's physical interface even in full-tunnel mode. Stored locally (
          <code>~/.config/idnet/routing.json</code>) and applied at connect time.
        </Hint>
      </details>
    </section>
  );
}
