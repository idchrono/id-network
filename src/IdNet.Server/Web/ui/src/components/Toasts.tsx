// The #toasts corner stack (app.js:234): each toast auto-removes after 5 s, error toasts get the .err border.
import { useAdmin } from "../store";

export default function Toasts() {
    const { store } = useAdmin();
    return (
        <div id="toasts">
            {store.toasts.map((t) => (
                <div key={t.id} className={"toast" + (t.isErr ? " err" : "")}>
                    {t.msg}
                </div>
            ))}
        </div>
    );
}
