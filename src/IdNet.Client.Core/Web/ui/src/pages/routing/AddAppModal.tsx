// The "+ add app" picker of the Routing page's Apps sub-tab (plan full-tunnel-app-domain-rules): the ONLY place the host's whole app
// inventory renders — the panel itself lists just the selected apps. A search box narrows the candidates (case-insensitive substring
// on label AND id); the already-selected apps are left out. Clicking an entry hands its id to the panel, which adds + saves it at once
// (optimistic PUT /api/routing { allowedApps }) — the modal stays open so several apps can be picked in a row; "close" (or Escape /
// a backdrop click, the shared Modal's behaviour) ends it.
import { useRef, useState } from "react";
import Modal from "../../components/Modal";
import type { AppEntry } from "../../types";

// Case-insensitive substring match on the label or the id; a blank query keeps everything.
function matchesAppQuery(a: AppEntry, query: string): boolean {
  const q = query.trim().toLowerCase();
  return !q || a.label.toLowerCase().includes(q) || a.package.toLowerCase().includes(q);
}

export default function AddAppModal({
  inventory,
  selected,
  failed,
  onAdd,
  onClose,
}: {
  inventory: AppEntry[] | null; // null while /api/apps is still in flight
  selected: readonly string[];
  failed: boolean; // the enumeration failed — nothing to pick from
  onAdd: (id: string) => void;
  onClose: () => void;
}) {
  const [query, setQuery] = useState("");
  const searchRef = useRef<HTMLInputElement>(null); // a picked entry leaves the list — focus returns to the search box, not <body>
  const taken = new Set(selected);
  const candidates = (inventory ?? []).filter((a) => !taken.has(a.package) && matchesAppQuery(a, query));

  let empty: string | null = null;
  if (failed) empty = "the app list could not be loaded";
  else if (inventory === null) empty = "loading apps…";
  else if (!candidates.length) empty = query.trim() ? "no app matches the search" : "every listed app is already selected";

  return (
    <Modal title="Add an app to the tunnel" onClose={onClose}>
      <div className="field">
        <label htmlFor="add-app-search">search</label>
        <input id="add-app-search" ref={searchRef} data-autofocus placeholder="name or id" spellCheck="false" value={query} onChange={(e) => setQuery(e.target.value)} />
      </div>
      {empty ? (
        <p id="add-app-empty" className="dim mono">
          {empty}
        </p>
      ) : (
        <ul id="add-app-candidates" className="apps-list app-picker" aria-label="apps you can add">
          {candidates.map((a) => (
            <li key={a.package}>
              <button id={"add-app-pick-" + a.package} className="ghost app-pick" title={`add ${a.label} (${a.package})`} onClick={() => {
                  onAdd(a.package);
                  searchRef.current?.focus();
                }}
              >
                {a.label} <span className="dim mono">{a.package}</span>
              </button>
            </li>
          ))}
        </ul>
      )}
      <p className="dim hint">A picked app is saved right away — pick more, or close when done.</p>
      <div className="btns">
        <button id="add-app-close" className="ghost" onClick={onClose}>
          close
        </button>
      </div>
    </Modal>
  );
}
