// Client for Convy's UI API (/api/ui). Every request carries the X-Convy-UI header; the
// server refuses state-changing requests without it, which keeps other sites from posting.

export type Level = "Verbose" | "Debug" | "Information" | "Warning" | "Error" | "Fatal";

export interface UiUser {
  name: string | null;
  groups: string[];
  auth: "oidc" | "none";
}

export interface Source {
  id: string;
  name: string;
  protocol: string;
  status: "ok" | "error" | "disabled" | string;
  message: string | null;
}

export interface DownloaderStatus {
  provider: string;
  protocol: string;
  last_sync_at: string | null;
  ok: boolean | null;
  items: number | null;
  processed: number | null;
  error: string | null;
}

export interface UiStatus {
  version: string;
  started_at: string;
  now: string;
  sync: {
    auto_sync: boolean;
    interval_seconds: number;
    running: boolean;
    last_started_at: string | null;
    last_finished_at: string | null;
    last_error: string | null;
  };
  downloaders: DownloaderStatus[];
  /** null until the sources are first listed after a start. */
  sources: Source[] | null;
  storage: { checked_at: string | null; problems: string[]; unchecked: string[] };
  jobs: Record<string, number>;
  mcp_enabled: boolean;
}

export interface Job {
  job_id: string;
  status: string;
  title: string;
  category: string;
  provider: string;
  progress: number | null;
  downloaded_bytes: number | null;
  size_bytes: number | null;
  speed_bytes_per_sec: number | null;
  path: string | null;
  rule: string | null;
  /** Set when the files are handed off for processing: what to do with them. */
  instruction: string | null;
  /** Where handed-off files belong once processed. */
  destination: string | null;
  error: string | null;
  created_at: string;
  /** Present only for a job with several releases. */
  releases?: JobRelease[];
}

export interface JobRelease {
  title: string;
  status: string;
  provider: string;
  progress: number | null;
  size_bytes: number | null;
  path: string | null;
  rule: string | null;
  instruction: string | null;
  destination: string | null;
  error: string | null;
}

export interface LogEntry {
  seq: number;
  time: string;
  level: Level;
  category: string | null;
  message: string;
  exception: string | null;
  /** The job the entry is about, when known. */
  job_id: string | null;
  /** Structured properties of the entry (message template and scopes). */
  properties: Record<string, unknown> | null;
}

export interface LogPage {
  entries: LogEntry[];
  last_seq: number;
}

export type ColumnKind = "text" | "number" | "bool" | "time" | "unix_time" | "blob";

export interface DataColumn {
  name: string;
  kind: ColumnKind;
}

export interface DataTable {
  name: string;
  columns: DataColumn[];
  rows: number;
}

export interface DataPage {
  table: string;
  columns: DataColumn[];
  rows: unknown[][];
  total: number;
  offset: number;
  limit: number;
}

export type WebhookEvent = "linked" | "job_status" | "source_error";

export interface WebhookParam {
  place: "query" | "body";
  name: string;
  value: string;
}

/** A header sent with every request. The server never sends the value back: it is a secret. */
export interface WebhookHeader {
  name: string;
  /** null or empty when saving: keep the value the webhook already has. */
  value: string | null;
}

export interface Webhook {
  /** Set for webhooks created in the UI; null for those from configuration.yml. */
  id: number | null;
  /** Position among the webhooks from configuration.yml; null for those from the UI. */
  file_index: number | null;
  source: "ui" | "file";
  name: string | null;
  url: string;
  events: WebhookEvent[];
  names: string[];
  params: WebhookParam[];
  headers: WebhookHeader[];
  enabled: boolean;
}

export interface WebhookList {
  webhooks: Webhook[];
  events: WebhookEvent[];
  fields: Record<WebhookEvent, string[]>;
  rules: string[];
}

export interface WebhookInput {
  name: string | null;
  url: string;
  events: WebhookEvent[];
  names: string[];
  params: WebhookParam[];
  headers: WebhookHeader[];
  enabled: boolean;
}

/** The webhook a form was opened from, whose hidden header values a test uses. */
export interface WebhookRef {
  id: number | null;
  file_index: number | null;
}

export interface WebhookTestResult {
  ok: boolean;
  status_code: number | null;
  duration_ms: number;
  url: string;
  request_body: string;
  response_body: string | null;
  error: string | null;
}

