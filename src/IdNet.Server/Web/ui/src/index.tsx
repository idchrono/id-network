import "@idnet/ui/themes.css"; // first: the token home precedes the shared zones and the app stylesheet, matching the bundle order the apps rendered before (plan #52)
import "@idnet/ui/ui.css"; // then the shared component rules (plan #66 P0: base/type, gate, header, table, card/modal, toasts, controls, nav), still before the app stylesheet so its overrides win
import "@idnet/ui/responsive.css"; // then the shared responsive zones (kit since plan #66 P0)
import { createRoot } from "react-dom/client";
import App from "./App";
import { AdminProvider } from "./store";
import "./style.css"; // carried over as-is from Web/static — every class name keeps applying unchanged;
// listed AFTER App's subtree so the bundle CSS order stays themes → ui → responsive → LogConsole.css → style.css (plan #66 P0)

createRoot(document.getElementById("root")!).render(
    <AdminProvider>
        <App />
    </AdminProvider>,
);
