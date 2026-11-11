// The DNS card — on the Connection page since plan #124 collapsed the eight tabs into four (it had been its own tab under plan
// web-ui-dns-updates-pages; still stored via /api/routing): machine-wide DNS egress.
// Form values are card-local drafts — synced from the store whenever it was re-fetched (routingRev), exactly the moments
// app.js called renderDnsSettings(); a failed save leaves the draft untouched. While mesh-only is set (plan
// mesh-only-mode) the card stays VISIBLE with an in-card warning: steering is inactive for that session; values are machine-wide and apply at the next full-tunnel connect — controls stay enabled, saving works. The system mode switches DNS handling off entirely — it has no DoH provider, so the box hides.
import { useEffect, useState } from "react";
import { ApplyBadge, Button, Field, Hint, Input, Section, SectionHead, Select } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../../store";
import { validateDohUrl } from "../../utils";

const DNS_PRESETS = ["cloudflare", "google", "adguard"];

const presetOf = (provider: string) => (DNS_PRESETS.includes(String(provider || "cloudflare").toLowerCase()) ? String(provider).toLowerCase() : "custom");
const customOf = (provider: string) => (presetOf(provider) === "custom" ? String(provider || "") : "");

export default function DnsCard() {
  const { d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ dnsMode: x.dnsMode, dohProvider: x.dohProvider, routingRev: x.routingRev, routeMode: x.routeMode }), shallowEqual);
  const meshOnly = s.routeMode === "mesh";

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

  // The unsaved guard (plan #74): keep store.draftDirty.dns exactly "this form differs from the stored truth" on every
  // edit, re-sync and save (the save's routing-patch lands mode/provider, making them equal). A preset stored in another
  // case compares like presetOf normalizes it; a custom URL compares trimmed, as the save sends it.
  const savedPreset = presetOf(s.dohProvider || "cloudflare");
  const savedCustom = savedPreset === "custom" ? String(s.dohProvider || "") : "";
  const dirty = mode !== s.dnsMode || preset !== savedPreset || (preset === "custom" && customUrl.trim() !== savedCustom);
  useEffect(() => {
    d({ type: "draft-dirty", key: "dns", dirty });
  }, [d, dirty]);

  const save = async () => {
    const provider = preset === "custom" ? customUrl.trim() : preset;
    // the server validates mode + provider — an invalid pair is a 400 with its reason, nothing saved
    if (await putRouting({ dnsMode: mode, dohProvider: provider }, "DNS settings saved — applied at the next connect"))
      d({ type: "reconnect-pending", reason: "dns" }); // a live session keeps its DNS mode — the shell's banner offers the reconnect
  };

  // inline gate (plan 72-state-to-action task 07): a non-empty custom URL must be https — the field shows SetDns's own 400 wording
  // while it isn't. An empty custom URL keeps today's server-authority behaviour (it resets to the default preset).
  const dohErr = preset === "custom" ? validateDohUrl(customUrl) : null;

  return (
    <>
      <Section id="dns-card">
        {/* card-head unification: kit SectionHead — plan #113 D5 single-title rule: the nav names this page once, so the head carries
            no title: the dim subtitle reads, the apply badge + save sit right */}
        <SectionHead
          actions={
            <>
              <ApplyBadge kind="next-connect" />{" "}
              <Button id="save-dns" variant="primary" disabled={!!dohErr} onClick={() => void save()}>
                save
              </Button>
            </>
          }
        >
          <span className="dim">
            DNS for foreign names while connected — one machine-wide choice for every profile (<code>*.idnet</code>{" "}
            always resolves from the mesh)
          </span>
        </SectionHead>
        {/* plan web-ui-dns-updates-pages: no more self-hiding under mesh-only — the card stays editable, this line says why nothing happens now */}
        {meshOnly && <p className="warn-text hint">DNS steering is inactive while Mesh Only — these settings apply to full-tunnel connections.</p>}
        {/* plan #102 dedupe: the select is this page's only control in its default shape — the Field twin went, the subtitle names it once (aria-label keeps it named for AT) */}
        <Select id="dns-mode" aria-label="DNS for foreign names" value={mode} onChange={(e) => setMode(e.target.value)}>
          <option value="system">Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide) (default)</option>
          <option value="direct-doh">DoH, direct — from this machine's own connection</option>
        </Select>
        {mode === "direct-doh" && (
          // only direct-doh has a provider choice; system mode has none (the old dead #dns-provider-box id left with the row div — kit Field, plan #66 P2)
          <Field label="DoH provider" htmlFor="dns-provider">
            <Select id="dns-provider" value={preset} onChange={(e) => setPreset(e.target.value)}>
              <option value="cloudflare">cloudflare</option>
              <option value="google">google</option>
              <option value="adguard">adguard</option>
              <option value="custom">custom URL…</option>
            </Select>
            <Input
              id="dns-provider-url"
              aria-label="custom DoH URL"
              className={(preset === "custom" ? "" : "hidden") + (dohErr ? " input-error" : "")}
              placeholder="https://dns.example/dns-query"
              spellCheck="false"
              aria-invalid={dohErr ? true : undefined}
              title={dohErr ?? undefined}
              value={customUrl}
              onChange={(e) => setCustomUrl(e.target.value)}
            />
            {dohErr && <p id="dns-provider-url-error" className="warn-text">{dohErr}</p>}
          </Field>
        )}
        <Hint>
          Machine-local (<code>~/.config/idnet/routing.json</code>) and applied at connect time — a live session keeps the
          mode it connected with, so reconnect after saving. Not per profile: DNS egress shapes every connection this device
          makes. System: idnet leaves DNS alone — the OS resolvers answer everything as plain :53 (through the tunnel as
          ordinary traffic), mesh peers are reachable by overlay IP only, and per-domain exit rules cannot match. Direct
          DoH: lookups are attributed to this machine's IP at the provider; your ISP only sees TLS to it.
        </Hint>
      </Section>
    </>
  );
}
