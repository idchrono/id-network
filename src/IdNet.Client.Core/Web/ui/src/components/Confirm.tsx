// The promise-based confirm dialog that replaces the browser's native one: `await ask({title, message})` resolves true on the
// confirm button and false on cancel / Escape / backdrop. One ConfirmProvider near the root renders it through the
// shared Modal; the ask function is stable, so a consumer never re-renders through this context.
import { createContext, useCallback, useContext, useRef, useState, type ReactNode } from "react";
import Modal from "./Modal";

export interface ConfirmOptions {
  title: string;
  message: ReactNode;
  confirmLabel?: string; // default "ok"
  danger?: boolean; // a destructive action: red confirm button (focus still starts on cancel)
}

type Ask = (opts: ConfirmOptions) => Promise<boolean>;

const ConfirmContext = createContext<Ask | null>(null);

export function ConfirmProvider({ children }: { children: ReactNode }) {
  const [open, setOpen] = useState<ConfirmOptions | null>(null);
  const resolveRef = useRef<((ok: boolean) => void) | null>(null);

  const ask = useCallback<Ask>((opts) => {
    resolveRef.current?.(false); // a second ask supersedes an unanswered one
    setOpen(opts);
    return new Promise<boolean>((resolve) => {
      resolveRef.current = resolve;
    });
  }, []);

  const answer = (ok: boolean) => {
    const resolve = resolveRef.current;
    resolveRef.current = null;
    setOpen(null);
    resolve?.(ok);
  };

  return (
    <ConfirmContext.Provider value={ask}>
      {children}
      {open && (
        <Modal title={open.title} onClose={() => answer(false)}>
          <p id="confirm-message">{open.message}</p>
          <div className="btns">
            <button id="confirm-ok" className={open.danger ? "danger" : "primary"} onClick={() => answer(true)}>
              {open.confirmLabel || "ok"}
            </button>
            <button id="confirm-cancel" className="ghost" data-autofocus onClick={() => answer(false)}>
              cancel
            </button>
          </div>
        </Modal>
      )}
    </ConfirmContext.Provider>
  );
}

export function useConfirm(): Ask {
  const ask = useContext(ConfirmContext);
  if (!ask) throw new Error("useConfirm outside <ConfirmProvider>");
  return ask;
}
