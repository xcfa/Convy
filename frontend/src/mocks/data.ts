// Example data of the fake backend, typed with the client's own interfaces: a change of the API breaks the type check
// here. All names and addresses are invented; times are relative to the moment the data is created.

import type {
  AboutInfo,
  AvailableExtension,
  DataColumn,
  InstalledExtension,
  Job,
  LogEntry,
  RulesView,
  SourceSetting,
  SourcesView,
  SourceUnit,
  UiStatus,
  UiUser,
  Webhook,
} from "../api";
import type { ChallengeOffer } from "../challenges/protocol";

/**
 * Only the example data has this value (a group of the signed-in user): after `npm run build`, finding it in
 * src/Convy/wwwroot means the fake backend got into the production build.
 */
const MARKER = "convy-example-data";

export interface MockTable {
  name: string;
  columns: DataColumn[];
  /**
   * Newest first, as the server sends them without a sort. A function works them out per request, for a table whose
   * content another page changes.
   */
  rows: unknown[][] | ((data: MockData) => unknown[][]);
}

/** Everything the fake backend answers from. Counts and the server's clock are worked out per request. */
export interface MockData {
  user: UiUser;
  status: Omit<UiStatus, "now" | "jobs">;
  jobs: Job[];
  logs: LogEntry[];
  tables: MockTable[];
  webhooks: Webhook[];
  /** By webhook id: only the database table shows it, the API does not. */
  webhookCreatedAt: Record<number, string>;
  rules: RulesView;
  about: Omit<AboutInfo, "now">;
  sources: SourcesView;
  /** What the indexes offer; `installed` and `update` follow from the installed packages. */
  available: Omit<AvailableExtension, "installed" | "update">[];
  botCheck: {
    /** Offer the tab a check as soon as it connects. */
    offered: boolean;
    /** How the page of a check behaves: "unavailable" means Convy cannot reach the service of checks. */
    screen: "live" | "waiting" | "failed" | "unavailable";
  };
}

const minute = 60;
const hour = 60 * minute;
const day = 24 * hour;
const mb = 1024 ** 2;
const gb = 1024 ** 3;

export const indexUrl = "https://extensions.example.com/index.json";

export function secondsAgo(seconds: number): string {
  return new Date(Date.now() - seconds * 1000).toISOString();
}

export function createData(): MockData {
  return {
    user: { name: "Robin Example", groups: ["media", MARKER], auth: "oidc" },
    status: createStatus(),
    jobs: createJobs(),
    logs: createLogs(),
    tables: createTables(),
    webhooks: createWebhooks(),
    webhookCreatedAt: { 1: secondsAgo(30 * day), 2: secondsAgo(9 * day) },
    rules: createRules(),
    about: createAbout(),
    sources: createSources(),
    available: createAvailable(),
    botCheck: { offered: false, screen: "live" },
  };
}

function createStatus(): MockData["status"] {
  return {
    version: "1.8.0",
    started_at: secondsAgo(3 * day + 4 * hour),
    sync: {
      auto_sync: true,
      interval_seconds: 60,
      running: false,
      last_started_at: secondsAgo(42),
      last_finished_at: secondsAgo(40),
      last_error: null,
    },
    downloaders: [
      { provider: "qbittorrent", protocol: "torrent", last_sync_at: secondsAgo(41), ok: true, items: 128, processed: 121, error: null },
      { provider: "slskd", protocol: "soulseek", last_sync_at: secondsAgo(40), ok: true, items: 14, processed: 14, error: null },
      { provider: "opds", protocol: "http", last_sync_at: null, ok: null, items: null, processed: null, error: null },
    ],
    sources: [
      { id: "prowlarr-1", name: "Open Tracker", protocol: "torrent", status: "ok", message: null },
      { id: "prowlarr-2", name: "Archive Tracker", protocol: "torrent", status: "error", message: "The indexer rejected the API key." },
      { id: "slskd", name: "Soulseek", protocol: "soulseek", status: "ok", message: null },
      { id: "library", name: "Example Library", protocol: "http", status: "disabled", message: null },
    ],
    storage: { checked_at: secondsAgo(2 * hour), problems: [], unchecked: [] },
    mcp_enabled: true,
  };
}

function job(change: Pick<Job, "job_id" | "status" | "title" | "category" | "provider" | "created_at"> & Partial<Job>): Job {
  return {
    progress: null,
    downloaded_bytes: null,
    size_bytes: null,
    speed_bytes_per_sec: null,
    path: null,
    rule: null,
    instruction: null,
    destination: null,
    error: null,
    ...change,
  };
}

