// The Connection page's compact DNS summary (plan #144): mode, chain and the live DoH warning only.
// All editing lives on the DNS page; this card never owns a form.
import { ApplyBadge, Button, Section, SectionHead } from "@idnet/ui";
import { useClient } from "../../client";
import { shallowEqual, useStore } from "../../store";
import { dnsModeLineView } from "../../utils";

export default function DnsSummary() {
  const { d } = useClient();
  const s = useStore((x) => ({ mode: x.dnsMode, providers: x.dnsProviders, routeMode: x.routeMode, dns: x.stats?.dns }), shallowEqual);
  const forwarding = s.mode === "dns-forwarding";
  const line = dnsModeLineView(s.dns);
  return (
    <Section id="dns-summary">
      <SectionHead
        title="DNS"
        actions={
          <>
            {line ? null : <ApplyBadge kind="next-connect" />}
            <Button variant="ghost" onClick={() => d({ type: "page", page: "dns" })}>Manage DNS →</Button>
          </>
        }
      />
      <p className="dns-summary-mode">{forwarding ? "Forward through this device's resolver" : "Don't touch system DNS"}</p>
      {forwarding ? (
        <div className="dns-summary-chain">
          {(s.providers || []).map((p, i) => <span key={`${i}:${p}`} className="badge">{i + 1}. {p}</span>)}
        </div>
      ) : (
        <p className="dim hint">Foreign names use the OS resolver; <code>*.idnet</code> stays on the mesh.</p>
      )}
      {line && <p className="warn-text hint">{line.text}</p>}
      {s.routeMode === "mesh" && <p className="warn-text hint">DNS steering is inactive while Mesh only.</p>}
    </Section>
  );
}
