import { useEffect, useId, useRef, type ReactNode } from "react";
import { Card } from "./Card";
import { isTopDialog, pushDialog } from "./dialogStack";

// The one modal of both apps (plan #66 P5): the client implementation moved VERBATIM as the
// canonical one (plan AC1 — the server's #modal gains the whole a11y set when task 16 adopts it).
// The shared `#modal` / `#modal-card` from the old index.html as a real dialog: role="dialog" +
// aria-modal, labelled by its own <h2> title. On open it focuses [data-autofocus] (else the first
// focusable control); Tab / Shift+Tab cycle inside the card; Escape closes it, as does a click ON
// the backdrop itself (the old showModal/closeModal pair); on unmount focus returns to whatever
// had it before (the opener). The `id`s and `.modal-backdrop`/`.card` classes are the names BOTH
// hosts already carry (server ModalHost included), so app-side rules keep matching through the kit.
// The Escape / backdrop dismissal is opt-out via closeOnEscape / closeOnBackdrop (plan #71): both
// default true, so every existing caller keeps today's behaviour byte-for-byte.
// Stacked dialogs (spec #321 item 19): every open Modal sits on the kit's dialog stack and only the topmost one handles Tab
// and Escape — a confirm opened over another dialog keeps the keyboard, and its Escape never reaches the outer close handler.
const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), summary, [tabindex]:not([tabindex="-1"])';

// Focusable controls in DOM order — minus the ones folded away inside a closed <details> (its <summary> stays reachable).
export function focusables(root: HTMLElement): HTMLElement[] {
  return [...root.querySelectorAll<HTMLElement>(FOCUSABLE)].filter((el) => {
    const det = el.closest("details");
    return !det || det.open || (el.tagName === "SUMMARY" && el.parentElement === det);
  });
}

export interface ModalProps {
  title: ReactNode; // renders in the labelling <h2>
  onClose: () => void; // Escape, backdrop click — the caller unmounts the dialog
  children: ReactNode;
  closeOnBackdrop?: boolean; // default true (plan #71: a dialog holding a half-typed one-time credential passes false)
  closeOnEscape?: boolean; // default true — same opt-out for the Escape path
}

export function Modal({ title, onClose, children, closeOnBackdrop = true, closeOnEscape = true }: ModalProps) {
  const titleId = useId();
  const cardRef = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose); // the key handler is bound once — always call the latest onClose
  const closeOnEscapeRef = useRef(closeOnEscape); // likewise: the once-bound handler must read the LATEST gate
  useEffect(() => {
    onCloseRef.current = onClose;
    closeOnEscapeRef.current = closeOnEscape;
  });

  useEffect(() => {
    const opener = document.activeElement as HTMLElement | null;
    const card = cardRef.current!;
    const first = card.querySelector<HTMLElement>("[data-autofocus]") || focusables(card)[0] || card;
    first.focus();
    const self = {}; // this dialog's identity on the stack
    const leaveStack = pushDialog(self);

    const onKey = (e: KeyboardEvent) => {
      if (!isTopDialog(self)) return; // a dialog opened over this one owns the keyboard
      if (e.key === "Escape") {
        if (!closeOnEscapeRef.current) return; // the caller keeps Escape for the dialog's own content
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
      leaveStack();
      if (opener && opener.isConnected) opener.focus(); // back to the opener (gone, e.g. a deleted row → stays on body)
    };
  }, []);

  return (
    <div
      id="modal"
      className="modal-backdrop"
      onClick={(e) => {
        if (closeOnBackdrop && e.target === e.currentTarget) onClose(); // vanilla: only a click ON the backdrop closes
      }}
    >
      <Card id="modal-card" role="dialog" aria-modal="true" aria-labelledby={titleId} tabIndex={-1} ref={cardRef}>
        <h2 id={titleId}>{title}</h2>
        {children}
      </Card>
    </div>
  );
}
