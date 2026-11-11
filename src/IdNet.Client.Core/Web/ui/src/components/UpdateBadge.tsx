// The "update available" badge (plan 71-silent-state-traps task 05): while the store's updateAvailable slice
// stands (the UpdatesCard dispatches every fetched GET /api/update offer into it), the nav item carries a "new" chip in BOTH
// NavBar forms — the kit renders NavBarItem.badge on the strip and the ☰ sheet alike. Since plan #124 collapsed the tabs it
// rides the Connection item, where the UpdatesCard lives. Its own subscriber, like UnsavedDot,
// so the shell never re-renders on the 10 s poll; the slice is a boolean and the reducer returns the same state when the
// answer doesn't move, so even the badge only wakes when an offer appears or clears.
import { Badge } from "@idnet/ui";
import { useStore } from "../store";

export default function UpdateBadge() {
  const available = useStore((s) => s.updateAvailable);

  return available ? <Badge tone="accent" title="update available — apply it on the Connection page">new</Badge> : null;
}
