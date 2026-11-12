// The Internet filter section on the Traffic page (plan internet-filter #161, spec voice "Internet filter"): the mode
// select (Off / All / WhiteList / BlackList) above ONE list editor whose every entry is classified client-side exactly
// like the CLI's `internet-filter add` — a dotted-quad before a slash is CIDR intent (`a.b.c.d/p`), anything else a
// domain regex — so the two wire arrays (internetFilter.domains / .cidrs) stay invisible behind one list. Save rides the
// internetFilter PUT slot: ONE PUT of the whole {mode,domains,cidrs} block (a present key replaces it; the card never
// sends null), and it applies to the live session without reconnect. Like the DnsCard/CidrListCard the form values are a
// card-local draft re-synced from the store on routingRev; the store field is the server truth (the hero's mode-"all"
// status line reads THAT, never this draft).
// Inline per-entry errors come from the dry run (POST /api/routing/check with the draft block — the useRoutingCheck
// pattern: 300 ms debounce, sequence counter, uid-keyed messages so a delete mid-flight never shifts an error onto its
// neighbour, failures silent); the save is blocked while a marked entry stands, with the same messages the save's 400
// would carry.
// Disabled states, each with its visible reason: no connected full-tunnel session / an exit-node session (the filter
// never judges those — the routingInertHint "kept, not applied" pattern) and platform.filterDomains === false (the
// generic platform lock: the domain side locks with platform.filterDomainsReason, CIDR entries stay usable; a save
// that would carry domain entries is refused here exactly as the PUT would 400 it — no platform sets the lock since
// #160 gave Android DNS observation, the branch survives pinned in vitest). While the engine says the domain rules are inert for THIS
// session (stats dns.filterInertReason — e.g. DNS mode 'system'), the card quotes it next to the list like the
// exit-rules inert note. The refusal counter (stats cumulative drops.refusedFilter) rides the head.
// The unsaved-changes guard: the UnsavedDot registry is pinned to the three card drafts (store.test.ts), so this card
// registers its own beforeunload while its draft differs — a reload never silently loses it.
import { useEffect, useMemo, useRef, useState } from "react";
import { Badge, Button, Disclosure, GridToolbar, InlineNotice, Input, OrderedListEditor, Panel, Select, SettingRow } from "@idnet/ui";
import { useClient } from "../../client";
import { useRoutingPut } from "../../hooks/useRoutingPut";
import { CHECK_DEBOUNCE_MS } from "../../hooks/useRoutingCheck";
import { shallowEqual, useStore } from "../../store";
import type { InternetFilterBlock, InternetFilterMode } from "../../types";
import { nextUid } from "../../utils";

// One editor row: the client-only uid (the check-error key + React key, never sent) over the entry text.
interface FilterRow {
  uid: string;
  value: string;
}

// The CLI's LooksLikeCidr mirrored: a slash preceded by a dotted numeric is CIDR intent even when the prefix is broken
// ("999.1.1.1/33"), so the check's CIDR wording names it instead of the typo quietly becoming a (valid!) regex.
const CIDR_INTENT = /^\d{1,3}(\.\d{1,3}){1,3}\//;
export const isCidrIntent = (v: string): boolean => CIDR_INTENT.test(v.trim());

// The store's two classified halves back into the ONE list (domains first, then CIDRs — what a re-save splits back out
// unchanged as long as nobody edited an entry).
const rowsFrom = (block: InternetFilterBlock): FilterRow[] => [...block.domains, ...block.cidrs].map((value) => ({ uid: nextUid(), value }));

// …and the draft back into the wire block, remembering which uid produced which array index — the check's
// filterErrors ({field, index}) map back through these, so the row keeps its own message.
function classify(mode: InternetFilterMode, rows: FilterRow[]): { block: InternetFilterBlock; domainsBy: string[]; cidrsBy: string[] } {
  const domains: string[] = [];
  const cidrs: string[] = [];
  const domainsBy: string[] = [];
  const cidrsBy: string[] = [];
  for (const r of rows) {
    const v = r.value.trim();
    if (v === "") continue;
    if (isCidrIntent(v)) {
      cidrs.push(v);
      cidrsBy.push(r.uid);
    } else {
      domains.push(v);
      domainsBy.push(r.uid);
    }
  }
  return { block: { mode, domains, cidrs }, domainsBy, cidrsBy };
}

// The select's plain-language hints (spec Approach 7): what each methodology does to internet destinations.
const MODE_HELP: Record<InternetFilterMode, string> = {
  off: "Off — the filter judges nothing; every internet destination stays reachable as before.",
  all: "All — refuse every internet destination. The physical LAN, mesh peers and advertised LANs stay reachable.",
  whitelist: "WhiteList — allow only the destinations the list covers; every other internet destination is refused.",
  blacklist: "BlackList — refuse the destinations the list covers; every other internet destination passes.",
};

// POST /api/routing/check carries the draft block (the exit-rules dry run's body, plus the filter): the server answers
// filterErrors [{field: "mode"|"domains"|"cidrs", index, message}] with the save path's exact per-entry wording.
interface FilterCheckResponse {
  filterErrors?: { field?: string; index?: number; message?: string }[];
}

