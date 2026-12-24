import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { failing, pending } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { Sources } from "./Sources";

const path = "/api/ui/sources";

const meta = { title: "Pages/Sources", component: Sources, decorators: [inContent] } satisfies Meta<typeof Sources>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pending(path)] }) };

export const Empty: Story = {
  parameters: mock({
    data: (data) => {
      data.sources.extensions = [];
      data.sources.indexes = [];
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The extensions folder cannot be read.")] }) };

export const BrokenPackage: Story = {
  name: "Package that did not load",
  parameters: mock({
    data: (data) => {
      data.sources.problems = [
        { file: "Example.Comics.zip", message: "It is built against API 2.0, which Convy does not provide." },
      ];
    },
  }),
};
