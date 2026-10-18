// The Connection card's profile table with edit/delete (the active profile carries the ● marker) and the import hint.
// A row is itself a button: click / Enter / Space picks that profile through the select's own path (useSelectProfile);
// the row's edit/delete buttons (and keys pressed on them) never select it.
import type { KeyboardEvent, MouseEvent } from "react";
import { useClient } from "../../client";
import { useConfirm } from "../../components/Confirm";
import Hint from "../../components/Hint";
import { PencilIcon, TrashIcon } from "../../components/icons";
import TableWrap from "../../components/TableWrap";
import { useSelectProfile } from "../../hooks/useSelectProfile";
import { shallowEqual, useStore } from "../../store";
import type { Profile } from "../../types";

export default function ProfilesTable({ onEdit }: { onEdit: (profile: Profile) => void }) {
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
      <TableWrap>
        <table id="profiles">
          <thead>
            <tr>
              <th>name</th>
              <th>server</th>
              <th>flags</th>
              <th>identity</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {s.profiles.map((prof) => (
              <tr
                key={prof.id}
                className={"prof-row" + (prof.id === s.activeId ? " active-prof" : "")}
                role="button"
                tabIndex={0}
                aria-pressed={prof.id === s.activeId}
                title="use this profile"
                onClick={(e) => onRowClick(e, prof.id)}
                onKeyDown={(e) => onRowKey(e, prof.id)}
              >
                <td className="name">{prof.name}</td>
                <td className="mono">
                  {prof.host}:{prof.tcpPort}
                </td>
                <td>{prof.network ? <span className="badge">{prof.network}</span> : null}</td>
                <td>{prof.nodeKeyHex ? <span className="badge key">device key</span> : <span className="badge">no key</span>}</td>
                <td className="row-actions">
                  {/* row icons (plan dashboard-redesign item 8): edit/delete became glyphs — title + aria-label keep the old words as the accessible name */}
                  <button aria-label="edit" title="edit this profile" onClick={() => onEdit(prof)}>
                    <PencilIcon />
                  </button>{" "}
                  <button className="danger" aria-label="delete" title="delete this profile" onClick={() => void onDeleteProfile(prof)}>
                    <TrashIcon />
                  </button>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </TableWrap>
      <Hint>
        "import config" takes the one-time JSON the server's web UI generates (Add device) — it carries the device key +
        network PSK, so nothing else to distribute.
      </Hint>
    </>
  );
}
