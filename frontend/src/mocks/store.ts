// The state of the fake backend. Actions change it, so the next request sees their result; `resetStore` starts over.

import type { LogEntry } from "../api";
import { createData, type MockData } from "./data";

export const store: { data: MockData } = { data: createData() };

/** Fresh example data, changed by `change` when a story needs another start. */
export function resetStore(change?: (data: MockData) => void) {
  const data = createData();
  change?.(data);
  store.data = data;
}

export function addLog(level: LogEntry["level"], category: string, message: string, jobId: string | null = null) {
  const { logs } = store.data;
  logs.push({
    seq: (logs.at(-1)?.seq ?? 0) + 1,
    time: new Date().toISOString(),
    level,
    category,
    message,
    exception: null,
    job_id: jobId,
    properties: null,
  });
}