export interface Rule {
  name: string | null;
  condition: string;
  path: string;
  /** Jobs this rule matches are handed off for processing with this instruction. */
  instruction: string | null;
  properties: string[];
  /** Empty condition: the rule matches every item. */
  matches_everything: boolean;
  /** An earlier rule matches everything, so this one is never used. */
  unreachable: boolean;
}

export interface RulesView {
  path: string;
  exists: boolean;
  text: string | null;
  version: number;
  rules: Rule[];
  error: string | null;
  error_at: string | null;
}

export interface AboutPath {
  name: string;
  path: string | null;
  exists: boolean | null;
}

export interface AboutSetting {
  key: string;
  value: string | null;
  source: string;
  hidden: boolean;
}

export interface AboutSourceCategory {
  id: string;
  position: number;
  listed: boolean;
}

export interface AboutSearchSource {
  id: string;
  name: string;
  protocol: string;
  status: string;
  message: string | null;
  timeout_sec: number;
  downloader: string | null;
  categories: AboutSourceCategory[];
}

export interface AboutProxy {
  http: string | null;
  https: string | null;
  no_proxy: string | null;
  /** NO_PROXY entries .NET ignores (*.domain, *, CIDR ranges). */
  no_proxy_ignored: string[];
}

export interface AboutInfo {
  version: string;
  informational_version: string;
  commit: string | null;
  runtime: string;
  os: string;
  architecture: string;
  environment: string;
  content_root: string;
  started_at: string;
  now: string;
  ui_auth: "oidc" | "none" | "off";
  mcp_enabled: boolean;
  downloaders: string[];
  proxy: AboutProxy;
  paths: AboutPath[];
  /** null until the sources are first listed after a start. */
  search_sources: AboutSearchSource[] | null;
  search_warnings: string[];
  configuration_sources: AboutPath[];
  settings: AboutSetting[];
}

export interface SourceSetting {
  key: string;
  label: string;
  kind: "text" | "secret" | "flag" | "number" | "choice" | "cookies" | "url";
  description: string | null;
  options: string[];
  default: string | null;
  /** Never sent for a secret or cookies; `set` tells whether one is saved. */
  value: string | null;
  set: boolean;
}

export interface ListedSource {
  id: string;
  name: string;
  kind: string;
  enabled: boolean;
  status: string;
  message: string | null;
}

export interface SourceUnit {
  id: string;
  name: string;
  /** gallery (a site), torrent, soulseek, files, or provider (its sources in `sources`). */
  kind: "gallery" | "torrent" | "soulseek" | "files" | "provider";
  enabled: boolean;
  status: string;
  message: string | null;
  proxy: string | null;
  timeout_sec: number;
  domains: string[];
  nsfw: boolean;
  settings: SourceSetting[];
  login: { description: string | null; fields: SourceSetting[] } | null;
  sources: ListedSource[] | null;
}

export interface InstalledExtension {
  package: string;
  version: string;
  file: string;
  api: string;
  convy_api: string | null;
  units: SourceUnit[];
}

export interface SourcesView {
  path: string;
  extensions: InstalledExtension[];
  problems: { file: string; message: string }[];
  indexes: { url: string; source: "file" | "ui"; auth: "none" | "basic" | "bearer" }[];
}

export interface AvailableExtension {
  index: string;
  package: string;
  name: string;
  version: string;
  nsfw: boolean;
  languages: string[];
  sources: { id: string; name: string }[];
  incompatible: string | null;
  installed: string | null;
  update: boolean;
}

export interface AvailableView {
  extensions: AvailableExtension[];
  errors: { index: string; message: string }[];
}

export interface SourceSettingsInput {
  enabled?: boolean;
  proxy?: string;
  timeout_sec?: number;
  /** Only what changed; "" clears a value. */
  values?: Record<string, string>;
}

export interface IndexInput {
  url: string;
  username?: string;
  password?: string;
  token?: string;
}

export class ApiError extends Error {
  readonly status: number;

