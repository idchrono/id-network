// The Connection page's compact DNS summary (plan #144/#146): mode, chain and the live DoH warning only.
// All editing lives on the DNS page; this card never owns a form.
import { Badge, InlineNotice, Panel } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { dnsModeLineView } from "../../utils";

export default function DnsSummary() {
  const { d } = useClient();
  const s = useStore((x) => ({ mode: x.dnsMode, providers: x.dnsProviders, dns: x.stats?.dns }), shallowEqual);
  // Plan exit-node-role honesty (#181): while the exit role stands the session FORCES system DNS at connect (Engine) —
  // the summary reports that truth, not the stored routing.json mode, so the card never claims a chain that cannot run.
  const exitRole = useStore((x) => x.st.exitNode === true);
  const forwarding = !exitRole && s.mode === "dns-forwarding";
  const line = dnsModeLineView(s.dns);
  return (
    <Panel id="dns-summary" title="DNS" actions={
      <>
        {line && <Badge tone="warn" className="mini-badge">{line.text.match(/\d+ DoH error/)?.[0] || "DoH errors"}</Badge>}
        <button className="btn-link" type="button" onClick={() => d({ type: "page", page: "dns" })}>Manage DNS →</button>
      </>
    }>
      <p className="mini-line">{forwarding ? "Forward through this device's resolver" : "System resolver — no forwarding"}</p>
      {forwarding ? (
        <div className="forwarders">
          {(s.providers || []).map((p, i) => (
            <span className="forwarder" key={`${i}:${p}`}><b>{i + 1}. {p}</b><span className="kind">{/^\d/.test(p) ? "DNS" : "DOH"}</span></span>
          ))}
        </div>
      ) : (
        <p className="mini-line dim">{exitRole ? "the exit role forces system DNS — the stored chain waits for a consumer restart" : "Forwarder chain is stored but not used in this mode."}</p>
      )}
      {line && <InlineNotice tone="warn" className="mini-warn">{line.text}</InlineNotice>}
    </Panel>
  );
}
