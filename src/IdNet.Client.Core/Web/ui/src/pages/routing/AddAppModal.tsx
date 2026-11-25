// The "+ add app" picker of the App rules editor (plan traffic-rules-app-groups; pinned to a static section since plan
// static-exit-node-groups): the ONLY place the host's whole app inventory renders — the editor itself lists just the assigned apps.
// The modal opens FROM a section header, so there is no group picker: every pick joins that section's gateway, named in the title. A
// search box narrows the candidates (case-insensitive substring on label AND id); apps already in ANY section are left out, since an
// app lives in at most one section. Clicking an entry hands the id to the editor, which adds it to the DRAFT — nothing is saved here:
// the status line says "added — press Save". The modal stays open so several apps can be picked in a row; "close" (or Escape /
// a backdrop click, the shared Modal's behaviour) ends it. With `appPaths` (macOS: CLI tools have no bundle) an "add by path" row takes
// an absolute executable path (it must start with "/"; the server resolves symlinks and refuses a missing file at save) and adds it to
// the draft exactly like a pick — same note, and a path already assigned to some section is refused with that section's name.
// Plan #74 (misc UI): the list RENDERS at most ADD_APP_RENDER_CAP candidates — a full inventory is ~1500 apps and every keystroke
// re-rendered them all (the CAPTURE_RENDER_CAP idiom of the retired capture table, with its "…and N more" tail line). The cap is on RENDER only:
// the search query still filters the WHOLE inventory, so refining it surfaces candidates beyond the cap, and a pick adds as before.
import { useRef, useState } from "react";
import { Button, EmptyState, Field, GridToolbar, Input, Modal, ModalFooter } from "@idnet/ui";
import type { AppEntry } from "../../types";

const ADD_APP_RENDER_CAP = 200; // ~1500 <Button>s per keystroke on a full inventory — never build that many at once

// Case-insensitive substring match on the label or the id; a blank query keeps everything.
function matchesAppQuery(a: AppEntry, query: string): boolean {
  const q = query.trim().toLowerCase();
  return !q || a.label.toLowerCase().includes(q) || a.package.toLowerCase().includes(q);
}

export default function AddAppModal({
  inventory,
  taken,
  gatewayLabel,
  failed,
  appPaths = false,
  onAdd,
  onClose,
}: {
  inventory: AppEntry[] | null; // null while /api/apps is still in flight
  taken: readonly { app: string; section: string }[]; // every assigned app with its section's display name — an app lives in at most one
  gatewayLabel: string; // the pinned section's display words — the title and the notes quote it
  failed: boolean; // the enumeration failed — nothing to pick from
  appPaths?: boolean; // platform.appPaths: offer the "add by path" row
  onAdd: (id: string) => void;
  onClose: () => void;
}) {
  const [query, setQuery] = useState("");
  const [added, setAdded] = useState("");
  const [path, setPath] = useState("");
  const searchRef = useRef<HTMLInputElement>(null); // a picked entry leaves the list — focus returns to the search box, not <body>
  const owners = new Map(taken.map((t) => [t.app, t.section]));
  const candidates = (inventory ?? []).filter((a) => !owners.has(a.package) && matchesAppQuery(a, query));
  const shown = candidates.slice(0, ADD_APP_RENDER_CAP); // the cap is on RENDER, not on the filtering above — refining the query reaches past it
  const hiddenCount = candidates.length - shown.length;
  const pathId = path.trim();
  const pathOk = pathId.startsWith("/");

  const addPath = () => {
    if (!pathOk) return;
    const owner = owners.get(pathId); // an app is assigned at most once — like the picker leaving taken apps out
    if (owner) {
      setAdded(`${pathId} already routes via ${owner} — remove it there first`);
      return;
    }
    onAdd(pathId);
    setAdded(`${pathId} added to “${gatewayLabel}” — press Save to keep it`);
    setPath("");
  };

  let empty: string | null = null;
  if (failed) empty = "the app list could not be loaded";
  else if (inventory === null) empty = "loading apps…";
  else if (!candidates.length) empty = query.trim() ? "no app matches the search" : "every listed app already routes somewhere";

  return (
    <Modal title={`Add an app — ${gatewayLabel}`} onClose={onClose}>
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
                title={`add ${a.label} (${a.package}) to ${gatewayLabel}`}
                onClick={() => {
                  onAdd(a.package);
                  setAdded(`${a.label} added to “${gatewayLabel}” — press Save to keep it`);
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
          {/* plan #125 C1: the path input fills the toolbar's 1fr track (.gt-fill), the button keeps its own — no flex hack */}
          <GridToolbar>
            <Input
              id="add-app-path"
              className="mono gt-fill"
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
              disabled={!pathOk}
              title={pathOk ? `add ${pathId} to ${gatewayLabel}` : "an absolute path, starting with /"}
              onClick={addPath}
            >
              add
            </Button>
          </GridToolbar>
        </Field>
      )}
      <p id="add-app-added" className="dim hint" role="status">
        {added}
      </p>
      <p className="dim hint">A picked app joins the section as an unsaved change — pick more, close, then press Save on the Traffic rules bar.</p>
      <ModalFooter>
        <Button id="add-app-close" variant="ghost" onClick={onClose}>
          close
        </Button>
      </ModalFooter>
    </Modal>
  );
}