  constructor(status: number, message: string) {
    super(message);
    this.status = status;
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(path, {
    credentials: "same-origin",
    ...init,
    headers: { Accept: "application/json", "X-Convy-UI": "1", ...init?.headers },
  });

  if (response.status === 401) {
    // The session ended; sign in again and come back.
    window.location.assign("/auth/login");
    throw new ApiError(401, "Signing in again…");
  }

  if (!response.ok) {
    let message = `${response.status} ${response.statusText}`;
    try {
      const body = await response.json();
      const detail =
        (typeof body?.detail === "string" && body.detail) ||
        (typeof body?.title === "string" && body.title) ||
        (typeof body?.error === "string" && body.error);
      if (detail) message = detail;
    } catch {
      // Not JSON; keep the status line.
    }
    throw new ApiError(response.status, message);
  }

  // Some answers (202, 204, an action without a result) have no body.
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

function json(method: string, body: unknown): RequestInit {
  return { method, body: JSON.stringify(body), headers: { "Content-Type": "application/json" } };
}

function query(params: Record<string, string | number | boolean | null | undefined>): string {
  const search = new URLSearchParams();
  for (const [key, value] of Object.entries(params)) {
    if (value !== null && value !== undefined && value !== "") search.set(key, String(value));
  }
  const text = search.toString();
  return text ? `?${text}` : "";
}

export const api = {
  me: () => request<UiUser>("/api/ui/me"),
  status: () => request<UiStatus>("/api/ui/status"),
  logs: (after: number, level: Level, q: string, job: string, limit = 500) =>
    request<LogPage>(`/api/ui/logs${query({ after, level, q, job, limit })}`),
  jobs: (status: string, limit = 200) => request<{ jobs: Job[] }>(`/api/ui/jobs${query({ status, limit })}`),
  cancelJob: (jobId: string) =>
    request<{ job_id: string; status: string; note: string }>(`/api/ui/jobs/${encodeURIComponent(jobId)}/cancel`, {
      method: "POST",
    }),
  sync: () => request<void>("/api/ui/sync", { method: "POST" }),
  tables: () => request<DataTable[]>("/api/ui/data"),
  table: (name: string, q: string, sort: string | null, desc: boolean, offset: number, limit: number) =>
    request<DataPage>(`/api/ui/data/${encodeURIComponent(name)}${query({ q, sort, desc, offset, limit })}`),
  signOut: () => request<{ redirect: string }>("/auth/logout", { method: "POST" }),
  webhooks: () => request<WebhookList>("/api/ui/webhooks"),
  createWebhook: (input: WebhookInput) => request<Webhook>("/api/ui/webhooks", json("POST", input)),
  updateWebhook: (id: number, input: WebhookInput) => request<Webhook>(`/api/ui/webhooks/${id}`, json("PUT", input)),
  deleteWebhook: (id: number) => request<void>(`/api/ui/webhooks/${id}`, { method: "DELETE" }),
  testWebhook: (webhook: WebhookInput, event: WebhookEvent, opened: WebhookRef) =>
    request<WebhookTestResult>("/api/ui/webhooks/test", json("POST", { webhook, event, ...opened })),
  rules: () => request<RulesView>("/api/ui/rules"),
  about: () => request<AboutInfo>("/api/ui/about"),
  sources: () => request<SourcesView>("/api/ui/sources"),
  availableSources: (fresh = false) => request<AvailableView>(`/api/ui/sources/available${query({ fresh })}`),
  installSource: (index: string, pkg: string) =>
    request<InstalledExtension>("/api/ui/sources/install", json("POST", { index, package: pkg })),
  uploadSource: (file: File) => {
    const form = new FormData();
    form.append("file", file);
    return request<InstalledExtension>("/api/ui/sources/upload", { method: "POST", body: form });
  },
  removeSource: (pkg: string) => request<void>(`/api/ui/sources/packages/${encodeURIComponent(pkg)}`, { method: "DELETE" }),
  removeBrokenSource: (file: string) => request<void>(`/api/ui/sources/problems/${encodeURIComponent(file)}`, { method: "DELETE" }),
  saveSourceSettings: (id: string, input: SourceSettingsInput) =>
    request<void>(`/api/ui/sources/settings/${encodeURIComponent(id)}`, json("PUT", input)),
  signInSource: (id: string, fields: Record<string, string>) =>
    request<void>(`/api/ui/sources/login/${encodeURIComponent(id)}`, json("POST", { fields })),
  addSourceIndex: (input: IndexInput) => request<void>("/api/ui/sources/indexes", json("POST", input)),
  removeSourceIndex: (url: string) => request<void>(`/api/ui/sources/indexes${query({ url })}`, { method: "DELETE" }),
};
