// The Connection card's profile table with edit/delete (the active profile carries the ● marker) and the import hint.
// A row is itself a button: click / Enter / Space picks that profile through the select's own path (useSelectProfile);
// the row's edit/delete buttons (and keys pressed on them) never select it. With no profile at all (plan import-only-profiles #20: nothing
// is seeded) the table gives way to #profiles-empty — a "no profiles yet" line and an "import config" button opening the same
// ImportModal as the card head's #import-cfg.
import type { KeyboardEvent, MouseEvent } from "react";
import { useClient } from "../../client";
import { useConfirm } from "../../components/Confirm";
import Hint from "../../components/Hint";
import { PencilIcon, TrashIcon } from "../../components/icons";
import TableWrap from "../../components/TableWrap";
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
          <p className="dim">no profiles yet — import the config the server's web UI generates for this device.</p>
          <button id="profiles-empty-import" className="primary" onClick={onImport}>
            import config
          </button>
        </div>
      ) : (
        <TableWrap>
          {/* rt + explicit roles + data-labels: the compact card layout (responsive.css) — display:block drops native table semantics */}
          <table id="profiles" className="rt" role="table">
            <thead role="rowgroup">
              <tr role="row">
                <th role="columnheader">name</th>
                <th role="columnheader">server</th>
                <th role="columnheader">flags</th>
                <th role="columnheader">identity</th>
                <th role="columnheader"></th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {s.profiles.map((prof) => (
                <tr
                  key={prof.id}
                  className={"prof-row" + (prof.id === s.activeId ? " active-prof" : "")}
                  role="button" // stays a button (it picks the profile) rather than the card-table "row" role
                  tabIndex={0}
                  aria-pressed={prof.id === s.activeId}
                  title="use this profile"
                  onClick={(e) => onRowClick(e, prof.id)}
                  onKeyDown={(e) => onRowKey(e, prof.id)}
                >
                  <td role="cell" data-label="name" className="name">{prof.name}</td>
                  <td role="cell" data-label="server" className="mono">
                    {prof.host}:{prof.tcpPort}
                  </td>
                  <td role="cell" data-label="flags">{prof.network ? <span className="badge">{prof.network}</span> : null}</td>
                  <td role="cell" data-label="identity">{prof.serverPubHex ? <span className="badge key">server key</span> : <span className="badge">no server key — re-import</span>}</td>
                  <td role="cell" data-label="" className="row-actions">
                    {/* row icons (plan dashboard-redesign item 8): edit/delete became glyphs — title + aria-label keep the old words as the accessible name */}
                    <button aria-label="edit" title="edit this profile" onClick={() => onEdit(prof)}>
                      <PencilIcon />
                      <span className="btn-label">edit</span>
                    </button>{" "}
                    <button className="danger" aria-label="delete" title="delete this profile" onClick={() => void onDeleteProfile(prof)}>
                      <TrashIcon />
                      <span className="btn-label">delete</span>
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </TableWrap>
      )}
      <Hint>
        "import config" takes the one-time JSON the server's web UI generates (Add device) — it carries the device key +
        the server's public key, so nothing else to distribute.
      </Hint>
    </>
  );
}