function createJobs(): Job[] {
  return [
    job({
      job_id: "j_48",
      status: "queued",
      title: "The Quiet Harbor (2024) 2160p WEB-DL",
      category: "movies",
      provider: "qbittorrent",
      progress: 0,
      downloaded_bytes: 0,
      size_bytes: 18.4 * gb,
      created_at: secondsAgo(2 * minute),
    }),
    job({
      job_id: "j_47",
      status: "downloading",
      title: "Paper Lanterns - Season 1 (1080p)",
      category: "tv",
      provider: "qbittorrent",
      progress: 0.42,
      downloaded_bytes: 5.2 * gb,
      size_bytes: 12.4 * gb,
      speed_bytes_per_sec: 11.7 * mb,
      created_at: secondsAgo(18 * minute),
    }),
    job({
      job_id: "j_46",
      status: "downloading",
      title: "Northern Lights Quartet - Discography",
      category: "music",
      provider: "slskd",
      progress: 0.67,
      downloaded_bytes: 1.4 * gb,
      size_bytes: 2.1 * gb,
      speed_bytes_per_sec: 2.3 * mb,
      created_at: secondsAgo(55 * minute),
      releases: [
        {
          title: "Northern Lights Quartet - First Snow (2015) [FLAC]",
          status: "completed",
          provider: "slskd",
          progress: 1,
          size_bytes: 0.7 * gb,
          path: "/data/media/music/Northern Lights Quartet/2015 - First Snow",
          rule: "music",
          instruction: null,
          destination: null,
          error: null,
        },
        {
          title: "Northern Lights Quartet - Meridian (2018) [FLAC]",
          status: "downloading",
          provider: "slskd",
          progress: 0.93,
          size_bytes: 0.75 * gb,
          path: null,
          rule: null,
          instruction: null,
          destination: null,
          error: null,
        },
        {
          title: "Northern Lights Quartet - Long Way Home (2022) [FLAC]",
          status: "failed",
          provider: "slskd",
          progress: 0.05,
          size_bytes: 0.65 * gb,
          path: null,
          rule: null,
          instruction: null,
          destination: null,
          error: "The user went offline.",
        },
      ],
    }),
    job({
      job_id: "j_45",
      status: "stalled",
      title: "Atlas of Forgotten Rivers (audiobook)",
      category: "audiobooks",
      provider: "qbittorrent",
      progress: 0.12,
      downloaded_bytes: 61 * mb,
      size_bytes: 512 * mb,
      created_at: secondsAgo(5 * hour),
    }),
    job({
      job_id: "j_44",
      status: "placing",
      title: "Clockwork Garden (2023) 1080p BluRay",
      category: "movies",
      provider: "qbittorrent",
      progress: 1,
      downloaded_bytes: 9.8 * gb,
      size_bytes: 9.8 * gb,
      created_at: secondsAgo(7 * hour),
    }),
    job({
      job_id: "j_43",
      status: "handed_off",
      title: "Mira Vale - Glass Season (2021) [FLAC]",
      category: "music",
      provider: "qbittorrent",
      progress: 1,
      downloaded_bytes: 432 * mb,
      size_bytes: 432 * mb,
      path: "/data/processing/j_43",
      rule: "music",
      instruction: "Import the album with beets into the destination; keep the original release year.",
      destination: "/data/media/music",
      created_at: secondsAgo(8 * hour),
    }),
    job({
      job_id: "j_49",
      status: "processing",
      title: "Solstice Tapes (2020) [FLAC]",
      category: "music",
      provider: "slskd",
      progress: 1,
      downloaded_bytes: 380 * mb,
      size_bytes: 380 * mb,
      path: "/data/processing/j_49",
      rule: "music",
      instruction: "Import the album with beets into the destination; keep the original release year.",
      destination: "/data/media/music/Solstice",
      created_at: secondsAgo(10 * hour),
    }),
    job({
      job_id: "j_50",
      status: "processing_failed",
      title: "Rainy Harbor Chronicles (fb2)",
      category: "books",
      provider: "opds",
      progress: 1,
      downloaded_bytes: 4.5 * mb,
      size_bytes: 4.5 * mb,
      path: "/data/processing/j_50",
      rule: "books",
      instruction: "Convert to EPUB and fix chapter headings.",
      destination: "/data/media/books/Rainy Harbor",
      error: "ebook-convert exited with code 1: invalid XML entity.",
      created_at: secondsAgo(18 * hour),
    }),
    job({
      job_id: "j_42",
      status: "completed",
      title: "The Quiet Harbor (2024) 1080p WEB-DL",
      category: "movies",
      provider: "qbittorrent",
      progress: 1,
      downloaded_bytes: 7.1 * gb,
      size_bytes: 7.1 * gb,
      path: "/data/media/movies/The Quiet Harbor (2024) 1080p WEB-DL",
      rule: "movies",
      created_at: secondsAgo(1 * day + 3 * hour),
    }),
    job({
      job_id: "j_41",
      status: "failed",
      title: "Field Notes on Moss (epub)",
      category: "books",
      provider: "opds",
      progress: 0,
      size_bytes: 3.2 * mb,
      error: "The catalog answered 404 Not Found.",
      created_at: secondsAgo(2 * day),
    }),
    job({
      job_id: "j_40",
      status: "cancelled",
      title: "Orbital Drift - Season 3 (720p)",
      category: "tv",
      provider: "qbittorrent",
      progress: 0.31,
      downloaded_bytes: 2.2 * gb,
      size_bytes: 7 * gb,
      created_at: secondsAgo(3 * day),
    }),
  ];
}

