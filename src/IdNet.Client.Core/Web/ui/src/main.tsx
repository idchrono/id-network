import "@shared/responsive/responsive.css"; // first: the shared zones load before App's CSS (LogConsole.css) and style.css, so app rules win on equal specificity
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import App from "./App";
import "./style.css";

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
