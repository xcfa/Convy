import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { App } from "./App";
import "./styles.css";

// `npm run dev:mock`: the fake backend answers from the first request on. Other builds drop this branch.
if (import.meta.env.MODE === "mock") {
  const { startMocks } = await import("./mocks/browser");
  await startMocks();
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
