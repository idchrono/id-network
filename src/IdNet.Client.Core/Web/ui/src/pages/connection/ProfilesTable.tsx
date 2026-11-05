// The Connection card's profile table with edit/delete (the active profile carries the ● marker) and the import hint.
// A row is itself a button: click / Enter / Space picks that profile through the select's own path (useSelectProfile);
// the row's edit/delete buttons (and keys pressed on them) never select it. With no profile at all (plan import-only-profiles #20: nothing
// is seeded) the table gives way to #profiles-empty — the card's single first-run onboarding block (plan state-to-action #72): a "no
// profiles yet" line naming where the one-time JSON comes from (the server's web UI, Add device) plus the one "import config" CTA opening
// the same ImportModal; the card head's #import-cfg and the .conn-settings lines wait for the first profile.
import type { KeyboardEvent, MouseEvent } from "react";
import { useClient } from "../../client";
import { Badge, Button, EmptyState, Hint, IconButton, PencilIcon, Table, TableWrap, Td, TrashIcon, Tr, useConfirm } from "@idnet/ui";
import { useSelectProfile } from "../../hooks/useSelectProfile";
import { shallowEqual, useStore } from "../../store";
import type { Profile } from "../../types";

export default function ProfilesTable({ onEdit, onImport }: { onEdit: (profile: Profile) => void; onImport: () => void }) {
  const { api, toast, refreshProfiles } = useClient();
  const ask = useConfirm();
  const s = useStore((x) => ({ profiles: x.profiles, activeId: x.activeId }), shallowEqual);
  const selectProfile = useSelectProfile();

  const pick = (id: string) => {
    if (id !== s.activeId) selectProfile(id); // the select fires only on a change — re-picking the active row is a no-op too
  };
  const onRowClick = (e: MouseEvent<HTMLTableRowElement>, id: string) => {
    if ((e.target as HTMLElement).closest("button")) return; // edit / delete
    pick(id);
  };
  const onRowKey = (e: KeyboardEvent<HTMLTableRowElement>, id: string) => {
    if (e.target !== e.currentTarget || (e.key !== "Enter" && e.key !== " ")) return; // keys on a row button are that button's
    e.preventDefault(); // Space must not scroll the page
    pick(id);
  };

  const onDeleteProfile = async (prof: Profile) => {
    if (!(await ask({ title: "Delete profile", message: `delete profile “${prof.name}”?`, confirmLabel: "delete", danger: true }))) return;
    try {
      await api("/api/profiles/" + prof.id, { method: "DELETE" });
      toast("profile deleted");
      await refreshProfiles();
    } catch (e) {
      toast((e as Error).message, true);
    }
  };

  return (
    <>
      {s.profiles.length === 0 ? (
        <div id="profiles-empty" className="profiles-empty">
          <EmptyState>
            no profiles yet — import the one-time JSON the server's web UI generates for this device (Add device). It carries the device key +
            the server's public key, so nothing else to distribute.
          </EmptyState>
          <Button id="profiles-empty-import" variant="primary" onClick={onImport}>
            import config
          </Button>
        </div>
      ) : (
        <TableWrap>
          <Table id="profiles" columns={["name", "server", "flags", "identity", ""]}>
            {s.profiles.map((prof) => (
              <Tr
                key={prof.id}
                className={"prof-row" + (prof.id === s.activeId ? " active-prof" : "")}
                role="button" // stays a button (it picks the profile) rather than the card-table "row" role (kit Tr's overridable role)
                tabIndex={0}
                aria-pressed={prof.id === s.activeId}
                title="use this profile"
                onClick={(e) => onRowClick(e, prof.id)}
                onKeyDown={(e) => onRowKey(e, prof.id)}
              >
                <Td label="name" className="name">{prof.name}</Td>
                <Td label="server" className="mono">
                  {prof.host}:{prof.tcpPort}
                </Td>
                <Td label="flags">{prof.network ? <Badge>{prof.network}</Badge> : null}</Td>
                <Td label="identity">{prof.serverPubHex ? <Badge tone="accent">server key</Badge> : <Badge>no server key — re-import</Badge>}</Td>
                <Td className="row-actions">
                  {/* row icons (plan dashboard-redesign item 8): edit/delete became glyphs — title + aria-label keep the old words as the accessible name */}
                  <IconButton label="edit" title="edit this profile" onClick={() => onEdit(prof)}>
                    <PencilIcon />
                    <span className="btn-label">edit</span>
                  </IconButton>{" "}
                  <IconButton className="danger" label="delete" title="delete this profile" onClick={() => void onDeleteProfile(prof)}>
                    <TrashIcon />
                    <span className="btn-label">delete</span>
                  </IconButton>
                </Td>
              </Tr>
            ))}
          </Table>
        </TableWrap>
      )}
      {/* the same where-it-comes-from words live inside the onboarding block above, so the collapsible hint only joins once the
          table does — repeating it there would just say the first-run sentence twice (plan state-to-action #72) */}
      {s.profiles.length > 0 && (
        <Hint>
          "import config" takes the one-time JSON the server's web UI generates (Add device) — it carries the device key +
          the server's public key, so nothing else to distribute.
        </Hint>
      )}
    </>
  );
}
