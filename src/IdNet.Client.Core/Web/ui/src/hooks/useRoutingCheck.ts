// The exit-rules editor's dry run (POST /api/routing/check): ~300 ms after the working set or the test domain last
// changed, the server validates every pattern with the exact .NET options the save path uses and, with a domain, says
// which rule wins it. Advisory only — save stays enabled (the server still rejects bad patterns on PUT). Errors are keyed
// by the rule's client uid (not its index), so a row deleted while a request is in flight never shifts a message onto
// its neighbour; a sequence counter drops stale responses; network and 401 failures stay silent (no toast). Plan traffic-rules-switches:
// the body carries the draft's switched-off groups (their rules never match) and, while the draft's Domain rules switch is off,
// domainRulesEnabled:false — the server then answers rulesOff and the verdict keeps it so the field can say "not applied".
import { useEffect, useRef, useState } from "react";
import { useClient } from "../client";
import type { ExitGroup, ExitRule, WireExitRule } from "../types";
import { groupRefResolves, routingCheckBody, wireExitNodes, type RoutingCheckMatch, type RoutingCheckResponse } from "../utils";

export const CHECK_DEBOUNCE_MS = 300;

export interface RoutingCheckView {
  errors: Record<string, string>; // rule uid → the server's message
  test: { match: RoutingCheckMatch; rules: WireExitRule[]; def: string; rulesOff: boolean } | null; // the domain verdict + the snapshot it was computed for
}

const EMPTY: RoutingCheckView = { errors: {}, test: null };

const sameErrors = (a: Record<string, string>, b: Record<string, string>) => {
  const ka = Object.keys(a);
  return ka.length === Object.keys(b).length && ka.every((k) => a[k] === b[k]);
};

export function useRoutingCheck(exitRules: ExitRule[], exitGroups: ExitGroup[], def: string, domain: string, domainRulesEnabled = true): RoutingCheckView {
  const { api } = useClient();
  const seq = useRef(0);
  const [view, setView] = useState<RoutingCheckView>(EMPTY);
  const viewRef = useRef(view); // the last committed view — an unchanged verdict must not cost the editor a render

  useEffect(() => {
    const my = ++seq.current;
    const timer = setTimeout(() => {
      const body = routingCheckBody({ exitRules, exitGroups, exitDefault: def, domainRulesEnabled }, domain);
      // the index → uid map of exactly what is sent — legacy ungrouped rows are dropped from that list (wireExitNodes), so mapping over ALL working-set uids would shift a message onto its neighbour on mixed files
      const uids = exitRules.filter((r) => groupRefResolves(r.group, exitGroups)).map((r) => r.uid);
      void api<RoutingCheckResponse>("/api/routing/check", { method: "POST", body: JSON.stringify(body) })
        .then((res) => {
          if (my !== seq.current) return; // a newer edit already has its own request on the way
          const errors: Record<string, string> = {};
          for (const e of res?.errors || []) if (uids[e.index] !== undefined) errors[uids[e.index]] = e.message;
          const prev = viewRef.current;
          const test = body.domain && res?.match ? { match: res.match, rules: wireExitNodes(exitRules, exitGroups).rules, def, rulesOff: res.rulesOff === true } : null;
          if (sameErrors(prev.errors, errors) && prev.test === null && test === null) return;
          const next = { errors: sameErrors(prev.errors, errors) ? prev.errors : errors, test };
          viewRef.current = next;
          setView(next);
        })
        .catch(() => {}); // advisory: offline / 401 / a server without the endpoint just shows no inline errors
    }, CHECK_DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [api, exitRules, exitGroups, def, domain, domainRulesEnabled]);

  return view;
}
