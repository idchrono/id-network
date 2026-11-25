import { useEffect, useRef, useState } from "react";
import type { FormEvent, ReactNode } from "react";
import { cx } from "../cx";
import { Button } from "./Button";
import { Card } from "./Card";
import { Input } from "./Input";

// The token gate (#gate from the old index.html) of both web SPAs (plan #66 P6): the card asking for
// the per-run token printed at startup — the client's "Enter the token printed at startup" and the
// server's admin-token variant with the optional TOTP code slot (plan server-web-2fa-totp) are the
// same form. Autofocus mirrors the old showGate()'s setTimeout(focus); the card must stay a real
// <form> for implicit submission (kit Card element="form" — plan #66 P5), and `.gate`/`#gate-error`
// are ui.css rules. The client unmounts the gate while authed; the server keeps it mounted and
// toggles .hidden exactly like vanilla's classList — so the focus effect is keyed on `hidden` and
// re-fires every time the gate comes back, remount or reveal. Hiding the gate is the host's "signed in" (spec #321 item 15):
// the typed token and code are dropped then, so a gate revealed again by logout starts empty instead of offering the previous
// credential to one click on "Sign in". A rejected submit keeps the gate visible, so a retry still keeps what was typed.
export interface TokenGateProps {
  product: string; // the dim word after "idnet" — same product as the app's AppHeader
  subtitle: ReactNode; // the one-line explainer under the title
  error: string; // #gate-error — the host's verbatim message; empty keeps its reserved line
  tokenPlaceholder?: string; // default "token"; the server passes "admin token"
  requireCode?: boolean; // the TOTP slot: a 6-digit numeric one-time-code input beside the token
  hidden?: boolean; // keep mounted, hidden (the server's .hidden toggle); the client just does not mount
  onSubmit: (token: string, code: string) => void; // trimmed; non-empty guaranteed (and a code when requireCode)
}

export function TokenGate({ product, subtitle, error, tokenPlaceholder = "token", requireCode = false, hidden = false, onSubmit }: TokenGateProps) {
  const [token, setToken] = useState("");
  const [code, setCode] = useState("");
  const tokenRef = useRef<HTMLInputElement>(null);

  // exactly the old showGate() focus dance — on mount, and on every reveal while mounted (server)
  useEffect(() => {
    if (hidden) {
      setToken("");
      setCode("");
      return;
    }
    const t = setTimeout(() => tokenRef.current?.focus(), 0);
    return () => clearTimeout(t);
  }, [hidden]);

  // Card's prop surface is a div's (its element="form" swap is deliberate — a plain DOM handler, plan #66 P5),
  // so the submit event is typed on the div; only preventDefault is taken from it.
  const submit = (e: FormEvent<HTMLDivElement>) => {
    e.preventDefault();
    const t = token.trim();
    if (!t) return;
    const c = code.trim();
    if (requireCode && !c) return;
    onSubmit(t, c);
  };

  return (
    <div id="gate" className={cx("gate", hidden && "hidden")}>
      <Card id="gate-form" element="form" onSubmit={submit}>
        <h1>
          idnet <span className="dim">{product}</span>
        </h1>
        <p className="dim">{subtitle}</p>
        <Input
          ref={tokenRef}
          id="token-input"
          aria-label="token"
          type="password"
          placeholder={tokenPlaceholder}
          autoComplete="off"
          value={token}
          onChange={(e) => setToken(e.target.value)}
        />
        {requireCode && (
          /* two-factor server (plan server-web-2fa-totp): the 6-digit authenticator code beside the token */
          <Input
            id="code-input"
            aria-label="authentication code"
            type="text"
            inputMode="numeric"
            autoComplete="one-time-code"
            maxLength={6}
            placeholder="6-digit code"
            value={code}
            onChange={(e) => setCode(e.target.value)}
          />
        )}
        {/* plan #74 glossary sweep: the canonical submit wording is "Sign in" — the gate authenticates, it connects nothing
            (the Connection page's toggle is the connect action). Shared by both SPAs; pinned by the client's glossary-sweep test. */}
        <Button type="submit" variant="primary">
          Sign in
        </Button>
        <p id="gate-error" className="error">
          {error}
        </p>
      </Card>
    </div>
  );
}
