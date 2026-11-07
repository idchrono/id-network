// The Routing page's Local subnets card: CIDRs that bypass the tunnel (LAN, printer, NAS). The draft/gate/save flow
// lives in CidrListCard (plan #92 code-twin consolidation); this adapter picks the field, texts and ids and raises
// the "subnets" reconnect-pending note when a save lands — the bypass routes are installed at connect time.
import CidrListCard from "./CidrListCard";

export default function LocalSubnetsCard() {
  return (
    <CidrListCard
      field="localSubnets"
      dirtyKey="localSubnets"
      summaryNoun="local subnets"
      title="Local subnets"
      applyKind="next-connect"
      headHint="CIDRs that stay on the physical interface — LAN bypass in full-tunnel mode"
      saveId="save-local-subnets"
      savedToast="local subnets saved — applied at the next connect"
      reconnectReason="subnets"
      patch={(localSubnets) => ({ localSubnets })}
      inputId="local-subnets"
      inputAriaLabel="local subnets (comma-separated CIDRs)"
      placeholder="192.168.1.0/24, 10.0.0.0/8"
      hint={
        <>
          Comma-separated CIDRs (your LAN, printer, NAS…). Traffic to these destinations never enters the tunnel — it
          stays on this machine's physical interface even in full-tunnel mode. Stored locally (
          <code>~/.config/idnet/routing.json</code>) and applied at connect time.
        </>
      }
    />
  );
}
