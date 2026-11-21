// The routing table's dry run (POST /api/routing/check, plan one-routing-table #283): ~300 ms after the working set
// or the test query last changed, the server validates every row with the store's own laws and, with a query
// (domain and/or ip, plus the app an editor may name), says which row wins it. Advisory only — save stays enabled
// (the server still rejects a bad table on PUT). Errors are keyed by the row's client uid (not its index), so a row
// deleted while a request is in flight never shifts a message onto its neighbour; a sequence counter drops stale
// responses; network and 401 failures stay silent (no toast).
import { useEffect, useRef, useState } from "react";
import { useClient } from "../client";
import type { RoutingCheckMatch, Rule } from "../types";
import { routingCheckBody } from "../utils";

export const CHECK_DEBOUNCE_MS = 300;

export interface RoutingCheckView {
  errors: Record<string, string>; // rule uid → the server's message
  test: { match: RoutingCheckMatch; def: string } | null; // the query verdict + the Default snapshot it was computed for; null while no query is typed
}

const EMPTY: RoutingCheckView = { errors: {}, test: null };

const sameErrors = (a: Record<string, string>, b: Record<string, string>) => {
  const ka = Object.keys(a);
  return ka.length === Object.keys(b).length && ka.every((k) => a[k] === b[k]);
};

export function useRoutingCheck(rules: Rule[], def: string, domain: string, ip: string): RoutingCheckView {
  const { api } = useClient();
  const seq = useRef(0);
  const [view, setView] = useState<RoutingCheckView>(EMPTY);
  const viewRef = useRef(view); // the last committed view — an unchanged verdict must not cost the editor a render

  useEffect(() => {
    const my = ++seq.current;
    const timer = setTimeout(() => {
      const asked = domain.trim() !== "" || ip.trim() !== "";
      const body = routingCheckBody({ rules, exitDefault: def }, { domain, ip });
      // the index → uid map of exactly what is sent — wireRules keeps every row, so the map is the working set itself in order
      const uids = rules.map((r) => r.uid);
      void api<import("../types").RoutingCheckRes>("/api/routing/check", { method: "POST", body: JSON.stringify(body) })
        .then((res) => {
          if (my !== seq.current) return; // a newer edit already has its own request on the way
          const errors: Record<string, string> = {};
          for (const e of res?.errors || []) if (uids[e.index] !== undefined) errors[uids[e.index]] = e.message;
          const prev = viewRef.current;
          const test = asked && res?.match ? { match: res.match, def } : null;
          if (sameErrors(prev.errors, errors) && prev.test === null && test === null) return;
          const next = { errors: sameErrors(prev.errors, errors) ? prev.errors : errors, test };
          viewRef.current = next;
          setView(next);
        })
        .catch(() => {}); // advisory: offline / 401 / a server without the endpoint just shows no inline errors
    }, CHECK_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [api, rules, def, domain, ip]);

  return view;
}
