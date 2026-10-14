// The import modal (app.js's openImportModal): a one-time join link (the credential — fetching it BURNS it) or the raw
// config JSON fallback (textarea or a .json file picker).
import { useState } from "react";
import Modal from "../../components/Modal";
import { useClient } from "../../client";
import type { Profile } from "../../types";

export default function ImportModal({ onClose }: { onClose: () => void }) {
  const { api, d, toast, refreshProfiles } = useClient();
  const [link, setLink] = useState("");
  const [json, setJson] = useState("");
  const [err, setErr] = useState("");

  const ok = async () => {
    const l = link.trim();
    const text = json.trim();
    setErr("");
    if (!l && !text) {
      setErr("paste the one-time link (or a config JSON) first");
      return;
    }
    try {
      let profile: Profile;
      if (l) {
        // the link is the credential — the client fetches the config from the server (single-use: this burns it)
        ({ profile } = await api<{ profile: Profile }>("/api/import-link", { method: "POST", body: JSON.stringify({ url: l }) }));
      } else {
        // the body IS the config JSON (the credential) — no wrapper
        ({ profile } = await api<{ profile: Profile }>("/api/import", { method: "POST", body: text }));
      }
      onClose();
      await refreshProfiles();
      d({ type: "active-id", id: profile.id });
      toast(`imported “${profile.name}” — select it and press Connect`);
    } catch (e) {
      setErr((e as Error).message);
    }
  };

  return (
    <Modal title="Import device" onClose={onClose}>
      <p className="dim">
        Paste the one-time join link from the server's web ui (Add device → copy link), or scan its QR on this machine's
        browser.
      </p>
      <div className="field">
        <input id="i-link" aria-label="one-time join link" placeholder="http://server:8787/join/…" spellCheck="false" value={link} onChange={(e) => setLink(e.target.value)} />
      </div>
      <details>
        <summary className="dim">or paste a config JSON (fallback)</summary>
        <p className="dim">
          For old servers, offline hand-off or headless channels: the raw config JSON — the "Download .json" of the join
          page, or a saved file.
        </p>
        <textarea
          id="i-json"
          aria-label="config JSON"
          placeholder='{"server": "…", "pskHex": "…", "nodeKeyHex": "…"}'
          value={json}
          onChange={(e) => setJson(e.target.value)}
        ></textarea>
        <div className="field">
          <input
            id="i-file"
            aria-label="config JSON file"
            type="file"
            accept=".json,application/json"
            onChange={async (e) => {
              const f = e.target.files?.[0];
              if (f) setJson(await f.text());
            }}
          />
        </div>
      </details>
      <div className="btns">
        <button id="i-ok" className="primary" onClick={() => void ok()}>
          import
        </button>
        <button id="i-cancel" className="ghost" onClick={onClose}>
          cancel
        </button>
        <p id="i-error" className="error">
          {err}
        </p>
      </div>
    </Modal>
  );
}
