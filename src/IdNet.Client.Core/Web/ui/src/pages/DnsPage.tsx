// DNS settings page (plan #144/#146): composed only from @idnet/ui primitives. The machine-wide /api/routing
// contract and the ordered-chain semantics are unchanged.
import { useEffect, useState } from "react";
import { ApplyBadge, Badge, Button, Disclosure, GridToolbar, InlineNotice, Input, OrderedListEditor, PageHeader, Panel, Select, SettingRow, Stack } from "@idnet/ui";
import { useClient } from "../client";
import { exitRoleBanner } from "./connection/exitRole";
import LocalNetworkCard from "./dns/LocalNetworkCard";
import { useRoutingPut } from "../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../store";
import { dnsEntryTransport, dnsModeLineView, validateDnsEntry } from "../utils";

const DNS_PRESETS = ["cloudflare", "google", "adguard", "system"]; // plan system-dns #167: the alias is an ordinary chain entry; connect expands it
const norm = (v: string) => {
  const t = String(v || "").trim();
  return DNS_PRESETS.includes(t.toLowerCase()) ? t.toLowerCase() : t;
};

export default function DnsPage({ hidden }: { hidden: boolean }) {
  const { d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ dnsMode: x.dnsMode, dnsProviders: x.dnsProviders, systemDns: x.systemDns, routingRev: x.routingRev, dns: x.stats?.dns }), shallowEqual);
  // Plan #181: the exit role forces dnsMode=System at connect — the page stays truthful (stored values shown, nothing editable).
  const exitRole = useStore((x) => x.st.exitNode === true);
  const dnsRoleBanner = useStore((x) => exitRoleBanner(x.st));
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
  const line = dnsModeLineView(s.dns);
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

  // plan system-dns #167: the detected servers are a read-only mirror; add only inserts the alias literal — once per
  // chain, the preset-dedupe rule (the engine would dedupe addresses anyway, the UI just never offers it twice).
  const systemAdded = list.some((v) => v.toLowerCase() === "system");
  const addSystem = () => {
    if (!systemAdded) setList([...list, "system"]);
  };
  const save = async () => {
    if (await putRouting({ dnsMode: mode, dnsProviders: list }, "DNS settings saved — applied at the next connect"))
      d({ type: "reconnect-pending", reason: "dns" });
  };

  return (
    <div id="page-dns" className={"single page" + (hidden ? " hidden" : "")}>
      {/* Plan exit-node-role honesty (#181): the exit session forces dnsMode=System — this page edits nothing that can
          apply while the role stands. One disabled fieldset over the whole page + the role banner (task 06 shape). */}
      {dnsRoleBanner && <Stack gap="md"><InlineNotice tone="warn" title="Exit node">{dnsRoleBanner}</InlineNotice></Stack>}
      <fieldset id="dns-role-gate" className="role-gate" disabled={exitRole} style={{ border: 0, margin: 0, padding: 0, minWidth: 0 }}>
        <PageHeader
          title="DNS"
          subtitle={<>DNS for foreign names while connected — one machine-wide choice for every profile (<code>*.idnet</code> always resolves from the mesh).</>}
          actions={<><ApplyBadge kind="next-connect" />{dirty && <Button variant="ghost" onClick={reset}>discard</Button>}<Button id="save-dns" variant="primary" disabled={!!entryErr} onClick={() => void save()}>save</Button></>}
        />
        <Stack gap="md">
        <Panel id="dns-card">
          <SettingRow
            label="Mode"
            help="How foreign names are resolved while connected"
            description={<>Forward mode sends foreign names through the ordered chain below; <code>*.idnet</code> still resolves from the mesh. System mode hands DNS back to the OS.</>}
          >
            <Select id="dns-mode" aria-label="DNS for foreign names" value={mode} onChange={(e) => setMode(e.target.value)}>
              <option value="system">System resolver — no forwarding (*.idnet won't resolve system-wide)</option>
              <option value="dns-forwarding">Forward DNS through this device's resolver — list below</option>
            </Select>
          </SettingRow>

          {mode === "dns-forwarding" && (
            <div className="dns-page-chain">
              <Panel
                inset
                title="DNS forwarders"
                subtitle="Tried in order — first working answer wins."
                actions={<Badge>{list.length}</Badge>}
              >
                {s.systemDns.length === 0 ? (
                  <InlineNotice tone="info" title="System DNS">Could not detect this machine's DNS servers — a saved <code>system</code> entry expands when a network provides them.</InlineNotice>
                ) : (
                  <SettingRow label="System DNS" help="What this machine uses right now" description={<>The <code>system</code> entry follows these servers at every connect.</>}>
                    <span className="ui-inline" id="dns-system-row">
                      {s.systemDns.map((srv, i) => (
                        <span key={`${i}:${srv.address}`} className="ui-inline"><span className="mono">{srv.address}</span><span className="dim">· {srv.source}</span></span>
                      ))}
                      <Button id="dns-system-add" disabled={systemAdded} onClick={addSystem}>{systemAdded ? "added" : "add"}</Button>
                    </span>
                  </SettingRow>
                )}
                {list.length === 0 && <InlineNotice tone="warn">No forwarders — a dns-forwarding session will fall back to system DNS at connect.</InlineNotice>}
                <OrderedListEditor
                  items={list}
                  ariaLabel="DNS forwarders"
                  getKey={(v, i) => `${i}:${v}`}
                  renderItem={(v) => <span className="ui-inline"><span className="dim">{list.indexOf(v) + 1}.</span><span className="mono">{v}</span><Badge>{dnsEntryTransport(v)}</Badge></span>}
                  onMove={(from, to) => { const next = [...list]; [next[from], next[to]] = [next[to], next[from]]; setList(next); }}
                  onRemove={(i) => setList(list.filter((_, k) => k !== i))}
                  empty={<span className="dim">no forwarders yet</span>}
                />
                <GridToolbar>
                  <Select id="dns-provider" value={presetSel} onChange={(e) => setPresetSel(e.target.value)}>
                    {DNS_PRESETS.map((p) => <option key={p} value={p}>{p === "system" ? "system — this machine's DNS" : p}</option>)}
                    <option value="custom">custom URL or IPv4…</option>
                  </Select>
                  <Input id="dns-provider-url" aria-label="custom forwarder entry" className={(addingCustom ? "" : "hidden") + (entryErr ? " input-error" : "")} placeholder="https://dns.example/dns-query or 192.168.1.1:5300" spellCheck="false" aria-invalid={entryErr ? true : undefined} title={entryErr ?? undefined} value={customUrl} onChange={(e) => setCustomUrl(e.target.value)} />
                  <Button id="dns-provider-add" disabled={!canAdd} onClick={add}>add</Button>
                </GridToolbar>
                {entryErr && <InlineNotice tone="err">{entryErr}</InlineNotice>}
              </Panel>
            </div>
          )}

          {line && <InlineNotice tone="warn" title={line.text.match(/\d+ DoH error/)?.[0] || "DoH warning"}>{line.text}</InlineNotice>}
          <InlineNotice tone="info" title="Apply semantics">DNS mode and the forwarder chain apply at the next connect; the warning reflects the live resolver.</InlineNotice>
          <Disclosure title="How it works" meta="mesh names first · forwarders for the rest">
            Machine-local (<code>~/.config/idnet/routing.json</code>) and applied at connect time — a live session keeps the mode it connected with, so reconnect after saving. Not per profile: DNS egress shapes every connection this device makes. System: idnet leaves DNS alone — the OS resolvers answer everything as plain :53 (through the tunnel as ordinary traffic), mesh peers are reachable by overlay IP only, and per-domain exit rules cannot match. Forwarding: each entry carries its own transport — DoH entries are attributed to this machine's IP at the provider (the ISP only sees TLS), plain DNS servers answer from their own (LAN names included).
          </Disclosure>
        </Panel>
        {/* Spec #345: the LAN bypass setting is back — a focused editor over the table's `ip → local` rows, its own
            save inside its panel (the header's save above stays DNS-only). */}
        <LocalNetworkCard />
        </Stack>
      </fieldset>
    </div>
  );
}
