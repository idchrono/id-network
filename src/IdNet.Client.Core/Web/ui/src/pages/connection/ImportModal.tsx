// The import modal (app.js's openImportModal): a one-time join link (the credential — fetching it BURNS it) or the raw
// config JSON fallback (textarea or a .json file picker).
import { useState } from "react";
import { Button, Input, Modal, ModalFooter, Textarea } from "@idnet/ui";
import { useClient } from "../../client";
import type { Profile } from "../../types";

export default function ImportModal({ onClose }: { onClose: () => void }) {
  const { api, toast, refreshProfiles } = useClient();
  const [link, setLink] = useState("");
  const [json, setJson] = useState("");
  const [err, setErr] = useState("");
  // import latch (plan #71): POST /api/import-link burns the one-time link — while it is in flight a
  // second click must send nothing, so both buttons stay disabled until the request settles.
  const [busy, setBusy] = useState(false);

  const ok = async () => {
    const l = link.trim();
    const text = json.trim();
    setErr("");
    if (!l && !text) {
      setErr("paste the one-time link (or a config JSON) first");
      return;
    }
    setBusy(true);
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
      await refreshProfiles(); // #351: the import REPLACES the stored profile (the server's answer) — the list is re-read, nothing to select
      toast(`imported “${profile.name}” — it is the device's profile now; press Connect to use it`);
    } catch (e) {
      setBusy(false); // error → re-enable for a retry; on success the unmount already dropped the latch
      setErr((e as Error).message);
    }
  };

  // a typed field holds a half-used one-time credential — backdrop/Escape must not discard it (empty dialog still closes)
  const hasInput = !!link.trim() || !!json.trim();

  return (
    <Modal title="Import device" onClose={onClose} closeOnBackdrop={!hasInput} closeOnEscape={!hasInput}>
      <p className="dim">
        Paste the one-time join link from the server's web ui (Add device → copy link), or scan its QR on this machine's
        browser.
      </p>
      {/* documented exclusion from kit Field (plan #66 P2): the two aria-labelled controls below carry no visible
          <label>, so there is no label/controls pair to render — the .field div is only the card's stacked-row margin */}
      <div className="field">
        <Input id="i-link" aria-label="one-time join link" placeholder="http://server:8787/join/…" spellCheck="false" value={link} onChange={(e) => setLink(e.target.value)} />
      </div>
      <details>
        <summary className="dim">or paste a config JSON (fallback)</summary>
        <p className="dim">
          For offline hand-off or headless channels: the raw config JSON — the "Download .json" of the join
          page, or a saved file.
        </p>
        <Textarea
          id="i-json"
          aria-label="config JSON"
          placeholder='{"server": "…", "serverPubHex": "…", "nodeKeyHex": "…"}'
          value={json}
          onChange={(e) => setJson(e.target.value)}
        ></Textarea>
        <div className="field">
          <Input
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
      <ModalFooter error={err} errorId="i-error">
        <Button id="i-cancel" variant="ghost" disabled={busy} onClick={onClose}>
          cancel
        </Button>
        <Button id="i-ok" variant="primary" disabled={busy} onClick={() => void ok()}>
          {busy ? "importing…" : "import"}
        </Button>
      </ModalFooter>
    </Modal>
  );
}
