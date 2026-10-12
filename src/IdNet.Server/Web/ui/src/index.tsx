import { createRoot } from "react-dom/client";
import "./style.css"; // carried over as-is from Web/static — every class name keeps applying unchanged
import App from "./App";
import { AdminProvider } from "./store";

createRoot(document.getElementById("root")!).render(
    <AdminProvider>
        <App />
    </AdminProvider>,
);
