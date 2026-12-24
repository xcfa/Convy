import type { Meta, StoryObj } from "@storybook/react-vite";
import { mock } from "../mocks/browser";
import { secondsAgo } from "../mocks/data";
import { failing, pending } from "../mocks/handlers";
import { inContent } from "../mocks/InContent";
import { Rules } from "./Rules";

const path = "/api/ui/rules";

const meta = { title: "Pages/Rules", component: Rules, decorators: [inContent] } satisfies Meta<typeof Rules>;

export default meta;
type Story = StoryObj<typeof meta>;

export const Filled: Story = {};

export const Loading: Story = { parameters: mock({ handlers: [pending(path)] }) };

export const Empty: Story = {
  parameters: mock({
    data: (data) => {
      data.rules = { ...data.rules, exists: false, text: null, version: 0, rules: [] };
    },
  }),
};

export const Error: Story = { parameters: mock({ handlers: [failing(path, "The rules file cannot be read.")] }) };

export const UnreachableRule: Story = {
  name: "Unreachable rule",
  parameters: mock({
    data: (data) => {
      const { rules } = data;
      const last = rules.rules.length - 1;
      rules.rules[last] = { ...rules.rules[last], unreachable: true };
      rules.rules.splice(last, 0, {
        name: "everything-else",
        condition: "",
        path: "/data/media/other",
        instruction: null,
        properties: [],
        matches_everything: true,
        unreachable: false,
      });
      rules.text = rules.text!.replace(
        "- name: soulseek-other",
        '- name: everything-else\n  condition: ""\n  path: /data/media/other\n\n- name: soulseek-other',
      );
    },
  }),
};

export const BrokenFile: Story = {
  name: "Broken file",
  parameters: mock({
    data: (data) => {
      data.rules.text = data.rules.text!.replace("&& Size >", "&& Sise >");
      data.rules.error = "Rule #1 ('Category == Movies && Sise > 1073741824'): Unknown property 'Sise'.";
      data.rules.error_at = secondsAgo(90);
    },
  }),
};
