import "@idnet/ui/themes.css"; // plan #66 P7 (decision 8): the join page reads the token home now — dark as before, light with the OS; join.html keeps only layout, no palette
import type { ReactNode } from "react";
import { createRoot } from "react-dom/client";
import { CopyButton, MonoBlock, Text } from "@idnet/ui"; // plan #66 P1: kit atoms only — the page stays standalone (no app stylesheet; themes.css carries the tokens)

// Port of the join-page script in Web/static/join.html:54-83. There is no server substitution anymore, so the token
// IS the last path segment; all config urls are built from location, so reverse-proxied hosts "just work" client-side.
const pathToken = location.pathname.split("/").pop() || "";

// The template compared the path token against its embedded one — with no embedding left, this keeps a url sanity
// check: without a usable token in the path fail clearly instead of building a dead deep link (same card/message).
const matchesUrl = pathToken !== "" && location.pathname.endsWith("/" + pathToken);

function Join(): ReactNode {
    if (!matchesUrl) {
        return (
            <>
                <h1>idnet</h1>
                <p>This page does not match its url — open the join link again from the server web ui.</p>
            </>
        );
    }

    const cfgUrl = location.origin + location.pathname + "/config";

    return (
        <>
            <h1>idnet <span className="dim">join a network</span></h1>
            <p>This is a <strong>one-time</strong> join link for a new device: the first import consumes it, and it expires 10 minutes after it was created.</p>
            <MonoBlock variant="link">{location.href}</MonoBlock>
            <a id="open-app" className="act primary" href={"idnet://join?url=" + encodeURIComponent(cfgUrl)}>Open in idnet app</a>
            <a id="download" className="act" href={cfgUrl} download>Download config (.json)</a>
            <CopyButton id="copy" className="act" text={location.href} copiedLabel="copied">Copy link</CopyButton>
            <Text tone="warn" as="p">The link carries this device's private key — keep it to yourself. If it stops working, generate a new one in the server web ui.</Text>
        </>
    );
}

createRoot(document.getElementById("root")!).render(<Join />);
