// Plan #92 task 05: the compact block's compensation formulas (#page-connection padding-bottom, the toast lift, the bar's own
// min-height) all read --connect-bar-h, whose :root fallback is 60 px. A long "Connect with <name>" toggle can grow the fixed
// bar past that, hiding the page's last card line behind it — so this hook measures the bar and writes the live px value onto
// document.documentElement, where those formulas inherit it. Without a ResizeObserver (old WebViews, jsdom) it never fires:
// the CSS fallback governs and nothing throws.
//
// The written number carries the FALLBACK's exact semantics — content height + 2 × the bar's vertical padding (--s2), no
// border, no safe-area — NOT the border-box height. The CSS side re-adds env(safe-area-inset-bottom, 0px) to the variable,
// and the bar's min-height reads it too: writing the border-box height (which already contains the safe-area padding) would
// inflate min-height on every callback — a device-pixel feedback loop. contentRect.height excludes padding/border/env; the
// two × padding-top re-adds the s2 terms (padding-bottom is s2 + env, so padding-top is the clean token read) — the
// measured value then leaves min-height non-binding and converges in one step.
import { useEffect, useRef } from "react";

const CONNECT_BAR_H = "--connect-bar-h";
const FALLBACK_S2 = 8; // --s2, matching the 60 px fallback comment in style.css (44 + 2 × 8); used only when computed styles give no px

/** Attach the returned ref to the bar element; while mounted and observed, --connect-bar-h on documentElement tracks its height. */
export function useConnectBarHeight<T extends HTMLElement>() {
  const ref = useRef<T>(null);
  useEffect(() => {
    const el = ref.current;
    if (!el || typeof ResizeObserver === "undefined") return;
    const ro = new ResizeObserver((entries) => {
      const entry = entries[entries.length - 1];
      // a hidden bar (display:none on the other pages) reports height 0 — keep the fallback/last known value, never 0 px
      if (!entry || entry.contentRect.height <= 0) return;
      const s2 = parseFloat(getComputedStyle(el).paddingTop) || FALLBACK_S2;
      document.documentElement.style.setProperty(CONNECT_BAR_H, `${Math.round(entry.contentRect.height) + 2 * s2}px`);
    });
    ro.observe(el);
    return () => {
      ro.disconnect();
      document.documentElement.style.removeProperty(CONNECT_BAR_H); // the :root 60 px fallback governs again
    };
  }, []);
  return ref;
}
