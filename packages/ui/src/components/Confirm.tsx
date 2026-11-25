import { createContext, useCallback, useContext, useRef, useState, type ReactNode } from "react";
import { Button } from "./Button";
import { ModalFooter } from "./ModalFooter";
import { Modal } from "./Modal";

// The promise-based confirm dialog that replaces the browser's native one (plan #66 P5): the
// client implementation moved VERBATIM — `await ask({title, message})` resolves true on the
// confirm button and false on cancel / Escape / backdrop. One ConfirmProvider near the root
// renders it through the kit Modal; the ask function is stable, so a consumer never re-renders
// through this context. The server's destructive flows drop their `window.confirm()` calls on it
// (task 16); the `#confirm-*` ids are what both apps' tests click.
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
          {/* plan #125 C5: the shared footer contract — cancel first, the confirming action LAST */}
          <ModalFooter>
            <Button id="confirm-cancel" variant="ghost" data-autofocus onClick={() => answer(false)}>
              cancel
            </Button>
            <Button id="confirm-ok" variant={open.danger ? "danger" : "primary"} onClick={() => answer(true)}>
              {open.confirmLabel || "ok"}
            </Button>
          </ModalFooter>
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
