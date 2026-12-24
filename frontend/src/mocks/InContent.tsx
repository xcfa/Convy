import type { ComponentType } from "react";

/** A decorator for the stories of a page: the app's content wrapper, whose padding and width the pages count on. */
export function inContent(Story: ComponentType) {
  return (
    <main className="content">
      <Story />
    </main>
  );
}