export default function InternetFilterCard() {
  const { api } = useClient();
  const putRouting = useRoutingPut();
  const s = useStore(
    (x) => ({
      filter: x.internetFilter,
      routingRev: x.routingRev,
      state: x.st.state,
      exitNode: x.st.exitNode,
      platform: x.st.platform,
      domainsInertReason: x.stats?.dns?.filterInertReason ?? null,
      refused: x.stats?.cumulative?.drops?.refusedFilter ?? 0,
    }),
    shallowEqual,
  );

  // Card-local draft (the DnsCard pattern): re-sync only when the store was re-fetched from the server.
  const [mode, setMode] = useState<InternetFilterMode>(s.filter.mode);
  const [rows, setRows] = useState<FilterRow[]>(() => rowsFrom(s.filter));
  const [entry, setEntry] = useState(""); // the add-row draft
  useEffect(() => {
    setMode(s.filter.mode);
    setRows(rowsFrom(s.filter));
    setEntry("");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [s.routingRev]);

  const { block, domainsBy, cidrsBy } = useMemo(() => classify(mode, rows), [mode, rows]);
  const savedJson = JSON.stringify(s.filter);
  const dirty = JSON.stringify(block) !== savedJson;

  // The unsaved-changes guard, see the file header: this card's own beforeunload while its draft differs.
  useEffect(() => {
    if (!dirty) return;
    const onb = (e: BeforeUnloadEvent) => {
      e.preventDefault();
      e.returnValue = "";
    };
    window.addEventListener("beforeunload", onb);
    return () => window.removeEventListener("beforeunload", onb);
  }, [dirty]);

  // The debounced dry run over the draft block (the useRoutingCheck idiom): a sequence counter drops stale answers and
  // errors key on the row uid, so a delete mid-flight never shifts a message onto its neighbour.
  const [errors, setErrors] = useState<Record<string, string>>({});
  const seq = useRef(0);
  useEffect(() => {
    if (rows.length === 0) {
      setErrors((prev) => (Object.keys(prev).length ? {} : prev));
      return;
    }
    const my = ++seq.current;
    const timer = setTimeout(() => {
      void api<FilterCheckResponse>("/api/routing/check", { method: "POST", body: JSON.stringify({ rules: [], internetFilter: block }) })
        .then((res) => {
          if (my !== seq.current) return; // a newer edit already has its own request on the way
          const next: Record<string, string> = {};
          for (const e of res?.filterErrors || []) {
            const uid = e.field === "domains" ? domainsBy[e.index ?? -1] : e.field === "cidrs" ? cidrsBy[e.index ?? -1] : undefined;
            if (uid && e.message) next[uid] = e.message;
          }
          setErrors((prev) => (JSON.stringify(prev) === JSON.stringify(next) ? prev : next));
        })
        .catch(() => {}); // advisory: offline / 401 / a host without the endpoint just shows no inline errors
    }, CHECK_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [api, block, domainsBy, cidrsBy, rows.length]);

  // The "not applied" reasons (the routingInertHint pattern — controls lock, entries stay kept, not applied): an
  // exit-node session never judges with this filter, and with no full-tunnel session there is nothing to judge.
  const inertReason = s.exitNode === true
    ? "this device is running as an exit node — the internet filter judges a full-tunnel session, never an exit-node session; entries are kept, not applied"
    : s.state !== "connected"
      ? "the internet filter arms with a full-tunnel session — connect to enforce it; entries are kept, not applied"
      : null;
  const inert = inertReason !== null;

  // The platform-driven domain lock (generic since #160 — Android observes DNS too and no longer locks): platform.filterDomains === false locks the domain
  // rows and any save that would carry domain entries — the exact refusal the PUT repeats ("domain filtering is not
  // available on <OS> — <reason>"); the IP/CIDR side stays fully usable.
  const domainsLocked = s.platform?.filterDomains === false;
  const domainsLockReason = `domain filtering is not available on ${s.platform?.name || "this device"} — ${(s.platform?.filterDomainsReason || "").trim()}`;

  const badCount = Object.keys(errors).length;
  const carryDomains = block.domains.length > 0;
  const saveBlocked = badCount > 0 || (domainsLocked && carryDomains);
  const saveTitle = badCount > 0 ? "fix the marked entries first" : domainsLocked && carryDomains ? "remove the domain entries — this device cannot store them" : dirty ? "unsaved changes" : "nothing to save";

  const reset = () => {
    setMode(s.filter.mode);
    setRows(rowsFrom(s.filter));
    setEntry("");
  };

  const save = async () => {
    // one PUT of the WHOLE block — the server replaces the filter with it (mode "off" clears it); a failure toasts the
    // server's verbatim reason and the draft stays as typed
    await putRouting({ internetFilter: block }, "internet filter saved — applies to the live session");
  };

  const candidate = entry.trim();
  const dup = candidate !== "" && rows.some((r) => r.value.trim() === candidate);
  const canAdd = !inert && candidate !== "" && !dup;
  const add = () => {
    if (!canAdd) return;
    setRows([...rows, { uid: nextUid(), value: candidate }]);
    setEntry("");
  };

  return (
    <Panel
      id="internet-filter"
      title="Internet filter" // no ApplyBadge: the whole-app apply-badge inventory is pinned by apply-semantics.test.tsx — the save button's dirty state carries the semantics here
      subtitle="While connected, internet destinations are allowed or refused by the methodology below — the physical LAN, mesh peers and advertised LANs always stay reachable."
      actions={
        <>
          <Badge id="filter-refused" mono title="internet destinations the filter actively refused (TCP RST / ICMP admin-prohibited) since the counters began">
            refused {s.refused.toLocaleString()}
          </Badge>
          {dirty && (
            <Button id="discard-internet-filter" variant="ghost" onClick={reset}>
              discard
            </Button>
          )}
          <Button id="save-internet-filter" variant="primary" className={dirty && !saveBlocked ? "dirty" : undefined} title={saveTitle} disabled={!dirty || saveBlocked || inert} onClick={() => void save()}>
            save
          </Button>
        </>
      }
    >
      {inertReason && (
        <InlineNotice tone="info" id="filter-inactive" title="not applied right now">
          {inertReason}
        </InlineNotice>
      )}
      <SettingRow label="Mode" help="Which internet destinations the filter lets through" description={MODE_HELP[mode]}>
        <Select id="filter-mode" aria-label="internet filter mode" value={mode} disabled={inert} onChange={(e) => setMode(e.target.value as InternetFilterMode)}>
          <option value="off">Off — no internet filtering</option>
          <option value="all">All — refuse every internet destination</option>
          <option value="whitelist">WhiteList — allow only the listed destinations</option>
          <option value="blacklist">BlackList — refuse only the listed destinations</option>
        </Select>
      </SettingRow>

      {s.domainsInertReason && (
        <p id="filter-domains-inert" className="warn-text">
          domain rules inert — {s.domainsInertReason}; IP/CIDR entries still judge every packet
        </p>
      )}
      {domainsLocked && (
        <InlineNotice tone="warn" id="filter-domains-locked" title="domain entries are locked">
          {domainsLockReason}
        </InlineNotice>
      )}

      <Panel inset title="Entries" subtitle="one list — a.b.c.d/prefix lands as a CIDR, anything else as a domain regex" actions={<Badge>{rows.length}</Badge>}>
        <OrderedListEditor
          items={rows}
          ariaLabel="internet filter entries"
          getKey={(r) => r.uid}
          onRemove={inert ? undefined : (i) => setRows(rows.filter((_, k) => k !== i))}
          renderItem={(r) => (
            <>
              <Input
                className={"mono" + (errors[r.uid] ? " input-error" : "")}
                aria-label="filter entry"
                spellCheck="false"
                value={r.value}
                disabled={inert || (domainsLocked && !isCidrIntent(r.value))}
                title={errors[r.uid] ?? undefined}
                aria-invalid={errors[r.uid] ? true : undefined}
                onChange={(e) => setRows(rows.map((x) => (x.uid === r.uid ? { ...x, value: e.target.value } : x)))}
              />
              <Badge>{isCidrIntent(r.value) ? "CIDR" : "domain"}</Badge>
              {errors[r.uid] && <span className="er-error">{errors[r.uid]}</span>}
            </>
          )}
          empty={<span className="dim">no entries — add a domain regex or a CIDR</span>}
        />
        <GridToolbar>
          <Input
            id="filter-entry"
            className="mono gt-fill"
            aria-label="new filter entry"
            placeholder="example\\.com — or 203.0.113.0/24 (a.b.c.d/p counts as a CIDR)"
            spellCheck="false"
            disabled={inert}
            value={entry}
            onChange={(e) => setEntry(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter") {
                e.preventDefault();
                add();
              }
            }}
          />
          <Button id="filter-entry-add" disabled={!canAdd} onClick={add}>
            add
          </Button>
        </GridToolbar>
        {mode === "all" && rows.length > 0 && (
          <p id="filter-all-note" className="dim">
            mode All refuses every internet destination — the list is kept, it simply decides nothing right now.
          </p>
        )}
      </Panel>

      <Disclosure title="How it works" meta="machine-local · reaches the live session">
        Stored in <code>~/.config/idnet/routing.json</code>; a save reaches the live session without reconnect. Only
        internet-bound traffic is judged — mesh peers, the physical LAN and advertised LANs always stay reachable, and
        app assignments keep routing per their rules. Refused flows are answered actively (TCP RST / ICMP
        admin-prohibited), never silently dropped — the head counter counts those refusals. Domain entries need the DNS
        observation the Domain rules use: while it does not run, they are inert and this card quotes the reason. The
        session&apos;s DNS forwarders are exempted from the filter, so a whitelist cannot break its own name resolution.
        The CLI&apos;s <code>internet-filter</code> command edits the same block.
      </Disclosure>
    </Panel>
  );
}
