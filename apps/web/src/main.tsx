import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import "@/index.css";
import "@/lib/i18n";
import { App } from "@/App";

if ("serviceWorker" in navigator && import.meta.env.PROD) {
  window.addEventListener("load", () => {
    void navigator.serviceWorker.register("/sw.js").catch(() => {
      // ignore service worker registration errors in unsupported contexts
    });
  });
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