function createLogs(): LogEntry[] {
  const jobs = "Convy.Services.Jobs.JobService";
  const sync = "Convy.Services.SyncService";
  const lines: [age: number, level: LogEntry["level"], category: string, message: string, job?: string, exception?: string][] = [
    [3 * hour, "Information", "Microsoft.Hosting.Lifetime", "Application started. Press Ctrl+C to shut down."],
    [3 * hour - 2, "Information", sync, "Storage layout checked: hard links can be created"],
    [2 * hour, "Warning", "Convy.Services.Extensions.ExtensionHost", "Source prowlarr-2 answered 401: the indexer rejected the API key"],
    [95 * minute, "Information", jobs, "Job started: Northern Lights Quartet - Discography", "j_46"],
    [90 * minute, "Debug", jobs, "3 releases chosen on slskd", "j_46"],
    [70 * minute, "Information", jobs, "Release completed: First Snow (2015) [FLAC]", "j_46"],
    [
      65 * minute,
      "Error",
      jobs,
      "Release failed: Long Way Home (2022) [FLAC]",
      "j_46",
      "System.IO.IOException: The user went offline.\n   at Convy.Services.Slskd.SlskdDownloader.DownloadAsync(DownloadRequest request)\n   at Convy.Services.Jobs.JobService.RunAsync(Job job)",
    ],
    [30 * minute, "Warning", jobs, "No progress for 4 h, the job is stalled", "j_45"],
    [18 * minute, "Information", jobs, "Job started: Paper Lanterns - Season 1 (1080p)", "j_47"],
    [10 * minute, "Information", jobs, "Placing 1 file by rule movies", "j_44"],
    [2 * minute, "Information", jobs, "Job queued: The Quiet Harbor (2024) 2160p WEB-DL", "j_48"],
    [100, "Debug", sync, "Sync cycle: 142 items read, 0 placed"],
    [40, "Information", sync, "Sync cycle finished in 1.8 s: nothing new"],
  ];
  return lines.map(([age, level, category, message, job_id = null, exception = null], i) => ({
    seq: i + 1,
    time: secondsAgo(age),
    level,
    category,
    message,
    exception,
    job_id,
    properties: job_id ? { JobId: job_id } : null,
  }));
}

