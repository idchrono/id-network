// The Logs page (old #page-logs): the tailing log buffer fed by the SSE "log" event (capped at 400 lines in the store,
// exactly app.js's appendLog cap) and seeded from GET /api/logs on entry. Auto-scroll follows the tail only while the box
// sits at its bottom — scrolling up pauses it (so history stays readable) and the floating "↓ follow" button resumes it.
// A substring filter, per-line warn/error colouring, copy-all and a .log download sit on top.
import { useLayoutEffect, useMemo, useRef, useState } from "react";
import { useClient } from "../client";
import { useStore } from "../store";
import { filterLogLines, isAtBottom, logLevel } from "../utils";

export default function LogsPage({ hidden }: { hidden: boolean }) {
  const { copyText } = useClient();
  const logLines = useStore((x) => x.logLines); // the only slice this page renders — a stats frame never touches it
  const boxRef = useRef<HTMLDivElement>(null);
  const [follow, setFollow] = useState(true);
  const [filter, setFilter] = useState("");

  const shown = useMemo(() => filterLogLines(logLines, filter), [logLines, filter]);

  useLayoutEffect(() => {
    const el = boxRef.current;
    if (el && follow && !hidden) el.scrollTop = el.scrollHeight; // also on re-show: a hidden box has no height to scroll
  }, [shown, follow, hidden]);

  const download = () => {
    const url = URL.createObjectURL(new Blob([logLines.join("\n") + "\n"], { type: "text/plain" }));
    const a = document.createElement("a");
    a.href = url;
    a.download = `idnet-client-${new Date().toISOString().replace(/[:.]/g, "-")}.log`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  };

  return (
    <div id="page-logs" className={"single page" + (hidden ? " hidden" : "")}>
      <section className="card-block">
        <div className="net-head">
          <h2>Log</h2>
          <span className="spacer"></span>
          <input id="log-filter" className="log-filter" aria-label="filter log lines" placeholder="filter…" spellCheck="false" value={filter} onChange={(e) => setFilter(e.target.value)} />
          <button id="log-copy" className="ghost" onClick={() => void copyText(logLines.join("\n"), `${logLines.length} log line(s)`)}>
            copy all
          </button>
          <button id="log-download" className="ghost" onClick={download}>
            download .log
          </button>
        </div>
        <div className="log-wrap">
          <div id="log" className="log" role="log" ref={boxRef} onScroll={(e) => setFollow(isAtBottom(e.currentTarget))}>
            {shown.map((line, i) => {
              const level = logLevel(line);
              return (
                <div key={i} className={"log-line" + (level ? " " + level : "")}>
                  {line}
                </div>
              );
            })}
          </div>
          {!follow && (
            <button id="log-follow" className="log-follow primary" onClick={() => setFollow(true)}>
              ↓ follow
            </button>
          )}
        </div>
      </section>
    </div>
  );
}
