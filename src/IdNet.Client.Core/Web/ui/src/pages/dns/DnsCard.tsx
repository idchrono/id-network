// The DNS card — on the Connection page since plan #124 collapsed the eight tabs into four (it had been its own tab under plan
// web-ui-dns-updates-pages; still stored via /api/routing): machine-wide DNS egress.
// Form values are card-local drafts — synced from the store whenever it was re-fetched (routingRev), exactly the moments
// app.js called renderDnsSettings(); a failed save leaves the draft untouched. While mesh-only is set (plan
// mesh-only-mode) the card stays VISIBLE with an in-card warning: steering is inactive for that session; values are machine-wide and apply at the next full-tunnel connect — controls stay enabled, saving works. The system mode switches DNS handling off entirely — it has no DoH provider, so the box hides.
// Plan dns-doh-failover-cache: the provider choice is an ORDERED LIST — the failover chain tried one after another, rendered
// as rows with add/remove/↑/↓ affordances; the first row is the first provider tried. #save-dns sends the visible order verbatim.
import { useEffect, useState } from "react";
import { ApplyBadge, Button, ChevronDownIcon, ChevronUpIcon, Field, Hint, IconButton, Input, Section, SectionHead, Select, TrashIcon } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { shallowEqual, useStore } from "../../store";
import { dnsEntryTransport, validateDnsEntry } from "../../utils";

const DNS_PRESETS = ["cloudflare", "google", "adguard"];

// an entry's draft-normalized form: a preset name (any case) lands lowercase, a URL stays as typed-trimmed — dirty
// comparison and duplicate checks ride this, the saved shape is the same string the server already validated.
const norm = (v: string) => {
  const t = String(v || "").trim();
  return DNS_PRESETS.includes(t.toLowerCase()) ? t.toLowerCase() : t;
};

