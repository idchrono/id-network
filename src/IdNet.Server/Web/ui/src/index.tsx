import "@shared/responsive/responsive.css"; // first: the shared zones load before style.css and App's CSS (LogConsole.css), so app rules win on equal specificity
import { createRoot } from "react-dom/client";
import "./style.css"; // carried over as-is from Web/static — every class name keeps applying unchanged
import App from "./App";
import { AdminProvider } from "./store";

createRoot(document.getElementById("root")!).render(
    <AdminProvider>
        <App />
    </AdminProvider>,
);
