// When a setting takes effect, shown next to it as a small .badge: "live" (applied the moment it changes), "next connect"
// (a live session keeps what it connected with — the reconnect banner offers the reconnect), "on save · live" (a
// working set that applies live once saved), "next re-registration" (announced to the mesh at the next Register).
export type ApplyKind = "live" | "next-connect" | "on-save" | "re-register";

const LABEL: Record<ApplyKind, string> = {
  live: "live",
  "next-connect": "next connect",
  "on-save": "on save · live",
  "re-register": "next re-registration",
};

const TITLE: Record<ApplyKind, string> = {
  live: "applies immediately, to the live session too",
  "next-connect": "a live session keeps its current value — applies at the next connect",
  "on-save": "nothing applies until you save — then it applies to the live session without reconnect",
  "re-register": "announced to the mesh at the next (re)registration",
};

export default function ApplyBadge({ kind }: { kind: ApplyKind }) {
  return (
    <span className={"badge apply-badge apply-" + kind} data-apply={kind} title={TITLE[kind]}>
      {LABEL[kind]}
    </span>
  );
}
