// The "+ add app" picker of the Traffic rules sub-tab's app groups (plan traffic-rules-app-groups; born as the Apps sub-tab's picker in
// plan full-tunnel-app-domain-rules): the ONLY place the host's whole app inventory renders — the editor itself lists just the grouped
// apps. A group select on top (defaulting to the last group used, else the first — the only one when there is one) picks where an app
// goes; a search box narrows the candidates (case-insensitive substring on label AND id); apps already in ANY group are left out, since
// an app lives in at most one group. Clicking an entry hands (group, id) to the editor, which adds it to the DRAFT — nothing is saved
// here: the status line says "added — press Save". The modal stays open so several apps can be picked in a row; "close" (or Escape /
// a backdrop click, the shared Modal's behaviour) ends it. With `appPaths` (macOS: CLI tools have no bundle) an "add by path" row takes
// an absolute executable path (it must start with "/"; the server resolves symlinks and refuses a missing file at save) and adds it to
// the draft exactly like a pick — same note, and a path already in ANY group is refused with the group's name.
// Plan #74 (misc UI): the list RENDERS at most ADD_APP_RENDER_CAP candidates — a full inventory is ~1500 apps and every keystroke
// re-rendered them all (the CaptureTable CAPTURE_RENDER_CAP idiom, with its "…and N more" tail line). The cap is on RENDER only:
// the search query still filters the WHOLE inventory, so refining it surfaces candidates beyond the cap, and a pick adds as before.
import { useRef, useState } from "react";
import { Button, EmptyState, Field, Input, Modal, Select } from "@idnet/ui";
import type { AppEntry, AppGroupDraft } from "../../types";

const ADD_APP_RENDER_CAP = 200; // ~1500 <Button>s per keystroke on a full inventory — never build that many at once

// Case-insensitive substring match on the label or the id; a blank query keeps everything.
function matchesAppQuery(a: AppEntry, query: string): boolean {
  const q = query.trim().toLowerCase();
  return !q || a.label.toLowerCase().includes(q) || a.package.toLowerCase().includes(q);
}

export default function AddAppModal({
  inventory,
  groups,
  defaultGroupUid,
  failed,
  appPaths = false,
  onAdd,
  onClose,
}: {
  inventory: AppEntry[] | null; // null while /api/apps is still in flight
  groups: readonly AppGroupDraft[]; // the working set — the targets, and (all their members) the apps left out
  defaultGroupUid: string; // the editor's pick: the last group used, else the first
  failed: boolean; // the enumeration failed — nothing to pick from
  appPaths?: boolean; // platform.appPaths: offer the "add by path" row
  onAdd: (groupUid: string, id: string) => void;
  onClose: () => void;
}) {
  const [groupUid, setGroupUid] = useState(defaultGroupUid);
  const [query, setQuery] = useState("");
  const [added, setAdded] = useState("");
  const [path, setPath] = useState("");
  const searchRef = useRef<HTMLInputElement>(null); // a picked entry leaves the list — focus returns to the search box, not <body>
  const target = groups.find((g) => g.uid === groupUid) ?? groups[0];
  const taken = new Set(groups.flatMap((g) => g.apps));
  const candidates = (inventory ?? []).filter((a) => !taken.has(a.package) && matchesAppQuery(a, query));
  const shown = candidates.slice(0, ADD_APP_RENDER_CAP); // the cap is on RENDER, not on the filtering above — refining the query reaches past it
  const hiddenCount = candidates.length - shown.length;
  const pathId = path.trim();
  const pathOk = pathId.startsWith("/");

  const addPath = () => {
    if (!target || !pathOk) return;
    const owner = groups.find((g) => g.apps.includes(pathId)); // an app lives in at most one group — like the picker leaving taken apps out
    if (owner) {
      setAdded(`${pathId} is already in “${owner.name}”`);
      return;
    }
    onAdd(target.uid, pathId);
    setAdded(`${pathId} added to “${target.name}” — press Save to keep it`);
    setPath("");
  };

  let empty: string | null = null;
  if (failed) empty = "the app list could not be loaded";
  else if (inventory === null) empty = "loading apps…";
  else if (!candidates.length) empty = query.trim() ? "no app matches the search" : "every listed app is already in a group";

  return (
    <Modal title="Add an app to an app group" onClose={onClose}>
      <Field label="app group" htmlFor="add-app-group">
        <Select id="add-app-group" value={target?.uid ?? ""} onChange={(e) => setGroupUid(e.target.value)}>
          {groups.map((g) => (
            <option key={g.uid} value={g.uid}>
              {g.name}
            </option>
          ))}
        </Select>
      </Field>
      <Field label="search" htmlFor="add-app-search">
        <Input id="add-app-search" ref={searchRef} data-autofocus placeholder="name or id" spellCheck="false" value={query} onChange={(e) => setQuery(e.target.value)} />
      </Field>
      {empty ? (
        <EmptyState id="add-app-empty" className="mono">
          {empty}
        </EmptyState>
      ) : (
        <ul id="add-app-candidates" className="apps-list app-picker" aria-label="apps you can add">
          {shown.map((a) => (
            <li key={a.package}>
              <Button
                id={"add-app-pick-" + a.package}
                variant="ghost"
                className="app-pick"
                title={`add ${a.label} (${a.package}) to ${target?.name ?? "the group"}`}
                disabled={!target}
                onClick={() => {
                  if (!target) return;
                  onAdd(target.uid, a.package);
                  setAdded(`${a.label} added to “${target.name}” — press Save to keep it`);
                  searchRef.current?.focus();
                }}
              >
                {a.label} <span className="dim mono">{a.package}</span>
              </Button>
            </li>
          ))}
          {hiddenCount > 0 && (
            <li id="add-app-more" className="dim">
              …and {hiddenCount} more — refine the search
            </li>
          )}
        </ul>
      )}
      {appPaths && (
        <Field
          label={
            <>
              or a program by path <span className="dim">(command-line tools have no app bundle)</span>
            </>
          }
          htmlFor="add-app-path"
        >
          <div className="add-app-path-row">
            <Input
              id="add-app-path"
              className="mono"
              placeholder="/usr/local/bin/tool"
              spellCheck="false"
              autoCapitalize="off"
              value={path}
              onChange={(e) => setPath(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === "Enter") addPath();
              }}
            />
            <Button
              id="add-app-path-add"
              variant="ghost"
              disabled={!target || !pathOk}
              title={pathOk ? `add ${pathId} to ${target?.name ?? "the group"}` : "an absolute path, starting with /"}
              onClick={addPath}
            >
              add
            </Button>
          </div>
        </Field>
      )}
      <p id="add-app-added" className="dim hint" role="status">
        {added}
      </p>
      <p className="dim hint">A picked app joins the group as an unsaved change — pick more, close, then press Save on the Traffic rules bar.</p>
      <div className="btns">
        <Button id="add-app-close" variant="ghost" onClick={onClose}>
          close
        </Button>
      </div>
    </Modal>
  );
}
