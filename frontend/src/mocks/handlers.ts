// The fake /api/ui and /auth/logout: every request of src/api.ts, answered from the store. Refusals have the server's
// shape and texts.

import { delay, http, HttpResponse } from "msw";
import type {
  AboutInfo,
  AvailableView,
  DataPage,
  DataTable,
  IndexInput,
  Job,
  Level,
  LogPage,
  SourceSettingsInput,
  UiStatus,
  Webhook,
  WebhookEvent,
  WebhookInput,
  WebhookList,
  WebhookTestResult,
} from "../api";
import { installedExtension, type MockTable } from "./data";
import { addLog, store } from "./store";

const levels: Level[] = ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];
const finished = new Set(["completed", "failed", "processing_failed", "cancelled"]);

const webhookEvents: WebhookEvent[] = ["linked", "job_status", "source_error"];
const webhookFields: Record<WebhookEvent, string[]> = {
  linked: ["hash", "name", "category", "savePath", "targetPath", "size", "state", "tags", "job_id", "provider"],
  job_status: [
    "event", "job_id", "status", "previous_status", "provider", "category", "rule", "title", "instruction", "path",
    "destination", "files", "files_total", "size_bytes", "error", "releases",
  ],
  source_error: ["event", "source", "status", "message"],
};

const testBodies: Record<WebhookEvent, object> = {
  linked: {
    linked: [
      {
        hash: "0123456789abcdef0123456789abcdef01234567",
        name: "Convy test - Glass Season",
        category: "Music",
        targetPath: "/data/media/music/Mira Vale/2021 - Glass Season",
        job_id: "j_0",
        provider: "qbittorrent",
      },
    ],
    errors: [],
  },
  job_status: {
    event: "job_status",
    job_id: "j_0",
    status: "completed",
    previous_status: "placing",
    provider: "qbittorrent",
    title: "Convy test - Glass Season",
    path: "/data/media/music/Mira Vale/2021 - Glass Season",
  },
  source_error: {
    event: "source_error",
    source: "prowlarr:1",
    status: "auth_failed",
    message: "Convy test: the indexer rejected the API key.",
  },
};

function refuse(error: string, status = 400) {
  return HttpResponse.json({ error }, { status });
}

const done = () => new HttpResponse(null, { status: 200 });

function removeWhere<T>(list: T[], match: (item: T) => boolean): boolean {
  const index = list.findIndex(match);
  if (index >= 0) list.splice(index, 1);
  return index >= 0;
}

function webhookProblem(input: WebhookInput): string | null {
  const problems: string[] = [];
  if (!/^https?:\/\/[^/]/i.test(input.url)) problems.push("url must be an absolute http(s) address.");
  input.params.forEach((p, i) => {
    if (!p.name || !p.value) problems.push(`Parameter ${i + 1} needs a name and a field.`);
  });
  input.headers.forEach((h, i) => {
    if (!h.name) problems.push(`Header ${i + 1} needs a name.`);
  });
  return problems.length > 0 ? problems.join(" ") : null;
}

/** As the server stores and shows a webhook: the header values stay hidden. */
function savedWebhook(id: number, input: WebhookInput): Webhook {
  return {
    ...input,
    id,
    file_index: null,
    source: "ui",
    events: input.events.length > 0 ? input.events : ["linked"],
    headers: input.headers.map((h) => ({ name: h.name, value: null })),
  };
}

function rowsOf(table: MockTable): unknown[][] {
  return typeof table.rows === "function" ? table.rows(store.data) : table.rows;
}

function compare(a: unknown, b: unknown): number {
  if (typeof a === "number" && typeof b === "number") return a - b;
  return String(a ?? "").localeCompare(String(b ?? ""));
}

/** A failing endpoint, for the error stories. Stays in force: the pages poll. */
export function failing(path: string, error: string, status = 500) {
  return http.get(path, () => refuse(error, status));
}

/** An endpoint that never answers, for the loading stories. */
export function pending(path: string) {
  return http.get(path, async () => {
    await delay("infinite");
    return done();
  });
}

