// The open-dialog stack shared by every kit Modal (spec #321 item 19). Each Modal binds its Tab/Escape handler on `document`,
// and document listeners run in registration order — the OUTER dialog first. Without a stack, a confirm opened over another
// dialog lost its forward Tab to the outer trap and its Escape also fired the outer close handler. A dialog registers on
// mount and leaves on unmount; only the topmost entry handles keys. Module state is deliberate: there is one document.
const open: object[] = [];

/** Registers a dialog as the topmost one; the returned function removes it (wherever it sits by then). */
export function pushDialog(dialog: object): () => void {
  open.push(dialog);
  return () => {
    const at = open.lastIndexOf(dialog);
    if (at !== -1) open.splice(at, 1);
  };
}

/** True while `dialog` is the most recently opened dialog still open — the one that owns the keyboard. */
export function isTopDialog(dialog: object): boolean {
  return open.length > 0 && open[open.length - 1] === dialog;
}
