// The Connection page's compact DNS summary (plan #144/#146): mode, chain and the live DoH warning only.
// All editing lives on the DNS page; this card never owns a form.
import { Badge, InlineNotice, Panel } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { dnsModeLineView } from "../../utils";

export default function DnsSummary() {
  const { d } = useClient();
  const s = useStore((x) => ({ mode: x.dnsMode, providers: x.dnsProviders, routeMode: x.routeMode, dns: x.stats?.dns }), shallowEqual);
  const forwarding = s.mode === "dns-forwarding";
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
        <p className="mini-line dim">Forwarder chain is stored but not used in this mode.</p>
      )}
      {line && <InlineNotice tone="warn" className="mini-warn">{line.text}</InlineNotice>}
      {s.routeMode === "mesh" && <InlineNotice tone="warn" className="mini-warn">DNS steering is inactive while Mesh only.</InlineNotice>}
    </Panel>
  );
}