export default function DnsCard() {
  const { d } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore((x) => ({ dnsMode: x.dnsMode, dnsProviders: x.dnsProviders, routingRev: x.routingRev, routeMode: x.routeMode }), shallowEqual);
  const meshOnly = s.routeMode === "mesh";

  const [mode, setMode] = useState(s.dnsMode);
  const [list, setList] = useState<string[]>(() => (s.dnsProviders || []).map(norm));
  const [presetSel, setPresetSel] = useState("cloudflare"); // the add-row picker: a preset name or "custom"
  const [customUrl, setCustomUrl] = useState("");

  useEffect(() => {
    // re-sync after any server-truth refresh (entry, exit-nodes save, profile ops) — keyed on routingRev only, on purpose
    setMode(s.dnsMode);
    setList((s.dnsProviders || []).map(norm));
    setPresetSel("cloudflare");
    setCustomUrl("");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  // The unsaved guard (plan #74): keep store.draftDirty.dns exactly "this form differs from the stored truth" on every
  // edit, re-sync and save (the save's routing-patch lands mode/providers, making them equal). LIST ORDER IS PART OF THE
  // VALUE (plan dns-doh-failover-cache): swapping two rows is dirty even though the set is the same.
  const saved = (s.dnsProviders || []).map(norm);
  const dirty = mode !== s.dnsMode || list.length !== saved.length || list.some((v, i) => v !== saved[i]);
  useEffect(() => {
    d({ type: "draft-dirty", key: "dns", dirty });
  }, [d, dirty]);

  const addingCustom = presetSel === "custom";
  // inline gate (plan 72-state-to-action task 07 + dns-forwarding #135): the pending custom entry is a free forwarder
  // entry — https URL or IPv4[:port] — and the field shows the server grammar's own 400 wording while it isn't valid;
  // save stays blocked while an entry is invalid.
  const entryErr = addingCustom && customUrl.trim() !== "" ? validateDnsEntry(customUrl) : null;
  const candidate = addingCustom ? norm(customUrl) : presetSel;
  const dup = candidate !== "" && list.includes(candidate); // the chain has no use for the same provider twice
  const canAdd = candidate !== "" && !entryErr && !dup;

  const add = () => {
    if (!canAdd) return;
    setList([...list, candidate]);
    if (addingCustom) {
      setCustomUrl("");
      setPresetSel("cloudflare");
    }
  };
  const move = (i: number, dir: number) => {
    const j = i + dir;
    if (j < 0 || j >= list.length) return;
    const l = [...list];
    [l[i], l[j]] = [l[j], l[i]];
    setList(l);
  };

  const save = async () => {
    // the server validates mode + every entry — an invalid pair is a 400 with its reason, nothing saved; the visible ORDER is the chain order
    if (await putRouting({ dnsMode: mode, dnsProviders: list }, "DNS settings saved — applied at the next connect"))
      d({ type: "reconnect-pending", reason: "dns" }); // a live session keeps its DNS mode — the shell's banner offers the reconnect
  };

  return (
    <>
      <Section id="dns-card">
        {/* card-head unification: kit SectionHead — plan #113 D5 single-title rule: the nav names this page once, so the head carries
            no title: the dim subtitle reads, the apply badge + save sit right */}
        <SectionHead
          actions={
            <>
              <ApplyBadge kind="next-connect" />{" "}
              <Button id="save-dns" variant="primary" disabled={!!entryErr} onClick={() => void save()}>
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
          <option value="dns-forwarding">Forward DNS through this device's resolver — list below</option>
        </Select>
        {mode === "dns-forwarding" && (
          // only dns-forwarding has the forwarder list; system mode has none (the old dead #dns-provider-box id left with the row div — kit Field, plan #66 P2; dns-forwarding #135)
          <Field label="DNS forwarders" htmlFor="dns-provider">
            <p className="dim hint">Tried in order — when one fails, the next takes over.</p>
            {list.length === 0 && <p className="warn-text">No forwarders — a dns-forwarding session will fall back to system DNS at connect.</p>}
            {list.map((v, i) => (
              <div key={`${i}:${v}`} className="dns-provider-row row-actions" title={v}>
                <span className="dim">{i + 1}.</span>
                <span className="mono">{v}</span>
                <span className={`dns-entry-chip ${dnsEntryTransport(v) === "DNS" ? "plain" : "doh"}`}>{dnsEntryTransport(v)}</span>
                <IconButton className="ghost" label="move provider up" title={`move ${v} up`} disabled={i === 0} onClick={() => move(i, -1)}>
                  <ChevronUpIcon />
                  <span className="btn-label">move provider up</span>
                </IconButton>
                <IconButton className="ghost" label="move provider down" title={`move ${v} down`} disabled={i === list.length - 1} onClick={() => move(i, 1)}>
                  <ChevronDownIcon />
                  <span className="btn-label">move provider down</span>
                </IconButton>
                <IconButton className="danger" label="remove provider" title={`remove ${v}`} onClick={() => setList(list.filter((_, k) => k !== i))}>
                  <TrashIcon />
                  <span className="btn-label">remove provider</span>
                </IconButton>
              </div>
            ))}
            <div className="dns-provider-add">
              <Select id="dns-provider" value={presetSel} onChange={(e) => setPresetSel(e.target.value)}>
                {DNS_PRESETS.map((p) => (
                  <option key={p} value={p}>
                    {p}
                  </option>
                ))}
                <option value="custom">custom URL or IPv4…</option>
              </Select>
              <Input
                id="dns-provider-url"
                aria-label="custom forwarder entry"
                className={(addingCustom ? "" : "hidden") + (entryErr ? " input-error" : "")}
                placeholder="https://dns.example/dns-query or 192.168.1.1:5300"
                spellCheck="false"
                aria-invalid={entryErr ? true : undefined}
                title={entryErr ?? undefined}
                value={customUrl}
                onChange={(e) => setCustomUrl(e.target.value)}
              />
              <Button id="dns-provider-add" disabled={!canAdd} onClick={add}>
                add
              </Button>
            </div>
            {entryErr && <p id="dns-provider-url-error" className="warn-text">{entryErr}</p>}
          </Field>
        )}
        <Hint>
          Machine-local (<code>~/.config/idnet/routing.json</code>) and applied at connect time — a live session keeps the
          mode it connected with, so reconnect after saving. Not per profile: DNS egress shapes every connection this device
          makes. System: idnet leaves DNS alone — the OS resolvers answer everything as plain :53 (through the tunnel as
          ordinary traffic), mesh peers are reachable by overlay IP only, and per-domain exit rules cannot match. Forwarding:
          each entry carries its own transport — DoH entries are attributed to this machine's IP at the provider (the ISP only
          sees TLS), plain DNS servers answer from their own (LAN names included).
        </Hint>
      </Section>
    </>
  );
}
