// The DNS settings page (plan #144): the old Connection DNS card, lifted into its own page. The
// machine-wide `/api/routing` contract and the ordered-chain semantics are unchanged; the page only
// adds the page header and a visible discard alongside the existing save.
import { useEffect, useState } from "react";
import { ApplyBadge, Button, InlineNotice, Input, OrderedListEditor, PageHeader, Section, Select } from "@idnet/ui";
import { useClient } from "../client";
import { useRoutingPut } from "../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../store";
import { dnsEntryTransport, validateDnsEntry } from "../utils";

const DNS_PRESETS = ["cloudflare", "google", "adguard"];
const norm = (v: string) => {
  const t = String(v || "").trim();
  return DNS_PRESETS.includes(t.toLowerCase()) ? t.toLowerCase() : t;
};

export default function DnsPage({ hidden }: { hidden: boolean }) {
  const { d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ dnsMode: x.dnsMode, dnsProviders: x.dnsProviders, routingRev: x.routingRev, routeMode: x.routeMode }), shallowEqual);
  const [mode, setMode] = useState(s.dnsMode);
  const [list, setList] = useState<string[]>(() => (s.dnsProviders || []).map(norm));
  const [presetSel, setPresetSel] = useState("cloudflare");
  const [customUrl, setCustomUrl] = useState("");

  const reset = () => {
    setMode(s.dnsMode);
    setList((s.dnsProviders || []).map(norm));
    setPresetSel("cloudflare");
    setCustomUrl("");
  };
  useEffect(() => {
    reset();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  const saved = (s.dnsProviders || []).map(norm);
  const dirty = mode !== s.dnsMode || list.length !== saved.length || list.some((v, i) => v !== saved[i]);
  useEffect(() => {
    d({ type: "draft-dirty", key: "dns", dirty });
  }, [d, dirty]);

  const addingCustom = presetSel === "custom";
  const entryErr = addingCustom && customUrl.trim() !== "" ? validateDnsEntry(customUrl) : null;
  const candidate = addingCustom ? norm(customUrl) : presetSel;
  const dup = candidate !== "" && list.includes(candidate);
  const canAdd = candidate !== "" && !entryErr && !dup;

  const add = () => {
    if (!canAdd) return;
    setList([...list, candidate]);
    if (addingCustom) { setCustomUrl(""); setPresetSel("cloudflare"); }
  };
  const save = async () => {
    if (await putRouting({ dnsMode: mode, dnsProviders: list }, "DNS settings saved — applied at the next connect"))
      d({ type: "reconnect-pending", reason: "dns" });
  };

  return (
    <div id="page-dns" className={"single page" + (hidden ? " hidden" : "")}>
      <PageHeader
        title="DNS"
        subtitle={<>DNS for foreign names while connected — one machine-wide choice for every profile (<code>*.idnet</code> always resolves from the mesh).</>}
        actions={<><ApplyBadge kind="next-connect" />{dirty && <Button variant="ghost" onClick={reset}>discard</Button>}<Button id="save-dns" variant="primary" disabled={!!entryErr} onClick={() => void save()}>save</Button></>}
      />
      {s.routeMode === "mesh" && <InlineNotice tone="warn" title="Mesh only">DNS steering is inactive while Mesh only — these settings apply to full-tunnel connections.</InlineNotice>}
      <Section id="dns-card">
        <Select id="dns-mode" aria-label="DNS for foreign names" value={mode} onChange={(e) => setMode(e.target.value)}>
          <option value="system">Don't touch system DNS — no forwarding (*.idnet won't resolve system-wide) (default)</option>
          <option value="dns-forwarding">Forward DNS through this device's resolver — list below</option>
        </Select>
        {mode === "dns-forwarding" && (
          <div className="dns-page-chain">
            <div className="dns-chain-head"><h3>DNS forwarders</h3><span className="dim hint">Tried in order — when one fails, the next takes over.</span></div>
            {list.length === 0 && <p className="warn-text">No forwarders — a dns-forwarding session will fall back to system DNS at connect.</p>}
            <OrderedListEditor
              items={list}
              ariaLabel="DNS forwarders"
              getKey={(v, i) => `${i}:${v}`}
              renderItem={(v) => <span className="dns-provider-name"><span className="dim">{list.indexOf(v) + 1}.</span> <span className="mono">{v}</span> <span className={`dns-entry-chip ${dnsEntryTransport(v) === "DNS" ? "plain" : "doh"}`}>{dnsEntryTransport(v)}</span></span>}
              onMove={(from, to) => { const next = [...list]; [next[from], next[to]] = [next[to], next[from]]; setList(next); }}
              onRemove={(i) => setList(list.filter((_, k) => k !== i))}
              empty={<span className="dim">no forwarders yet</span>}
            />
            <div className="dns-provider-add">
              <Select id="dns-provider" value={presetSel} onChange={(e) => setPresetSel(e.target.value)}>
                {DNS_PRESETS.map((p) => <option key={p} value={p}>{p}</option>)}
                <option value="custom">custom URL or IPv4…</option>
              </Select>
              <Input id="dns-provider-url" aria-label="custom forwarder entry" className={(addingCustom ? "" : "hidden") + (entryErr ? " input-error" : "")} placeholder="https://dns.example/dns-query or 192.168.1.1:5300" spellCheck="false" aria-invalid={entryErr ? true : undefined} title={entryErr ?? undefined} value={customUrl} onChange={(e) => setCustomUrl(e.target.value)} />
              <Button id="dns-provider-add" disabled={!canAdd} onClick={add}>add</Button>
            </div>
            {entryErr && <p id="dns-provider-url-error" className="warn-text">{entryErr}</p>}
          </div>
        )}
        <details className="hint">
          <summary>how it works</summary>
          Machine-local (<code>~/.config/idnet/routing.json</code>) and applied at connect time — a live session keeps the mode it connected with, so reconnect after saving. Not per profile: DNS egress shapes every connection this device makes. System: idnet leaves DNS alone — the OS resolvers answer everything as plain :53 (through the tunnel as ordinary traffic), mesh peers are reachable by overlay IP only, and per-domain exit rules cannot match. Forwarding: each entry carries its own transport — DoH entries are attributed to this machine's IP at the provider (the ISP only sees TLS), plain DNS servers answer from their own (LAN names included).
        </details>
      </Section>
    </div>
  );
}
