// The shared modal (#modal / #modal-card from the old index.html), now a real dialog: role="dialog" + aria-modal, labelled
// by its own <h2> title. On open it focuses [data-autofocus] (else the first focusable control); Tab / Shift+Tab cycle
// inside the card; Escape closes it, as does a click ON the backdrop itself (the old showModal/closeModal pair); on
// unmount focus returns to whatever had it before (the opener).
import { useEffect, useId, useRef, type ReactNode } from "react";

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), summary, [tabindex]:not([tabindex="-1"])';

// Focusable controls in DOM order — minus the ones folded away inside a closed <details> (its <summary> stays reachable).
export function focusables(root: HTMLElement): HTMLElement[] {
  return [...root.querySelectorAll<HTMLElement>(FOCUSABLE)].filter((el) => {
    const det = el.closest("details");
    return !det || det.open || (el.tagName === "SUMMARY" && el.parentElement === det);
  });
}

export default function Modal({ title, onClose, children }: { title: ReactNode; onClose: () => void; children: ReactNode }) {
  const titleId = useId();
  const cardRef = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose); // the key handler is bound once — always call the latest onClose
  useEffect(() => {
    onCloseRef.current = onClose;
  });

  useEffect(() => {
    const opener = document.activeElement as HTMLElement | null;
    const card = cardRef.current!;
    const first = card.querySelector<HTMLElement>("[data-autofocus]") || focusables(card)[0] || card;
    first.focus();

    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        onCloseRef.current();
        return;
      }
      if (e.key !== "Tab") return;
      const els = focusables(card);
      if (!els.length) {
        e.preventDefault();
        return;
      }
      const at = els.indexOf(document.activeElement as HTMLElement);
      if (e.shiftKey && at <= 0) {
        e.preventDefault();
        els[els.length - 1].focus(); // wrap backwards (also pulls a stray focus back in)
      } else if (!e.shiftKey && (at === -1 || at === els.length - 1)) {
        e.preventDefault();
        els[0].focus(); // wrap forwards
      }
    };
    document.addEventListener("keydown", onKey);
    return () => {
      document.removeEventListener("keydown", onKey);
      if (opener && opener.isConnected) opener.focus(); // back to the opener (gone, e.g. a deleted row → stays on body)
    };
  }, []);

  return (
    <div
      id="modal"
      className="modal-backdrop"
      onClick={(e) => {
        if (e.target === e.currentTarget) onClose(); // vanilla: only a click ON the backdrop closes
      }}
    >
      <div id="modal-card" className="card" role="dialog" aria-modal="true" aria-labelledby={titleId} tabIndex={-1} ref={cardRef}>
        <h2 id={titleId}>{title}</h2>
        {children}
      </div>
    </div>
  );
}
