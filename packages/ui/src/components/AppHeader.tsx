import type { ComponentProps, ReactNode } from "react";
import { Button } from "./Button";
import { ConnState, type ConnStateKind } from "./ConnState";

// The app header of both web SPAs (plan #66 P6): `idnet <dim>product</dim>` left and the right cluster —
// kit ConnState (#conn), the client's version string (#ver) and the "change token" logout (#logout) —
// exactly the markup the client carried in App.tsx and the server carried inline in its App.tsx.
// The differences are props, not copies: the server has no version line, the client's native shell has
// no logout button. Both apps portal the NavBar's compact ☰ menu INTO the header element, so `ref`
// passes through to <header> (React 19 ref-as-prop; the apps hold it in a state-callback ref).
// `header` / `.header-right` / `h1 .dim` are ui.css rules; the logout tooltip is shared copy.
export interface AppHeaderProps extends ComponentProps<"header"> {
  product: string; // the dim word after "idnet": "client" / "mesh control"
  conn?: { kind: ConnStateKind; label?: ReactNode } | null; // omit → no indicator (server before the first call)
  version?: ReactNode; // the client's #ver string; omit → not rendered
  onLogout?: () => void; // omit → no logout button (client native mode)
}

export function AppHeader({ product, conn, version, onLogout, ...rest }: AppHeaderProps) {
  return (
    <header {...rest}>
      <h1>
        idnet <span className="dim">{product}</span>
      </h1>
      <div className="header-right">
        {conn && (
          <ConnState id="conn" kind={conn.kind}>
            {conn.label}
          </ConnState>
        )}
        {version !== undefined && <span id="ver" className="dim">{version}</span>}
        {onLogout && (
          <Button id="logout" variant="ghost" title="forget the token and sign in again" onClick={onLogout}>
            change token
          </Button>
        )}
      </div>
    </header>
  );
}
