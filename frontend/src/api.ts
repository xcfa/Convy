// Client for Convy's UI API (/api/ui). DTO shapes are derived from the OpenAPI-generated
// `src/api.generated.ts` (`npm run generate:api`); every request carries the X-Convy-UI header
// so other sites cannot trigger state-changing actions.

import type { components } from "./api.generated";

type Schemas = components["schemas"];

export type Level = Schemas["LogSeverity"];

export type UiUser = Omit<Schemas["UiUser"], "auth"> & {
  auth: "oidc" | "none";
};

export type Source = Schemas["SourceDto"];

export type DownloaderStatus = Schemas["UiDownloaderStatus"];

export type UiStatus = Schemas["UiStatus"];

export type JobRelease = Schemas["JobReleaseDto"];

export type Job = Omit<Schemas["JobDto"], "releases"> & {
  /** Present only for a job with several releases. */
  releases?: JobRelease[];
};

export type LogEntry = Omit<Schemas["LogEntry"], "job_id" | "properties"> & {
  /** The job the entry is about, when known. */
  job_id: string | null;
  /** Structured properties of the entry (message template and scopes). */
  properties: Record<string, unknown> | null;
};

export type LogPage = Omit<Schemas["LogPage"], "entries"> & {
  entries: LogEntry[];
};

export type ColumnKind = "text" | "number" | "bool" | "time" | "unix_time" | "blob";

export type DataColumn = Omit<Schemas["DataColumnInfo"], "kind"> & {
  kind: ColumnKind;
};

export type DataTable = Omit<Schemas["DataTableInfo"], "columns"> & {
  columns: DataColumn[];
};

export type DataPage = Omit<Schemas["DataPage"], "columns"> & {
  columns: DataColumn[];
};

export type WebhookEvent = "linked" | "job_status" | "source_error";

export type WebhookParam = Omit<Schemas["WebhookParamDto"], "place"> & {
  place: "query" | "body";
};

/** A header sent with every request. The server never sends the value back: it is a secret. */
export type WebhookHeader = Schemas["WebhookHeaderDto"];

export type Webhook = Omit<Schemas["WebhookDto"], "source" | "events" | "params"> & {
  source: "ui" | "file";
  events: WebhookEvent[];
  params: WebhookParam[];
};

export type WebhookList = Omit<Schemas["WebhookListResponse"], "webhooks" | "events" | "fields"> & {
  webhooks: Webhook[];
  events: WebhookEvent[];
  fields: Record<WebhookEvent, string[]>;
};

export type WebhookInput = Omit<
  Required<Schemas["WebhookInput"]>,
  "url" | "events" | "names" | "params" | "headers"
> & {
  url: string;
  events: WebhookEvent[];
  names: string[];
  params: WebhookParam[];
  headers: WebhookHeader[];
};

/** The webhook a form was opened from, whose hidden header values a test uses. */
export type WebhookRef = Pick<Webhook, "id" | "file_index">;

export type WebhookTestResult = Schemas["WebhookTestResult"];

export type Rule = Schemas["RuleDto"];

export type RulesView = Schemas["RulesView"];

export type AboutPath = Schemas["ConfigurationSourceInfo"];

export type AboutSetting = Schemas["SettingDto"];

export type AboutSourceCategory = Schemas["AboutSourceCategory"];

export type AboutSearchSource = Schemas["AboutSearchSource"];

export type AboutProxy = Schemas["AboutProxy"];

export type AboutInfo = Omit<Schemas["AboutInfo"], "ui_auth"> & {
  ui_auth: "oidc" | "none" | "off";
};

export type SourceSetting = Omit<Schemas["SourceSettingDto"], "kind"> & {
  kind: "text" | "secret" | "flag" | "number" | "choice" | "cookies" | "url";
};

export type ListedSource = Schemas["ListedSourceDto"];

export type SourceUnit = Omit<Schemas["UnitDto"], "kind" | "settings" | "login"> & {
  /** gallery (a site), torrent, soulseek, files, or provider (its sources in `sources`). */
  kind: "gallery" | "torrent" | "soulseek" | "files" | "provider";
  settings: SourceSetting[];
  login: (Omit<NonNullable<Schemas["UnitDto"]["login"]>, "fields"> & { fields: SourceSetting[] }) | null;
};

export type InstalledExtension = Omit<Schemas["InstalledExtensionDto"], "units"> & {
  units: SourceUnit[];
};

export type SourcesView = Omit<Schemas["SourcesView"], "extensions" | "indexes"> & {
  extensions: InstalledExtension[];
  indexes: (Omit<Schemas["IndexDto"], "source" | "auth"> & {
    source: "file" | "ui";
    auth: "none" | "basic" | "bearer";
  })[];
};

export type AvailableExtension = Schemas["AvailableExtensionDto"];

export type AvailableView = Schemas["AvailableView"];

export type SourceSettingsInput = {
  [K in keyof Schemas["SourceSettingsInput"]]?: Exclude<Schemas["SourceSettingsInput"][K], null>;
};

export type IndexInput = { url: string } & {
  [K in Exclude<keyof Schemas["IndexInput"], "url">]?: Exclude<Schemas["IndexInput"][K], null>;
};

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
  statusStreamUrl: () => "/api/ui/status/stream",
  logs: (after: number, level: Level, q: string, job: string, limit = 500) =>
    request<LogPage>(`/api/ui/logs${query({ after, level, q, job, limit })}`),
  logsStreamUrl: (after: number, level: Level, q: string, job: string, limit = 500) =>
    `/api/ui/logs/stream${query({ after, level, q, job, limit })}`,
  jobs: (status: string, limit = 200) => request<{ jobs: Job[] }>(`/api/ui/jobs${query({ status, limit })}`),
  cancelJob: (jobId: string) =>
    request<Schemas["CancelJobResponse"]>(`/api/ui/jobs/${encodeURIComponent(jobId)}/cancel`, {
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
