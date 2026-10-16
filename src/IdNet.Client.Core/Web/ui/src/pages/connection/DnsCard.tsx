// The Connection page's DNS card (plan client-dns-modes; still stored via /api/routing): machine-wide DNS egress.
// Form values are card-local drafts — synced from the store whenever it was re-fetched (routingRev), exactly the moments
// app.js called renderDnsSettings(); a failed save leaves the draft untouched. While mesh-only is set (plan
// mesh-only-mode) the card hides (.hidden) with the dim hint — the control ids stay in the DOM and the stored mode/provider
// are untouched (no auto-clear); a mesh-only session never redirects DNS anyway. The 4th mode, system (plan
// client-dns-system-mode), switches DNS forwarding off entirely — like gateway it has no DoH provider, so the box hides.
import { useEffect, useState } from "react";
import ApplyBadge from "../../components/ApplyBadge";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../../store";
import { MESH_ONLY_HINT } from "./meshOnly";
import Hint from "../../components/Hint";

const DNS_PRESETS = ["cloudflare", "google", "adguard"];

const presetOf = (provider: string) => (DNS_PRESETS.includes(String(provider || "cloudflare").toLowerCase()) ? String(provider).toLowerCase() : "custom");
const customOf = (provider: string) => (presetOf(provider) === "custom" ? String(provider || "") : "");

export default function DnsCard() {
  const { d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ dnsMode: x.dnsMode, dohProvider: x.dohProvider, routingRev: x.routingRev, fullTunnel: x.fullTunnel }), shallowEqual);
  const meshOnly = !s.fullTunnel;

  const [mode, setMode] = useState(s.dnsMode);
  const [preset, setPreset] = useState(() => presetOf(s.dohProvider || "cloudflare"));
  const [customUrl, setCustomUrl] = useState(() => customOf(s.dohProvider || "cloudflare"));

  useEffect(() => {
    // re-sync after any server-truth refresh (entry, exit-nodes save, profile ops) — keyed on routingRev only, on purpose
    setMode(s.dnsMode);
    setPreset(presetOf(s.dohProvider || "cloudflare"));
    setCustomUrl(customOf(s.dohProvider || "cloudflare"));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  const save = async () => {
    const provider = preset === "custom" ? customUrl.trim() : preset;
    // the server validates mode + provider — an invalid pair is a 400 with its reason, nothing saved
    if (await putRouting({ dnsMode: mode, dohProvider: provider }, "DNS settings saved — applied at the next connect"))
      d({ type: "reconnect-pending", reason: "dns" }); // a live session keeps its DNS mode — the shell's banner offers the reconnect
  };

  return (
    <>
      <section className={"card-block" + (meshOnly ? " hidden" : "")}>
        <h2>
          DNS <ApplyBadge kind="next-connect" />
        </h2>
        <div className="net-head">
          <span className="dim">
            Where foreign-name lookups go while connected — one machine-wide choice for every profile (<code>*.idnet</code>{" "}
            always resolves from the mesh)
          </span>
          <span className="spacer"></span>
          <button id="save-dns" className="primary" onClick={() => void save()}>
            save
          </button>
        </div>
        <div className="field">
          <label htmlFor="dns-mode">DNS for foreign names</label>
          <select id="dns-mode" value={mode} onChange={(e) => setMode(e.target.value)}>
            <option value="direct-doh">DoH, direct — from this machine's own connection (default)</option>
            <option value="tunnel-doh">DoH through the mesh — leaves from the exit gateway</option>
            <option value="gateway">Served by the exit gateway (DNS rides the tunnel)</option>
            <option value="system">Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide)</option>
          </select>
        </div>
        {mode !== "gateway" && mode !== "system" && (
          // gateway and system modes have no provider choice
          <div className="field" id="dns-provider-box">
            <label htmlFor="dns-provider">DoH provider</label>
            <select id="dns-provider" value={preset} onChange={(e) => setPreset(e.target.value)}>
              <option value="cloudflare">cloudflare</option>
              <option value="google">google</option>
              <option value="adguard">adguard</option>
              <option value="custom">custom URL…</option>
            </select>
            <input
              id="dns-provider-url"
              aria-label="custom DoH URL"
              className={preset === "custom" ? undefined : "hidden"}
              placeholder="https://dns.example/dns-query"
              spellCheck="false"
              value={customUrl}
              onChange={(e) => setCustomUrl(e.target.value)}
            />
          </div>
        )}
        <Hint>
          Machine-local (<code>~/.config/idnet/routing.json</code>) and applied at connect time — a live session keeps the
          mode it connected with, so reconnect after saving. Not per profile: DNS egress shapes every connection this device
          makes. Direct DoH: lookups are attributed to this machine's IP at the provider; your ISP only sees TLS to it.
          Gateway: the pre-DoH path (needs a Dns-capable exit node). System: idnet leaves DNS alone — the OS resolvers
          answer everything as plain :53 (through the tunnel as ordinary traffic), mesh peers are reachable by overlay IP
          only, and per-domain exit rules cannot match.
        </Hint>
      </section>
      {meshOnly && <p className="dim hint">{MESH_ONLY_HINT}</p>}
    </>
  );
}
