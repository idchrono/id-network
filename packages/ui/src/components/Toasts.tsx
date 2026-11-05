import { useCallback, useEffect, useRef, useState } from "react";
import { Button } from "./Button";

// The #toasts corner stack for BOTH apps (plan #66 P5): the client implementation moved VERBATIM
// (app.js's toast(), grown up) — info toasts auto-hide after 4.2 s; error toasts stay until their
// × is clicked, so a failure can't scroll by unread. A message identical to a visible toast (same
// text + kind) bumps that toast's ×N counter — and restarts an info toast's timer — instead of
// stacking a duplicate. The stack is aria-live. The hook is store-agnostic by design: the server
// store's toast() delegates to it in task 16, dropping the 5 s / no-fold / no-dismiss twin.
export const TOAST_MS = 4200;

export interface ToastItem {
  id: number;
  msg: string;
  isErr: boolean;
  count: number; // identical messages folded into this toast (shown as ×N above 1)
}

// Pure dedup step: the toast list after `msg` arrives, plus the id that now carries it (an existing one or `nextId`).
export function addToast(list: ToastItem[], msg: string, isErr: boolean, nextId: number): { list: ToastItem[]; id: number } {
  const hit = list.find((t) => t.msg === msg && t.isErr === isErr);
  if (hit) return { list: list.map((t) => (t === hit ? { ...t, count: t.count + 1 } : t)), id: hit.id };
  return { list: [...list, { id: nextId, msg, isErr, count: 1 }], id: nextId };
}

// The toast state + its timers. `toast` and `dismiss` are stable — they go straight into the (stable) app context.
export function useToasts() {
  const [toasts, setToasts] = useState<ToastItem[]>([]);
  const listRef = useRef<ToastItem[]>([]); // the latest list, read synchronously so dedup never races a pending render
  const timers = useRef(new Map<number, ReturnType<typeof setTimeout>>());
  const seq = useRef(0);

  const dismiss = useCallback((id: number) => {
    clearTimeout(timers.current.get(id));
    timers.current.delete(id);
    listRef.current = listRef.current.filter((t) => t.id !== id);
    setToasts(listRef.current);
  }, []);

  const toast = useCallback(
    (msg: string, isErr?: boolean) => {
      const r = addToast(listRef.current, msg, !!isErr, seq.current + 1);
      if (r.id > seq.current) seq.current = r.id;
      listRef.current = r.list;
      setToasts(r.list);
      if (isErr) return; // sticky until closed
      clearTimeout(timers.current.get(r.id)); // a repeat restarts the countdown
      timers.current.set(
        r.id,
        setTimeout(() => dismiss(r.id), TOAST_MS),
      );
    },
    [dismiss],
  );

  useEffect(() => {
    const t = timers.current;
    return () => t.forEach((h) => clearTimeout(h));
  }, []);

  return { toasts, toast, dismiss };
}

export interface ToastsProps {
  toasts: ToastItem[];
  onDismiss: (id: number) => void;
}

export function Toasts({ toasts, onDismiss }: ToastsProps) {
  return (
    <div id="toasts" aria-live="polite">
      {toasts.map((t) => (
        <div key={t.id} className={"toast" + (t.isErr ? " err" : "")}>
          <span className="toast-msg">{t.msg}</span>
          {t.count > 1 && <span className="toast-count">×{t.count}</span>}
          {t.isErr && (
            <Button className="toast-close" aria-label="dismiss" title="dismiss" onClick={() => onDismiss(t.id)}>
              ×
            </Button>
          )}
        </div>
      ))}
    </div>
  );
}
