// The Routing page's rule/group/observation/capture controls act in every non-exit-node session (full tunnel is the only shape) —
// they are inert only on a host without per-destination routing (Android: platform.localExit === false), which explains itself with
// its own reason. Returns the dim hint, or null = active.
export function routingInertHint(platform?: { name?: string | null; localExit?: boolean; localExitReason?: string | null } | null): string | null {
  if (platform?.localExit === false) {
    const why = platform.localExitReason?.trim();
    return `domain rules are not available on ${platform.name || "this device"}${why ? ` — ${why}` : ""}; rules are kept, not applied`;
  }
  return null;
}