function createTables(): MockTable[] {
  const titles = ["Clockwork Garden", "Paper Lanterns S01E0", "Glass Season - Track ", "Orbital Drift S02E0"];
  return [
    {
      name: "FileEntries",
      columns: [
        { name: "Provider", kind: "text" },
        { name: "InfoHash", kind: "text" },
        { name: "FilePath", kind: "text" },
        { name: "TargetPath", kind: "text" },
        { name: "TorrentName", kind: "text" },
        { name: "LinkedDate", kind: "time" },
      ],
      // More than one page of the table.
      rows: Array.from({ length: 121 }, (_, i) => {
        const name = `${titles[i % titles.length]}${(i % 9) + 1}`;
        return [
          "qbittorrent",
          (0xabcdef01 + i * 7919).toString(16).padEnd(40, "0"),
          `/data/downloads/${name}.mkv`,
          `/data/media/library/${name}/${name}.mkv`,
          name,
          secondsAgo(i * 5 * hour),
        ];
      }),
    },
    {
      name: "Jobs",
      columns: [
        { name: "Id", kind: "number" },
        { name: "Provider", kind: "text" },
        { name: "Category", kind: "text" },
        { name: "Title", kind: "text" },
        { name: "SizeBytes", kind: "number" },
        { name: "Status", kind: "text" },
        { name: "PlacedFilesJson", kind: "text" },
        { name: "Error", kind: "text" },
        { name: "CreatedAt", kind: "time" },
      ],
      rows: ({ jobs }) => jobs.map((j) => [
        Number(j.job_id.slice(2)),
        j.provider,
        j.category,
        j.title,
        j.size_bytes === null ? null : Math.round(j.size_bytes),
        j.status,
        j.path && JSON.stringify([`${j.path}/01 - Opening.flac`, `${j.path}/02 - Second Light.flac`, `${j.path}/cover.jpg`]),
        j.error,
        j.created_at,
      ]),
    },
    {
      name: "SearchResults",
      columns: [
        { name: "SearchId", kind: "text" },
        { name: "Protocol", kind: "text" },
        { name: "Title", kind: "text" },
        { name: "SizeBytes", kind: "number" },
        { name: "CreatedAt", kind: "unix_time" },
      ],
      rows: [
        ["s_12", "torrent", "The Quiet Harbor (2024) 2160p WEB-DL", Math.round(18.4 * gb), secondsAgo(4 * minute)],
        ["s_12", "torrent", "The Quiet Harbor (2024) 1080p WEB-DL", Math.round(7.1 * gb), secondsAgo(4 * minute)],
        ["s_11", "soulseek", "Northern Lights Quartet - Meridian (2018) [FLAC]", Math.round(0.75 * gb), secondsAgo(56 * minute)],
      ],
    },
    {
      name: "Webhooks",
      columns: [
        { name: "Id", kind: "number" },
        { name: "Name", kind: "text" },
        { name: "Url", kind: "text" },
        { name: "Enabled", kind: "bool" },
        { name: "CreatedAt", kind: "time" },
      ],
      // Webhooks of the configuration file have no id and no row.
      rows: ({ webhooks, webhookCreatedAt }) =>
        webhooks
          .flatMap((w) => (w.id === null ? [] : [[w.id, w.name, w.url, w.enabled, webhookCreatedAt[w.id]]]))
          .reverse(),
    },
  ];
}

function createWebhooks(): Webhook[] {
  return [
    {
      id: null,
      file_index: 0,
      source: "file",
      name: "Library scan",
      url: "https://library.example.com/api/scan",
      events: ["linked"],
      names: ["movies"],
      params: [{ place: "query", name: "path", value: "targetPath" }],
      headers: [{ name: "Authorization", value: null }],
      enabled: true,
    },
    {
      id: 1,
      file_index: null,
      source: "ui",
      name: "Media workflow",
      url: "https://n8n.example.com/webhook/media",
      events: ["linked", "job_status"],
      names: [],
      params: [],
      headers: [{ name: "Authorization", value: null }],
      enabled: true,
    },
    {
      id: 2,
      file_index: null,
      source: "ui",
      name: "Chat notifications",
      url: "https://chat.example.com/hooks/convy",
      events: ["source_error"],
      names: [],
      params: [{ place: "body", name: "text", value: "message" }],
      headers: [],
      enabled: false,
    },
  ];
}

const rulesText = `# First match wins.
- name: movies
  condition: Category == Movies && Size > 1073741824
  path: /data/media/movies

- name: tv
  condition: Category == TV || Tags.Contains(series)
  path: /data/media/tv

- name: music
  condition: Category == Music
  path: /data/media/music
  instruction: Import the album with beets into the destination; keep the original release year.

- name: soulseek-other
  condition: Provider == slskd
  path: /data/media/soulseek
`;

function createRules(): RulesView {
  const rule = { instruction: null, matches_everything: false, unreachable: false };
  return {
    path: "/etc/convy/rules.yaml",
    exists: true,
    text: rulesText,
    version: 3,
    rules: [
      {
        ...rule,
        name: "movies",
        condition: "Category == Movies && Size > 1073741824",
        path: "/data/media/movies",
        properties: ["Category", "Size"],
      },
      {
        ...rule,
        name: "tv",
        condition: "Category == TV || Tags.Contains(series)",
        path: "/data/media/tv",
        properties: ["Category", "Tags"],
      },
      {
        ...rule,
        name: "music",
        condition: "Category == Music",
        path: "/data/media/music",
        instruction: "Import the album with beets into the destination; keep the original release year.",
        properties: ["Category"],
      },
      {
        ...rule,
        name: "soulseek-other",
        condition: "Provider == slskd",
        path: "/data/media/soulseek",
        properties: ["Provider"],
      },
    ],
    error: null,
    error_at: null,
  };
}

