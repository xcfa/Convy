// The fake backend in the browser: a service worker (mocks-public/mockServiceWorker.js) hands the page's requests to
// the handlers here. Used by `npm run dev:mock` (src/main.tsx) and by Storybook (.storybook/preview.tsx).

import type { AnyHandler } from "msw";
import { setupWorker, type StartOptions } from "msw/browser";
import type { MockData } from "./data";
import { httpHandlers } from "./handlers";
import { socketHandlers } from "./sockets";
import { resetStore } from "./store";

const worker = setupWorker(...httpHandlers, ...socketHandlers);

/** What a story changes in the fake backend. */
export interface MockOptions {
  /** Changes the example data the story starts with. */
  data?: (data: MockData) => void;
  /** Handlers that answer before the usual ones. */
  handlers?: AnyHandler[];
}

/** The story parameter `mock`, which .storybook/preview.tsx passes to `resetMocks`. */
export function mock(options: MockOptions): { mock: MockOptions } {
  return { mock: options };
}

/** Convy's own requests must have a handler; the modules, assets and sockets of the dev server pass. */
const onUnhandledFrame: StartOptions["onUnhandledFrame"] = ({ frame, defaults }) => {
  // MSW leaves the data of a frame untyped here: a request of fetch, or a connection of a WebSocket.
  const data = frame.data as { request: Request } | { connection: { client: { url: URL } } };
  const { pathname } = new URL("request" in data ? data.request.url : data.connection.client.url);
  if (/^\/(api|auth)(\/|$)/.test(pathname)) {
    defaults.error();
    throw new Error(`The fake backend has no answer for ${pathname}`);
  }
};

/** Resolves once the worker answers: no request may go out before. */
export async function startMocks(): Promise<void> {
  await worker.start({ quiet: true, onUnhandledFrame });
  // The last page unregisters the worker when it closes. A page that opens at that moment (a reload) can get the old
  // worker back, active but not in control of the page: its requests would go to the dev server. A stop unregisters
  // that worker for good, and the next start installs one that takes control.
  for (let attempt = 0; !navigator.serviceWorker.controller; attempt++) {
    if (attempt === 5) throw new Error("The service worker of the fake backend does not control the page: reload it");
    await worker.stop();
    await worker.start({ quiet: true, onUnhandledFrame });
  }
}

/** Back to the example data and the usual handlers, with a story's changes on top. */
export function resetMocks({ data, handlers = [] }: MockOptions = {}) {
  resetStore(data);
  worker.resetHandlers();
  worker.use(...handlers);
}
