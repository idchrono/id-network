import { useState } from "react";
import type { ReactNode } from "react";
import { createRoot } from "react-dom/client";

// Port of the join-page script in Web/static/join.html:54-83. There is no server substitution anymore, so the token
// IS the last path segment; all config urls are built from location, so reverse-proxied hosts "just work" client-side.
const pathToken = location.pathname.split("/").pop() || "";

// The template compared the path token against its embedded one — with no embedding left, this keeps a url sanity
// check: without a usable token in the path fail clearly instead of building a dead deep link (same card/message).
const matchesUrl = pathToken !== "" && location.pathname.endsWith("/" + pathToken);

function Join(): ReactNode {
    const [copied, setCopied] = useState(false);

    if (!matchesUrl) {
        return (
            <>
                <h1>idnet</h1>
                <p>This page does not match its url — open the join link again from the server web ui.</p>
            </>
        );
    }

    const cfgUrl = location.origin + location.pathname + "/config";

    // clipboard API with the plain-http execCommand fallback, exactly as in the template script.
    const copy = () => {
        const done = () => {
            setCopied(true);
            setTimeout(() => setCopied(false), 1500);
        };
        if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(location.href).then(done, done);
        else { // non-secure contexts (plain http on a LAN) have no clipboard API
            const i = document.createElement("input");
            document.body.appendChild(i); i.value = location.href; i.select();
            try { document.execCommand("copy"); } catch { /* leave the selectable text as the fallback */ }
            i.remove(); done();
        }
    };

    return (
        <>
            <h1>idnet <span className="dim">join a network</span></h1>
            <p>This is a <strong>one-time</strong> join link for a new device: the first import consumes it, and it expires 10 minutes after it was created.</p>
            <div className="link" id="link">{location.href}</div>
            <a id="open-app" className="act primary" href={"idnet://join?url=" + encodeURIComponent(cfgUrl)}>Open in idnet app</a>
            <a id="download" className="act" href={cfgUrl} download>Download config (.json)</a>
            <button id="copy" className="act" onClick={copy}>{copied ? "copied" : "Copy link"}</button>
            <p className="warn">The link carries this device's private key — keep it to yourself. If it stops working, generate a new one in the server web ui.</p>
        </>
    );
}

createRoot(document.getElementById("root")!).render(<Join />);
