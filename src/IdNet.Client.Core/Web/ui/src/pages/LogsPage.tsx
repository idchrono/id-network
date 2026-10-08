// The Logs page (old #page-logs): the tailing log buffer fed by the SSE "log" event (capped at 400 lines in the store,
// exactly app.js's appendLog cap) and seeded from GET /api/logs on entry. Autoscrolls to the bottom on every append.
import { useEffect, useRef } from "react";
import { useClient } from "../client";

export default function LogsPage({ hidden }: { hidden: boolean }) {
  const { s } = useClient();
  const preRef = useRef<HTMLPreElement>(null);

  useEffect(() => {
    const el = preRef.current;
    if (el) el.scrollTop = el.scrollHeight; // app.js scrolled on every append, unconditionally
  }, [s.logLines]);

  return (
    <div id="page-logs" className={"single page" + (hidden ? " hidden" : "")}>
      <section className="card-block">
        <h2>Log</h2>
        <pre id="log" className="log" ref={preRef}>
          {s.logLines.join("\n")}
        </pre>
      </section>
    </div>
  );
}
