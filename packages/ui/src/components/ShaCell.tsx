import { useState } from "react";
import { Button } from "./Button";
import { copyText } from "./CopyButton";

// The sha-256 table cell (plan #92): a 16-char mono prefix + "…" + a copy control titled "copy the
// full sha-256", the full 64-char hash reached by one gesture and never rendered as text. Written
// three times before this atom — the admin releases table (DownloadsPage) and backups table
// (BackupsPage) toasted "sha-256 copied", the public downloads page's CopySha flipped its label and
// toasted nothing — this is that markup with one prop deciding the feedback, matching each page's
// existing DOM. The full hash rides the cell's `title` at the call site (kit `Td` / plain `td`).
//
// Feedback split: with no `onCopied` the button flips to "copied" for 1500 ms — the CopyButton /
// useCopyText flip, which fires on the execCommand fallback path too (the join.tsx decision). With
// `onCopied` the button stays quiet and the callback fires only once the hash actually reached the
// clipboard (copyText's ok, honest like AddDeviceFlow's copy), so the admin toast "sha-256 copied"
// never lies about a failed copy — exactly what the inline `navigator.clipboard…then(toast)` it
// replaces did, plus the fallback the raw clipboard API lacks on plain http.

export interface ShaCellProps {
  sha: string; // the full sha-256 — displayed as its 16-char prefix, copied whole
  onCopied?: () => void; // copy feedback hook: absent → the label flips itself; present → it fires on a successful copy
}

export function ShaCell({ sha, onCopied }: ShaCellProps) {
  const [copied, setCopied] = useState(false);
  const copy = () => {
    void copyText(sha).then((ok) => {
      if (onCopied) {
        if (ok) onCopied(); // the page reports the outcome (its toast); the button itself stays quiet
        return;
      }
      setCopied(true);
      setTimeout(() => setCopied(false), 1500); // useCopyText's flip length
    });
  };
  return (
    <>
      <span className="mono dim">{sha.slice(0, 16) + "…"}</span>{" "}
      <Button variant="ghost" title="copy the full sha-256" onClick={copy}>
        {copied ? "copied" : "copy"}
      </Button>
    </>
  );
}
