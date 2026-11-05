import { useCallback, useState } from "react";
import { forwardRef } from "react";
import type { ButtonHTMLAttributes, ReactNode } from "react";
import { cx } from "../cx";

// One clipboard copy for both web SPAs (plan #66 P1), unifying the three unshared idioms: the
// client's `copyText` thunk (App.tsx — clipboard API, textarea + execCommand fallback for plain-http
// contexts, a toast either way), and the server's 1500 ms "copied" flip on the button itself
// (join.tsx copy() and MeshAccessCard.tsx). `copyText` is the action (resolves to whether the copy
// reached the clipboard — the toast variants report that), `useCopyText` adds the flip state,
// `CopyButton` is the flip rendered as a button. Tasks 03/04 re-point the three call sites.

// The clipboard API first; plain-http contexts (LAN IPs, mesh URLs) have no clipboard API, so the
// failure path selects the text in an off-screen textarea and runs the legacy execCommand copy
// (the client thunk's exact fallback). Never rejects — the boolean is the caller's story to tell.
export async function copyText(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    const ta = document.createElement("textarea");
    ta.value = text;
    document.body.appendChild(ta);
    ta.select();
    let ok = false;
    try {
      ok = document.execCommand("copy");
    } catch {
      /* older browsers */
    }
    ta.remove();
    return ok;
  }
}

// join.tsx's copy-button pattern: 1500 ms "copied" flip on the button itself — the flip happens on
// the failure path too, exactly like join.tsx (its copy text stays selectable as the fallback).
export function useCopyText(): { copied: boolean; copy: (text: string) => Promise<boolean> } {
  const [copied, setCopied] = useState(false);
  const copy = useCallback(async (text: string) => {
    const ok = await copyText(text);
    setCopied(true);
    setTimeout(() => setCopied(false), 1500);
    return ok;
  }, []);
  return { copied, copy };
}

export interface CopyButtonProps extends Omit<ButtonHTMLAttributes<HTMLButtonElement>, "onClick"> {
  text: string; // what goes to the clipboard
  children?: ReactNode; // the idle label, default "copy"
  copiedLabel?: string; // the 1500 ms flip label, default "copied"
}

// The ghost copy button of the mesh card / join page: `text` copied on click, the label flips for
// 1500 ms. Variants and ids pass through (className merges — the hero renders its `ghost small`).
export const CopyButton = forwardRef<HTMLButtonElement, CopyButtonProps>(function CopyButton(
  { text, children = "copy", copiedLabel = "copied", className, ...rest },
  ref,
) {
  const { copied, copy } = useCopyText();
  return (
    <button ref={ref} className={cx("ghost", className)} onClick={() => void copy(text)} {...rest}>
      {copied ? copiedLabel : children}
    </button>
  );
});
