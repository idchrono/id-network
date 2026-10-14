// The ONE path that picks a profile — the Connection card's select and a profile-table row (click / Enter / Space) both
// call it: set the active id, then persist the selection so a reopened window restores it.
import { useCallback } from "react";
import { useClient } from "../client";

export function useSelectProfile(): (id: string) => void {
  const { d, pushSelection } = useClient();
  return useCallback(
    (id: string) => {
      d({ type: "active-id", id });
      pushSelection(id);
    },
    [d, pushSelection],
  );
}
