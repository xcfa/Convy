import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";

// Convy serves the built UI from src/Convy/wwwroot. In development `npm run dev` proxies
// the API and the sign-in endpoints to Convy running on its launchSettings port.
// `npm run dev:mock` (mode "mock") needs no Convy: src/mocks answers in the browser.
const convy = process.env.CONVY_URL ?? "http://localhost:5174";

export default defineConfig(({ mode }) => ({
  plugins: [react()],
  // Only the worker script of the fake backend is there; the built UI must not contain it.
  publicDir: mode === "mock" ? "mocks-public" : false,
  build: {
    outDir: "../src/Convy/wwwroot",
    emptyOutDir: true,
  },
  server: {
    proxy:
      mode === "mock"
        ? undefined
        : {
            // ws: the sockets of the bot checks (/api/ui/captcha).
            "/api": { target: convy, ws: true },
            "/auth": convy,
            "/signin-oidc": convy,
          },
  },
}));
