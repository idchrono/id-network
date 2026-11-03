// app.js's actionCard()/runAction() pair (:249-269): a .card with an h2 title, body nodes, then a .btns row of
// OK / cancel plus the per-card inline error <p>. runAction clears the error, awaits fn(); when it resolves to a
// function that keeps the modal open (the add-device link display — task 03), otherwise closes; rejection shows e.message.
import { useState } from "react";
import type { ReactNode } from "react";
import { Button } from "@idnet/ui";
import { useAdmin } from "../store";

export default function ActionCard({
    title,
    onOk,
    children,
}: {
    title: string;
    onOk?: () => Promise<((() => void) | undefined) | void>; // resolve to a fn → run it instead of closing (vanilla's `if (r)`); anything else closes
    children?: ReactNode; // body nodes between h2 and .btns, like actionCard(title, ...bodyNodes)
}) {
    const { closeModal } = useAdmin();
    const [errText, setErr] = useState("");

    return (
        <div className="card">
            <h2>{title}</h2>
            {children}
            <div className="btns">
                {/* plan #52 task 05 pilot: the OK/cancel pair on @idnet/ui Button — variants render the same primary/ghost classes. */}
                <Button
                    variant="primary"
                    onClick={() => {
                        if (!onOk) return; // vanilla: card.run() never called → OK is inert
                        setErr("");
                        onOk()
                            .then((r) => {
                                if (typeof r === "function") r(); // vanilla: `if (r) r()` — only the link display returns one
                                else closeModal();
                            })
                            .catch((e: Error) => setErr(e.message));
                    }}
                >
                    OK
                </Button>
                <Button variant="ghost" onClick={closeModal}>
                    cancel
                </Button>
                <p className="error">{errText}</p>
            </div>
        </div>
    );
}

// app.js:26 field(label, input) — the label/input pair inside cards. Lifted to @idnet/ui
// (plan #52 task 04); this re-export keeps every `import { Field } from "./ActionCard"` working.
export { Field } from "@idnet/ui";
