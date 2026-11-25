// The one routing table (plan one-routing-table #283) stays EDITABLE everywhere — the engine applies it in full only on a host
// with per-destination routing; on one without (Android: platform.localExit === false) domain and ip rows are kept but not
// applied (its app rows still steer the apps-only tunnel). Returns the dim page-level hint, or null = fully applied.
export function routingInertHint(platform?: { name?: string | null; localExit?: boolean; localExitReason?: string | null } | null): string | null {
  if (platform?.localExit === false) {
    const why = platform.localExitReason?.trim();
    return `domain and ip rows are not applied on ${platform.name || "this device"}${why ? ` — ${why}` : ""}; they are kept for the next capable session, app rows still steer the tunnel`;
  }
  return null;
}
