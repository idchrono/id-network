import "@idnet/ui/themes.css"; // first: the token home precedes the shared zones and the app stylesheet, matching the bundle order the apps rendered before (plan #52)
import "@idnet/ui/ui.css"; // then the shared component rules (button/input/.field), still before the app stylesheet so its overrides win (plan #52 task 04)
import "@shared/responsive/responsive.css"; // the shared zones load before style.css and App's CSS (LogConsole.css), so app rules win on equal specificity
import { createRoot } from "react-dom/client";
import "./style.css"; // carried over as-is from Web/static — every class name keeps applying unchanged
import App from "./App";
import { AdminProvider } from "./store";

createRoot(document.getElementById("root")!).render(
    <AdminProvider>
        <App />
    </AdminProvider>,
);