function createAbout(): MockData["about"] {
  return {
    version: "1.8.0",
    informational_version: "1.8.0+0a1b2c3d4e5f",
    commit: "0a1b2c3d4e5f60718293a4b5c6d7e8f901234567",
    runtime: ".NET 10.0.1",
    os: "Debian GNU/Linux 13 (trixie)",
    architecture: "X64",
    environment: "Production",
    content_root: "/app",
    started_at: secondsAgo(3 * day + 4 * hour),
    ui_auth: "oidc",
    mcp_enabled: true,
    downloaders: ["qbittorrent", "slskd", "opds"],
    proxy: {
      http: "http://proxy.example.com:3128",
      https: "http://proxy.example.com:3128",
      no_proxy: "localhost,.internal.example.com,*.lan.example.com",
      no_proxy_ignored: ["*.lan.example.com"],
    },
    paths: [
      { name: "database", path: "/var/lib/convy/convy.db", exists: true },
      { name: "rules", path: "/etc/convy/rules.yaml", exists: true },
      { name: "sign-in keys", path: "/var/lib/convy/keys", exists: true },
      { name: "book downloads (OPDS)", path: "/data/downloads/books", exists: false },
    ],
    search_sources: [
      {
        id: "prowlarr-1",
        name: "Open Tracker",
        protocol: "torrent",
        status: "ok",
        message: null,
        timeout_sec: 30,
        downloader: "qbittorrent",
        categories: [
          { id: "movies", position: 1, listed: true },
          { id: "tv", position: 1, listed: true },
          { id: "music", position: 2, listed: false },
        ],
      },
      {
        id: "prowlarr-2",
        name: "Archive Tracker",
        protocol: "torrent",
        status: "error",
        message: "The indexer rejected the API key.",
        timeout_sec: 30,
        downloader: "qbittorrent",
        categories: [{ id: "movies", position: 2, listed: true }],
      },
      {
        id: "slskd",
        name: "Soulseek",
        protocol: "soulseek",
        status: "ok",
        message: null,
        timeout_sec: 120,
        downloader: "slskd",
        categories: [{ id: "music", position: 1, listed: true }],
      },
      {
        id: "library",
        name: "Example Library",
        protocol: "http",
        status: "disabled",
        message: null,
        timeout_sec: 60,
        downloader: null,
        categories: [],
      },
    ],
    search_warnings: ["Category books lists the source library, which is switched off."],
    configuration_sources: [
      { name: "configuration.yml", path: "/etc/convy/configuration.yml", exists: true },
      { name: "Docker secrets", path: "/run/secrets", exists: false },
      { name: "environment variables", path: null, exists: null },
      { name: "UI settings (database)", path: null, exists: null },
    ],
    settings: [
      { key: "ConnectionStrings:SQLite", value: "Data Source=/var/lib/convy/convy.db", source: "environment variables", hidden: false },
      { key: "Convy:auto_sync", value: "true", source: "configuration.yml", hidden: false },
      { key: "QBitTorrent:url", value: "http://qbittorrent.example.com:8080", source: "configuration.yml", hidden: false },
      { key: "QBitTorrent:password", value: null, source: "Docker secrets", hidden: true },
      { key: "Extensions:settings:prowlarr:values:url", value: "http://prowlarr.example.com:9696", source: "UI settings (database)", hidden: false },
      { key: "Extensions:settings:prowlarr:values:api_key", value: null, source: "UI settings (database)", hidden: true },
      { key: "Mcp:apikey", value: null, source: "environment variables", hidden: true },
    ],
  };
}

function setting(change: Pick<SourceSetting, "key" | "label" | "kind"> & Partial<SourceSetting>): SourceSetting {
  return { description: null, options: [], default: null, value: null, set: false, ...change };
}

function unit(change: Pick<SourceUnit, "id" | "name" | "kind"> & Partial<SourceUnit>): SourceUnit {
  return {
    enabled: true,
    status: "ok",
    message: null,
    proxy: null,
    timeout_sec: 30,
    domains: [],
    nsfw: false,
    settings: [],
    login: null,
    sources: null,
    ...change,
  };
}

