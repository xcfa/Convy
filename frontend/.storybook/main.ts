import type { StorybookConfig } from "@storybook/react-vite";

const config: StorybookConfig = {
  framework: "@storybook/react-vite",
  stories: ["../src/**/*.stories.tsx"],
  // The worker script of the fake backend, for the dev server and for the static build.
  staticDirs: ["../mocks-public"],
  core: { disableTelemetry: true },
  // Without the proxy of vite.config.ts: a running Convy must never answer a story.
  viteFinal: (vite) => ({ ...vite, server: { ...vite.server, proxy: undefined } }),
};

export default config;
