import type { ReactNode } from "react";

// Shared by all three entries on purpose: it forces the multi-entry build to exercise the
// vite-plugin-singlefile shared-chunk question (plan step 1 gate) already at placeholder stage.
export function Placeholder(props: { title: string }): ReactNode {
    return (
        <main>
            <h1>{props.title}</h1>
            <p>Scaffold placeholder — the real page is ported in a later task.</p>
        </main>
    );
}