function createSources(): SourcesView {
  return {
    path: "/var/lib/convy/extensions",
    extensions: [
      {
        package: "Convy.Sources.Prowlarr",
        version: "1.4.0",
        file: "Convy.Sources.Prowlarr.zip",
        api: "1.12",
        convy_api: "1.3",
        units: [
          unit({
            id: "prowlarr",
            name: "Prowlarr",
            kind: "provider",
            settings: [
              setting({ key: "url", label: "Address", kind: "url", value: "http://prowlarr.example.com:9696", set: true }),
              setting({ key: "api_key", label: "API key", kind: "secret", description: "Settings → General in Prowlarr.", set: true }),
            ],
            sources: [
              { id: "prowlarr-1", name: "Open Tracker", kind: "torrent", enabled: true, status: "ok", message: null },
              {
                id: "prowlarr-2",
                name: "Archive Tracker",
                kind: "torrent",
                enabled: true,
                status: "error",
                message: "The indexer rejected the API key.",
              },
            ],
          }),
        ],
      },
      {
        package: "Convy.Sources.Slskd",
        version: "1.2.1",
        file: "Convy.Sources.Slskd.zip",
        api: "1.12",
        convy_api: "1.3",
        units: [
          unit({
            id: "slskd",
            name: "Soulseek",
            kind: "soulseek",
            timeout_sec: 120,
            settings: [
              setting({ key: "url", label: "Address", kind: "url" }),
              setting({ key: "api_key", label: "API key", kind: "secret" }),
            ],
          }),
        ],
      },
      {
        package: "Example.Gallery",
        version: "2.0.0",
        file: "Example.Gallery.dll",
        api: "1.11",
        convy_api: null,
        units: [
          unit({
            id: "example-gallery",
            name: "Example Gallery",
            kind: "gallery",
            proxy: "socks5://proxy.example.com:9050",
            domains: ["gallery.example.com", "images.example.com"],
            settings: [
              setting({ key: "quality", label: "Quality", kind: "choice", options: ["original", "large", "small"], default: "large" }),
              setting({ key: "page_limit", label: "Pages at most", kind: "number", default: "200" }),
              setting({ key: "titles", label: "Original titles", kind: "flag", default: "false", description: "Keep titles in the site's language." }),
              setting({ key: "cookies", label: "Cookies", kind: "cookies" }),
            ],
            login: {
              description: "An account shows the galleries in their original size.",
              fields: [
                setting({ key: "username", label: "User name", kind: "text" }),
                setting({ key: "password", label: "Password", kind: "secret" }),
              ],
            },
          }),
        ],
      },
    ],
    problems: [],
    indexes: [
      { url: indexUrl, source: "file", auth: "none" },
      { url: "https://private.example.com/index.json", source: "ui", auth: "bearer" },
    ],
  };
}

function createAvailable(): MockData["available"] {
  const extension = { index: indexUrl, nsfw: false, languages: ["en"], incompatible: null };
  return [
    {
      ...extension,
      package: "Convy.Sources.Prowlarr",
      name: "Prowlarr",
      version: "1.5.0",
      sources: [{ id: "prowlarr", name: "Prowlarr" }],
    },
    {
      ...extension,
      package: "Convy.Sources.Slskd",
      name: "slskd",
      version: "1.2.1",
      sources: [{ id: "slskd", name: "Soulseek" }],
    },
    {
      ...extension,
      package: "Convy.Sources.Opds",
      name: "OPDS catalogs",
      version: "1.1.0",
      sources: [{ id: "library", name: "Example Library" }],
    },
    {
      ...extension,
      package: "Example.Comics",
      name: "Example Comics",
      version: "3.0.0",
      sources: [{ id: "example-comics", name: "Example Comics" }],
      incompatible: "It is built against API 2.0, which Convy does not provide.",
    },
  ];
}

/** The package as it is right after an install from an index or a file. */
export function installedExtension(pkg: string, version: string, file: string, sources: { id: string; name: string }[]): InstalledExtension {
  return {
    package: pkg,
    version,
    file,
    api: "1.12",
    convy_api: "1.3",
    units: sources.map((s) => unit({ ...s, kind: pkg.endsWith(".Opds") ? "files" : "gallery", status: "unknown" })),
  };
}

export function challengeOffer(): ChallengeOffer {
  return {
    challengeId: "c_1",
    domain: "gallery.example.com",
    url: "https://gallery.example.com/check?return=%2Flatest",
    expiresAt: secondsAgo(-5 * minute),
  };
}
