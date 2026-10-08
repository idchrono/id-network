// The #toasts corner stack: each toast auto-removes after 4.2 s, error toasts get the .err left border. Same as app.js's toast().
export interface ToastItem {
  id: number;
  msg: string;
  isErr: boolean;
}

export default function Toasts({ toasts }: { toasts: ToastItem[] }) {
  return (
    <div id="toasts">
      {toasts.map((t) => (
        <div key={t.id} className={"toast" + (t.isErr ? " err" : "")}>
          {t.msg}
        </div>
      ))}
    </div>
  );
}