export const httpHandlers = [
  http.get("/api/ui/me", () => HttpResponse.json(store.data.user)),

  // Back to the page itself, never to /auth: "/" on the dev server, the story's own frame in Storybook.
  http.post("/auth/logout", () => HttpResponse.json({ redirect: window.location.pathname + window.location.search })),

  http.get("/api/ui/status", () => {
    const { status, jobs } = store.data;
    const counts: Record<string, number> = {};
    for (const job of jobs) counts[job.status] = (counts[job.status] ?? 0) + 1;
    return HttpResponse.json<UiStatus>({ ...status, now: new Date().toISOString(), jobs: counts });
  }),

  http.post("/api/ui/sync", () => {
    const { status } = store.data;
    const now = new Date().toISOString();
    status.sync = { ...status.sync, last_started_at: now, last_finished_at: now, last_error: null };
    status.downloaders = status.downloaders.map((d) => (d.ok ? { ...d, last_sync_at: now } : d));
    addLog("Information", "Convy.Services.SyncService", "Sync cycle asked for in the web UI finished: nothing new");
    return new HttpResponse(null, { status: 202 });
  }),

  http.get("/api/ui/jobs", ({ request }) => {
    const query = new URL(request.url).searchParams;
    const status = query.get("status");
    const jobs = store.data.jobs.filter((j) => !status || j.status === status);
    return HttpResponse.json<{ jobs: Job[] }>({ jobs: jobs.slice(0, Number(query.get("limit") ?? 20)) });
  }),

  http.post("/api/ui/jobs/:id/cancel", ({ params }) => {
    const id = String(params.id);
    const job = store.data.jobs.find((j) => j.job_id === id);
    if (!job) return refuse(`Job ${id} does not exist.`);
    if (finished.has(job.status)) return refuse(`Job ${id} is already ${job.status}.`);
    const wasPostProcessing = job.status === "handed_off" || job.status === "processing";
    job.status = "cancelled";
    job.speed_bytes_per_sec = null;
    for (const release of job.releases ?? []) {
      if (!finished.has(release.status)) release.status = "cancelled";
    }
    addLog("Information", "Convy.Services.Jobs.JobService", "Job cancelled in the web UI", id);
    return HttpResponse.json({
      job_id: id,
      status: job.status,
      note: wasPostProcessing
        ? "Post-processing was cancelled and the staging folder was cleaned up; the seeding download was left untouched."
        : "The download was stopped; downloaded data and created links are kept.",
    });
  }),

  http.get("/api/ui/logs", ({ request }) => {
    const query = new URL(request.url).searchParams;
    const after = Number(query.get("after") ?? 0);
    const level = levels.indexOf((query.get("level") as Level | null) ?? "Information");
    const text = (query.get("q") ?? "").toLowerCase();
    const job = query.get("job");
    const { logs } = store.data;
    const entries = logs.filter(
      (e) =>
        e.seq > after &&
        levels.indexOf(e.level) >= level &&
        (!job || e.job_id === job) &&
        (!text ||
          e.job_id === text ||
          [e.message, e.category, e.exception].some((part) => part?.toLowerCase().includes(text))),
    );
    return HttpResponse.json<LogPage>({
      entries: entries.slice(-Number(query.get("limit") ?? 500)),
      last_seq: logs.at(-1)?.seq ?? 0,
    });
  }),

  http.get("/api/ui/data", () =>
    HttpResponse.json<DataTable[]>(store.data.tables.map((t) => ({ name: t.name, columns: t.columns, rows: rowsOf(t).length }))),
  ),

  http.get("/api/ui/data/:table", ({ params, request }) => {
    const name = String(params.table);
    const table = store.data.tables.find((t) => t.name === name);
    if (!table) return refuse(`Unknown table '${name}'.`);

    const query = new URL(request.url).searchParams;
    const text = (query.get("q") ?? "").toLowerCase();
    const sort = query.get("sort");
    const offset = Number(query.get("offset") ?? 0);
    const limit = Number(query.get("limit") ?? 50);

    let rows = rowsOf(table).filter(
      (row) =>
        !text ||
        table.columns.some((c, i) => (c.kind === "text" || c.kind === "time") && String(row[i] ?? "").toLowerCase().includes(text)),
    );
    if (sort) {
      const column = table.columns.findIndex((c) => c.name === sort);
      if (column < 0) return refuse(`Unknown column '${sort}' in table '${name}'.`);
      const direction = query.get("desc") === "true" ? -1 : 1;
      rows = [...rows].sort((a, b) => direction * compare(a[column], b[column]));
    }
    return HttpResponse.json<DataPage>({
      table: name,
      columns: table.columns,
      rows: rows.slice(offset, offset + limit),
      total: rows.length,
      offset,
      limit,
    });
  }),

  http.get("/api/ui/webhooks", () =>
    HttpResponse.json<WebhookList>({
      webhooks: store.data.webhooks,
      events: webhookEvents,
      fields: webhookFields,
      rules: store.data.rules.rules.flatMap((r) => r.name ?? []),
    }),
  ),

  http.post("/api/ui/webhooks", async ({ request }) => {
    const input = (await request.json()) as WebhookInput;
    const problem = webhookProblem(input);
    if (problem) return refuse(problem);
    const { webhooks, webhookCreatedAt } = store.data;
    const id = Math.max(0, ...webhooks.map((w) => w.id ?? 0)) + 1;
    const webhook = savedWebhook(id, input);
    webhooks.push(webhook);
    webhookCreatedAt[id] = new Date().toISOString();
    return HttpResponse.json(webhook);
  }),

  http.post("/api/ui/webhooks/test", async ({ request }) => {
    const { webhook, event } = (await request.json()) as { webhook: WebhookInput; event: WebhookEvent };
    const problem = webhookProblem(webhook);
    if (problem) return refuse(problem);
    return HttpResponse.json<WebhookTestResult>({
      ok: true,
      status_code: 200,
      duration_ms: 84,
      url: webhook.url,
      request_body: JSON.stringify(testBodies[event]),
      response_body: JSON.stringify({ received: true }),
      error: null,
    });
  }),

  http.put("/api/ui/webhooks/:id", async ({ params, request }) => {
    const input = (await request.json()) as WebhookInput;
    const { webhooks } = store.data;
    const index = webhooks.findIndex((w) => w.id === Number(params.id));
    if (index < 0) return refuse(`Webhook ${params.id} does not exist.`);
    const problem = webhookProblem(input);
    if (problem) return refuse(problem);
    webhooks[index] = savedWebhook(Number(params.id), input);
    return HttpResponse.json(webhooks[index]);
  }),

  http.delete("/api/ui/webhooks/:id", ({ params }) =>
    removeWhere(store.data.webhooks, (w) => w.id === Number(params.id)) ? done() : refuse(`Webhook ${params.id} does not exist.`),
  ),

  http.get("/api/ui/rules", () => HttpResponse.json(store.data.rules)),

  http.get("/api/ui/about", () => HttpResponse.json<AboutInfo>({ ...store.data.about, now: new Date().toISOString() })),

  http.get("/api/ui/sources", () => HttpResponse.json(store.data.sources)),

  http.get("/api/ui/sources/available", () => {
    const { available, sources } = store.data;
    const listed = available.filter((e) => sources.indexes.some((i) => i.url === e.index));
    return HttpResponse.json<AvailableView>({
      extensions: listed.map((e) => {
        const installed = sources.extensions.find((x) => x.package === e.package)?.version ?? null;
        return { ...e, installed, update: installed !== null && installed !== e.version };
      }),
      errors: [],
    });
  }),

  http.post("/api/ui/sources/install", async ({ request }) => {
    const input = (await request.json()) as { index: string; package: string };
    const { available, sources } = store.data;
    const offered = available.find((e) => e.index === input.index && e.package === input.package);
    if (!offered) return refuse(`The index has no package ${input.package} for Convy.`);
    if (offered.incompatible) return refuse(offered.incompatible);
    const present = sources.extensions.find((e) => e.package === offered.package);
    if (present) {
      // An update keeps the sources and their settings.
      present.version = offered.version;
      return HttpResponse.json(present);
    }
    const installed = installedExtension(offered.package, offered.version, `${offered.package}.zip`, offered.sources);
    sources.extensions.push(installed);
    return HttpResponse.json(installed);
  }),

  http.post("/api/ui/sources/upload", async ({ request }) => {
    const file = (await request.formData()).get("file");
    if (!(file instanceof File) || file.size === 0) return refuse("The file is empty.");
    const pkg = file.name.replace(/\.(zip|dll)$/i, "");
    const installed = installedExtension(pkg, "1.0.0", file.name, [{ id: pkg.toLowerCase(), name: pkg }]);
    const { extensions } = store.data.sources;
    removeWhere(extensions, (e) => e.package === pkg);
    extensions.push(installed);
    return HttpResponse.json(installed);
  }),

  http.delete("/api/ui/sources/packages/:package", ({ params }) =>
    removeWhere(store.data.sources.extensions, (e) => e.package === params.package)
      ? done()
      : refuse(`${params.package} is not installed.`),
  ),

  http.delete("/api/ui/sources/problems/:file", ({ params }) =>
    removeWhere(store.data.sources.problems, (p) => p.file === params.file)
      ? done()
      : refuse(`${params.file} is not a package that failed.`),
  ),

  http.put("/api/ui/sources/settings/:id", async ({ params, request }) => {
    const input = (await request.json()) as SourceSettingsInput;
    const units = store.data.sources.extensions.flatMap((e) => e.units);
    const unit = units.find((u) => u.id === params.id);
    const target = unit ?? units.flatMap((u) => u.sources ?? []).find((s) => s.id === params.id);
    if (!target) return refuse(`There is no source ${params.id}.`);
    if (input.timeout_sec !== undefined && !(input.timeout_sec >= 5 && input.timeout_sec <= 3600)) {
      return refuse("The timeout is 5 to 3600 seconds.");
    }

    if (input.enabled !== undefined) {
      target.enabled = input.enabled;
      target.status = input.enabled ? "ok" : "disabled";
      target.message = null;
    }
    if (unit) {
      if (input.proxy !== undefined) unit.proxy = input.proxy || null;
      if (input.timeout_sec !== undefined) unit.timeout_sec = input.timeout_sec;
      for (const setting of unit.settings) {
        const value = input.values?.[setting.key];
        if (value === undefined) continue;
        const hidden = setting.kind === "secret" || setting.kind === "cookies";
        setting.set = value !== "";
        setting.value = hidden || value === "" ? null : value;
      }
    }
    return done();
  }),

  http.post("/api/ui/sources/login/:id", async ({ params, request }) => {
    const { fields } = (await request.json()) as { fields: Record<string, string> };
    const unit = store.data.sources.extensions.flatMap((e) => e.units).find((u) => u.id === params.id);
    if (!unit) return refuse(`There is no site ${params.id}.`);
    if (!unit.login) return refuse(`${unit.name} has no sign-in.`);
    if (unit.login.fields.some((f) => !fields[f.key])) return refuse("The site refused the user name or the password.");
    for (const setting of unit.settings) {
      if (setting.kind === "cookies") setting.set = true;
    }
    return done();
  }),

  http.post("/api/ui/sources/indexes", async ({ request }) => {
    const input = (await request.json()) as IndexInput;
    const { indexes } = store.data.sources;
    if (!/^https?:\/\/[^/]/i.test(input.url)) return refuse("The index is an http(s) address of an index.json.");
    if (indexes.some((i) => i.url === input.url)) return refuse(`${input.url} is already there.`);
    indexes.push({ url: input.url, source: "ui", auth: input.token ? "bearer" : input.username ? "basic" : "none" });
    return done();
  }),

  http.delete("/api/ui/sources/indexes", ({ request }) => {
    const url = new URL(request.url).searchParams.get("url");
    return removeWhere(store.data.sources.indexes, (i) => i.url === url && i.source === "ui")
      ? done()
      : refuse(`${url} was not added here; an index of configuration.yml is removed there.`);
  }),
];
