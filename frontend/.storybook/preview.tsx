import type { Preview } from "@storybook/react-vite";
import { resetMocks, startMocks, type MockOptions } from "../src/mocks/browser";
import "../src/styles.css";

const started = startMocks();

const preview: Preview = {
  parameters: { layout: "fullscreen" },
  // Every story starts from the same data, whatever was done in the one before.
  beforeEach: async ({ parameters }) => {
    await started;
    resetMocks(parameters.mock as MockOptions | undefined);
  },
};

export default preview;
