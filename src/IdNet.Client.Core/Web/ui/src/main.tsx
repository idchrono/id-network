import "@idnet/ui/themes.css"; // first: the token home precedes the shared zones and the app stylesheet, matching the bundle order the apps rendered before (plan #52)
import "@idnet/ui/ui.css"; // then the shared component rules (plan #66 P0: base/type, gate, header, table, card/modal, toasts, controls, nav), still before the app stylesheet so its overrides win
import "@idnet/ui/responsive.css"; // then the shared responsive zones (kit since plan #66 P0); they load before App's CSS (LogConsole.css) and style.css, so app rules win on equal specificity
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import App from "./App";
import "./style.css";
import "@idnet/ui/connection.css";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
