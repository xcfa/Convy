# Convy

Convy watches a qBittorrent instance and, whenever a torrent finishes downloading,
hard-links its files into an output directory chosen by a set of rules. The original
download stays in place (so seeding continues); the link just gives you a second,
organized view of the content with no extra disk usage.

Routing rules are written in a small expression language and evaluated top to bottom —
the first matching rule wins.

## How it works

1. A background worker polls qBittorrent's sync API on an interval.
2. A state tracker compares each torrent against the last state it acted on, and reports
   only the ones that have just become *downloaded* (or whose size changed). This state
   is persisted, so a restart does not reprocess everything — only what changed while the
   service was down.
3. For each reported torrent, Convy evaluates the rules in `rules.yaml` against the
   torrent's metadata. The first matching rule's path becomes the destination.
4. Every file that isn't already linked is hard-linked into the destination. Successfully
   linked files are recorded, so the work is idempotent and a transient failure (for
   example, an unmounted output directory) is retried on a later cycle instead of being
   lost.

Because hard links are used, the torrent's save path and the destination must live on the
**same filesystem**. Linking is done with the POSIX `link()` syscall, so Convy is meant to
run on Linux (the provided container image).

### Storage layout: one filesystem for downloads and destinations

Two hard requirements, both coming from how hard links work:

1. **Same path as qBittorrent.** Convy locates each file using the save path qBittorrent
   reports (`SavePath`) **verbatim**. The downloaded data must be visible inside the Convy
   container at the **exact same absolute path** qBittorrent writes it to. If it isn't,
   Convy finds nothing to link and keeps retrying.
2. **Same filesystem (mount) for source and destination.** A hard link cannot cross
   filesystems — the kernel returns `EXDEV` (errno 18) and the link fails. The qBittorrent
   save path and every destination in `rules.yaml` must live on the **same mount**.

The simplest way to satisfy both is a single data volume holding the downloads and the
media library side by side, mounted at the same path everywhere:

```
/data
├── downloads/        # qBittorrent's save path, e.g. /data/downloads/...
└── media/            # Convy's destinations,    e.g. /data/media/...
```

Do **not** mount downloads and media as two separate volumes (e.g. `/downloads` and
`/media`): even if they point at the same disk, Docker presents them as separate mounts and
`link()` fails with `EXDEV`. Use one mount with both as subdirectories.

To verify inside the container that two paths share a filesystem, compare their device ids —
the first number must match:

```bash
stat -c '%d %n' /data/downloads /data/media
```

## Rule syntax

Rules live in a YAML file (`rules.yaml`) as an ordered list; the first matching rule wins.
The file is reloaded automatically when it changes. A torrent that matches no rule is
skipped and not re-evaluated until the rules change.

```yaml
rules:
  - name: movies                                  # optional; lets webhooks target this rule
    condition: "Category == Movies && Size > 1073741824"
    path: /data/media/movies
  - name: anime
    condition: "Tags.Contains(anime) || Category == Anime"
    path: /data/media/anime
  - condition: "State == StalledUpload && Ratio >= 2.0"
    path: /data/media/seeding/done
  - condition: "Name == \"My Favourite Show\" && !Tags.Contains(skip)"
    path: /data/media/shows/favourite
  - condition: "SeedingTime > 86400"
    path: /data/media/archive
  - name: music                                   # jobs are handed off to an agent first
    condition: "Category == Music"
    path: /data/media/music
    instruction: |
      Import the album with beets into the destination; keep the original release year.
  - name: soulseek-other                          # Soulseek downloads not placed above
    condition: "Provider == slskd"
    path: /data/media/soulseek
  - name: everything-else                         # catch-all: an empty condition matches everything
    condition: ""
    path: /data/media/unsorted
```

The optional `name` on a rule lets you scope webhooks to specific rules — see
[Webhooks](#webhooks).

The optional `instruction` asks an agent to process a job's files before they go into the
rule's `path`: such jobs are handed off instead of placed, see
[Jobs with an instruction](#jobs-with-an-instruction). It applies to jobs started through Convy;
downloads added to the client by hand are placed by the rule as before.

An **empty condition** (`condition: ""`, or `condition:` with no value) matches every
download, from any client, so a catch-all rule at the end of the list places everything the
rules above did not. The key itself must be there: a rule without `condition` (or with a
misspelt key) is an error, never a silent catch-all. Rules after a catch-all are never used;
Convy logs a warning, and the Rules page of the web UI marks them.

### Conditions

- Comparisons: `==`, `!=`, `>`, `>=`, `<`, `<=`
- Logic: `&&`, `||`, `!`, and parentheses for grouping
- Collection membership: `Tags.Contains(value)` (exact element match on lists such as `Tags`, `Authors`, `Artists`)
- String & regex predicates: `Name.Contains("1080p")` (substring match), `Name.StartsWith("[Sub]")`, `Name.EndsWith(".mkv")`, `Name.Matches("S\d{2}E\d{2}")`
- Values: numbers, `true` / `false`, bare words (`Movies`) or quoted strings (`"My Show"`). Inside quoted strings, `\"` and `\\` are unescaped while other backslash escapes (`\d`, `\.`, `\[`, `\s`) are preserved for regular expressions.
- String, tag, and regex matching is case-insensitive
- Regular expressions in `.Matches(...)` are validated when rules load and run with a 200 ms match timeout (returning `false` on timeout to prevent ReDoS)
- String properties support `==`, `!=`, `.Contains(...)`, `.StartsWith(...)`, `.EndsWith(...)`, and `.Matches(...)`; booleans support `==` and `!=`; lists support only `.Contains(...)`

### Properties

The left-hand side of a comparison is a property of the download. `Provider` is available
on every item; the rest come from the downloader (for qBittorrent, any torrent property) or
from extension metadata when a job originates from an extension source. Common ones:

| Property | Meaning |
| --- | --- |
| `Provider` | downloader that owns the item: `qbittorrent`, `slskd`, `opds`, `gallery` |
| `SourceId` | id of the source that found the release (e.g. `e-hentai`, `prowlarr-3`) |
| `Username` | Soulseek peer the files come from (slskd items only) |
| `Size`, `TotalSize`, `Downloaded`, `Uploaded` | byte counts |
| `Ratio`, `Progress`, `Availability` | floats |
| `Category`, `Name`, `Tracker`, `SavePath`, `ContentPath` | strings |
| `Tags` | tag list (use `Tags.Contains(...)`; populated from downloader tags or extension metadata) |
| `State` | matched by name, e.g. `State == StalledUpload` |
| `AutoTmmEnabled`, `SequentialDownloadEnabled`, `SuperSeedingEnabled` | booleans |
| `SeedingTime`, `TimeActive`, `EstimatedTimeArrival` | durations, compared in **seconds** |
| `AddedOn`, `CompletionOn`, `LastActivity` | timestamps, compared as **unix seconds** |
| `Language`, `Title`, `OriginalTitle`, `Description`, `Summary`, `Uploader`, `Published`, `Series`, `Volume`, `Chapter`, `Url` | extension metadata strings |
| `Authors`, `Artists`, `Translators`, `Groups`, `Characters` | extension metadata lists (use `.Contains(...)`) |
| `Rating`, `AgeRating`, `Pages` | extension metadata numbers (e.g. `Rating >= 4.5`) |
| `Nsfw` | extension metadata boolean (`Nsfw == true`) |
| `Meta.<key>` | arbitrary dynamic extension metadata key (e.g. `Meta.language == "en"`, `Meta.customScore >= 8`, `Meta.scanGroup.StartsWith("Team")`) |

**Dynamic properties (`Meta.<key>`).** Any key published by an extension source is available
under `Meta.<key>` (case-insensitive) even if it is not listed above; well-known extension
fields (such as `Language`, `Rating`, `Authors`, `Nsfw`, `Tags`) are also exposed at the top
level when the downloader or job does not already provide them (downloader/job values such as
`Category`, `Provider`, or qBittorrent `Tags` take precedence). Unknown top-level property
names still fail with a parse error to catch typos.

**Missing properties.** Downloaders and sources publish only the properties they know about:
a Soulseek download has no `Ratio` or `Tags`, and a torrent has no `Meta.<key>` or `Rating`.
If a rule references at least one property the item doesn't have, the whole rule is skipped
for that item — a single comparison is not treated as false, otherwise `!Tags.Contains(skip)`
would be true for every Soulseek download. A property that exists but is unset (e.g. no
category) still takes part and simply never matches.

An unknown property, an illegal operator for a type, or a malformed rule fails fast with a
parse error that names the offending rule. A parse failure keeps the previously loaded
rules in effect rather than taking the service down.

## Configuration

Convy reads settings from several sources, applied in order (later wins):

1. `appsettings.json` — built-in defaults (logging, connection string)
2. `config/appsettings.json` — optional override mounted into the container
3. `config/configuration.yml` — **user configuration file** (webhooks, etc.)
4. Environment variables (double underscore = nesting)
5. Docker secrets (`/run/secrets`)
6. Command-line arguments

For day-to-day use, put your settings in `config/configuration.yml` and connection /
qBittorrent credentials in environment variables or Docker secrets.

### qBittorrent connection

| Variable | Description |
| --- | --- |
| `QBITTORRENT__URL` | Base URL of the qBittorrent Web UI |
| `QBITTORRENT__USERNAME` | Web UI username |
| `QBITTORRENT__PASSWORD` | Web UI password |
| `QBITTORRENT__SYNCINTERVAL` | Poll interval as `h:m:s`; `0` disables syncing |

### Other settings

- `Convy:RulesPath` — path to the YAML rules file (default `config/rules.yaml`)
- `ConnectionStrings:SQLite` — EF Core/SQLite connection string for the local database
  that stores linked files and tracker state
- `ForwardedHeaders:KnownProxies` / `ForwardedHeaders:KnownIPNetworks` / `ForwardedHeaders:ForwardLimit` —
  trusted reverse proxies and CIDR networks whose `X-Forwarded-For` / `X-Forwarded-Proto` headers
  are applied before the IP allow-list runs (default `ForwardLimit` is `1`; spoofed headers from
  untrusted peers are ignored). Example:
  `ForwardedHeaders__KnownProxies__0=172.18.0.2`,
  `ForwardedHeaders__KnownIPNetworks__0=172.18.0.0/16`.

### Webhooks

Webhooks are configured here or in the [web UI](#web-ui), which also tests them; both sets
are used. Webhooks subscribe to events with `events` (default: only `linked`, so existing setups behave
as before):

| Event | When | Body |
| --- | --- | --- |
| `linked` | once per sync cycle, if something was placed or failed | `{ "event": "linked", "linked": [...], "errors": [...] }` (below); items of agent jobs also carry `job_id` and `provider` |
| `job_status` | on every job status change, one POST each (one per job, however many releases it has) | see below |
| `source_error` | a source turns `auth_failed`, `challenge`, or `error` | `{ "event", "source", "status", "message" }` |

All webhook events (`linked`, `job_status`, `source_error`) are persisted into the SQLite
`WebhookOutbox` table before delivery, so events survive restarts and `linked` never blocks
a sync cycle. Each webhook is delivered in strict FIFO order by its own isolated background
worker with exponential backoff retries (a slow or failing endpoint does not delay healthy
webhooks). Target URLs and headers are resolved live on every attempt and secret header
values are never stored in the outbox. Delivery settings can be configured (and hot-reloaded)
under `webhookDelivery:` in `configuration.yml`:

```yaml
webhookDelivery:
  max_retries: 5             # retries after a failed attempt (0 = no retries)
  first_retry_delay_sec: 2   # initial retry delay; doubles on each retry
  max_retry_delay_sec: 300   # cap for exponential backoff
  poll_interval_sec: 5       # fallback outbox scan interval
  retention_days: 7          # days to keep delivered/failed/cancelled rows
```

`job_status` body (`files` lists at most 200 placed files;
`files_total` has the full count):

```json
{
  "event": "job_status",
  "job_id": "j_42",
  "status": "completed",
  "previous_status": "placing",
  "provider": "slskd",
  "category": "music",
  "rule": "music",
  "title": "…",
  "origin": { "source": "prowlarr-3", "url": "https://tracker.example/topic/42", "query": "evanescence fallen" },
  "origin_source": "prowlarr-3",
  "origin_url": "https://tracker.example/topic/42",
  "origin_query": "evanescence fallen",
  "instruction": null,
  "path": "/data/media/music/Evanescence/2003 - Fallen",
  "destination": null,
  "files": ["01 - Going Under.flac", "…"],
  "files_total": 12,
  "size_bytes": 432000000,
  "error": null
}
```

`origin` says where the release comes from: `source` is the id of the source that found it
(`prowlarr-<indexer>`, `slskd`, `flibusta`, …), `url` is the release page for a human (Prowlarr's
`infoUrl`; not the download link), `query` is the first query that found it. Any part may be `null`
(Soulseek has no page); `origin` itself is `null` when nothing is known. A job with several releases
lists each release's `origin` under `releases` and has its own only when they all agree. `params`
select top-level fields only, so `origin_source`, `origin_url` and `origin_query` repeat the parts
for them: use e.g. `{ place: Body, name: url, value: origin_url }`.

For a job handed off for processing (see [Jobs with an instruction](#jobs-with-an-instruction)),
`instruction` says what to do, `path` and `files` are what to process and `destination` is where
the result belongs.

A job with several releases (see [Jobs and placement](#jobs-and-placement)) also carries
`"releases": [{ "title", "status", "provider", "origin", "rule", "instruction", "path", "destination", "size_bytes", "error" }, …]`;
its `path` is the directory holding all releases, `files` are relative to it, and `rule` is set
only when every release has the same one.

The `names` filter applies to `job_status` through the job's rules (any of its releases'); `source_error` events go to
every subscribed webhook. With `params`, an event body contains only the selected fields (query
params are added to the URL). Post-processing such as tagging or a library rescan belongs in the
receiver (e.g. n8n) reacting to `job_status`. Webhook changes in `configuration.yml` apply
without a restart.

```yaml
webhooks:
  - name: Jobs to n8n
    url: http://n8n:5678/webhook/media
    events: [job_status, source_error]
    headers:                     # sent with every request
      - name: Authorization
        value: Bearer change-me   # better as a Docker secret, see below
```

**Headers.** `headers` adds request headers, e.g. a token the receiver checks (n8n's *Header
Auth*). Header values are secrets: the web UI shows only the names (leave a value empty when
editing to keep it), the About page and the database view hide them. Pass a value as a Docker
secret named after its key, e.g. `Webhooks__0__headers__0__value`. Headers HTTP or Convy set
themselves (`Host`, `Content-Type`, `Content-Length`, `X-Convy-Test`, …) cannot be overridden;
invalid or duplicate headers in `configuration.yml` are validated and stripped on config
load/reload with an error in the log (without logging values), while keeping the webhook active.

The `linked` webhook fires once at the end of each sync cycle if at least one item was linked
or an error occurred. The request is a single POST with a JSON body containing all
results at once. Configured in `config/configuration.yml`:

```yaml
webhooks:
  - name: Send anime to telegram
    url: https://tg-proxy.example.com/34234324
    names:                       # only rules named "anime" reach this webhook
      - anime
    params:
      - place: Body
        name: category
        value: category
      - place: Body
        name: torrent
        value: name

  - name: Catch-all hook          # no `names` -> fires for every rule
    url: https://example.com/hook
```

The POST body is always a JSON object with `event` set to `"linked"` and two arrays:

```json
{
  "event": "linked",
  "linked": [
    {"category": "Movies", "torrent": "My Film"},
    {"category": "Anime", "torrent": "Show S02"}
  ],
  "errors": [
    {"hash": "af83…", "error": "Link failed: EXDEV"}
  ]
}
```

Each param maps a torrent property to a field in each `linked` item (or, for `Query`, appends
a repeated query parameter such as `?key=v1&key=v2` for each linked item):

| Field | Description |
| --- | --- |
| `place` | `Query` (URL query string) or `Body` (JSON body). Default: `Query` |
| `name` | Parameter name in the request |
| `value` | Torrent property to read (case-insensitive) |

Available property values: `hash`, `name`, `category`, `savePath`, `targetPath`, `size`,
`state`, `tags`; for items of agent jobs also `job_id` and `provider`.

When `params` is omitted, every property is included in each `linked` item.

**Scoping to rules.** The optional `names` list restricts a webhook to torrents routed by
rules with those names (`name` in `rules.yaml`). When `names` is omitted or empty, the
webhook fires for torrents matched by any rule. Torrents routed by an unnamed rule reach
only webhooks without a `names` filter. Errors aren't attributable to a rule, so they are
delivered to every webhook that fires.

**Environment variable shorthand.** When a full YAML config isn't needed, a webhook URL
can be set via environment variables:

```
Webhooks__0__Url=https://example.com/hook
Webhooks__0__Name=My hook
Webhooks__0__Names__0=anime
```

## MCP: search and download

Convy exposes an [MCP](https://modelcontextprotocol.io) endpoint at `/mcp` (streamable HTTP)
for an LLM agent such as opencode. The agent searches several sources, looks into a result's
files and starts the download; Convy adds it to the download client right away and later
places the files with the same rules as everything else. Choosing a release is the agent's
job — Convy does not parse release names.

Nothing is searched by Convy itself: every source is an extension package (see
[Sources](#sources-extension-packages)): torrent trackers through **Prowlarr** (one source per
indexer, id `prowlarr-<indexer id>`), **Soulseek** through slskd (id `slskd`), **OPDS catalogs**
such as Flibusta (id `flibusta`) and manga and comics **sites**. Convy keeps only the downloaders:
torrents go to qBittorrent, Soulseek folders to slskd, books and galleries are downloaded by
Convy itself.

### Connecting

| Variable | Purpose |
| --- | --- |
| `MCP__APIKEY` | Key the agent must send as `X-Api-Key` or `Authorization: Bearer`. Without it `/mcp` answers `503`. |
| `SLSKD__URL`, `SLSKD__APIKEY` | slskd connection of the downloader. Without them Soulseek folders cannot be downloaded (the `slskd` source has its own address and key in its settings). |
| `SLSKD__DOWNLOADSPATH` | Optional: slskd's downloads directory as seen inside Convy, when it differs from slskd's own `directories.downloads`. |
| `TORRENTMETADATA__CACHEDIRECTORY`, `TORRENTMETADATA__DHTPORT` | Optional: DHT cache directory and UDP port (0 = any) used to read magnet metadata. |
| `HTTPS_PROXY`, `HTTP_PROXY`, `ALL_PROXY`, `NO_PROXY` | Optional proxy for Convy's outgoing requests, see below. |

**Outgoing proxy.** Every request Convy makes (the sources, slskd, qBittorrent, webhooks, the
sign-in provider, the indexes of packages) uses the standard proxy variables as .NET reads them:

- `HTTPS_PROXY` is for `https://` addresses and `HTTP_PROXY` only for `http://` ones; `ALL_PROXY`
  covers both. With only `HTTP_PROXY` set, Flibusta (`https://`) is reached directly.
- `NO_PROXY` lists what is reached directly, and .NET understands only **exact host names and
  addresses** and **`.domain` suffixes** (`.example.org` matches `example.org` and every
  subdomain). `*.example.org`, `*` and ranges such as `172.16.0.0/12` are ignored, and
  `example.org` without the dot matches only that host.
- Prowlarr, slskd and qBittorrent are usually reached by container name, so list them, or a set
  proxy will be asked for them too: `NO_PROXY=localhost,prowlarr,slskd,qbittorrent,.example.org`.
- A source's own `proxy` (its settings on the Sources page, or `extensions.settings.<id>.proxy`)
  replaces the environment's for that source.

The About page shows the proxy in effect and flags the `NO_PROXY` entries .NET ignores.

`/mcp` is also subject to the IP allow-list. Example opencode configuration:

```json
{
  "mcp": {
    "convy": {
      "type": "remote",
      "url": "http://convy:8080/mcp",
      "headers": { "X-Api-Key": "{env:CONVY_MCP_KEY}" }
    }
  }
}
```

Categories, search and file-list settings live in `config/configuration.yml` (see the
commented example there). The `other` category is mandatory.

### Agent skill

The tools tell the agent *what* it can call; [`skills/convy/SKILL.md`](skills/convy/SKILL.md)
tells it *how* to work with Convy: the order of calls, when to look at the file list, how to
build `subpath` from `path_hint`, which releases to prefer, what job statuses and errors mean,
and that a download needs the user's confirmation. It follows the Agent Skills format, so
opencode, Claude Code and other clients that support skills load it by its description.

Copy the folder to one of the skill locations, e.g. for opencode globally:

```bash
mkdir -p ~/.config/opencode/skills
cp -r skills/convy ~/.config/opencode/skills/
```

opencode also reads `~/.claude/skills/` and `~/.agents/skills/` (and `.opencode/skills/`,
`.claude/skills/`, `.agents/skills/` in a project). The release preferences in the skill
(2160p HDR with a Russian audio track, BDRip over BDRemux, lossy music) are the defaults of
this setup; edit the "Release preferences" section to change them.

### Tools

| Tool | Parameters | Returns |
| --- | --- | --- |
| `get_categories` | — | categories with `description`, `path_hint` and sources in priority order |
| `get_sources` | — | sources with protocol and status (`ok` / `error` / `disabled`) |
| `search` | `category`, `queries[]`, `sources[]?` | `search_id`, results of the first batch, a status per source, `has_more` |
| `search_next` | `search_id` | results of the next batch of sources, `has_more` |
| `list_files` | `result_id`, `path?`, `glob?`, `offset?` | top-level tree with per-directory summary, one expanded directory, or glob matches; or `status: timeout` |
| `download` | `category`, and `result_id` + `subpath?`, `include[]?`, `exclude[]?` for one result, or `releases[]` (each `{result_id, subpath?, include?, exclude?}`) for several as one job; `instruction?` to have the files processed afterwards | `job_id`, expected path, rule and instruction, file count and size; per release with `releases` |
| `get_jobs` | `status?`, `limit?` | jobs with status, progress, speed, path, and for handed-off jobs instruction and destination (active downloads are read from the client directly) |
| `get_job` | `job_id` | live state of a single job |
| `get_pending_jobs` | `limit?` | jobs in `handed_off` status waiting for post-processing |
| `claim_job` | `job_id`, `force?` | claims a `handed_off` / `processing_failed` (or `processing` with `force: true`) job for post-processing |
| `complete_job` | `job_id`, `cleanup?`, `path?` | marks a `processing` or `handed_off` job `completed` and optionally cleans up `<processing_path>/<job_id>` |
| `fail_job` | `job_id`, `error`, `cleanup?` | marks a `processing` or `handed_off` job `processing_failed` with an error (`cleanup` defaults to `false`) |
| `cancel_job` | `job_id` | stops unfinished downloads (data and links kept), or cancels `handed_off` / `processing` post-processing and cleans up the staging folder without touching seeding files |

Responses are compact JSON; a rejected request (unknown category, invalid sub-path, a pattern
that matches nothing, …) comes back as a tool error with the reason.

### How a search runs

1. `search` takes a category and several title variants (spelling, dashes, original title);
   at most `search.max_query_variants` are used.
2. The first `search.batch_size` sources of the category (or of `sources`, if the agent
   passes them) are searched with every variant in parallel, each request limited to
   `search.source_timeout_sec`.
3. Results are merged — torrents by info hash across sources and variants, keeping every
   source and matched variant — and sorted by source priority, then by seeders. A step
   returns at most `search.max_results` results ("shown N of M").
4. Each source reports `ok`, `empty`, `timeout`, `auth_failed`, `challenge` or `error` (`challenge`
   includes `challenge_url` and `challenge_id` when available). A Prowlarr indexer
   that answers with nothing but is failing (it shows up in Prowlarr's indexer status) is
   reported as `error`, not `empty`. A category's `options` pass a source what its package
   documents (Prowlarr's Newznab `categories`, slskd's file `extensions`, …), by the id of the
   source or of its provider (`prowlarr` for every indexer); the source's own entry wins.
5. If nothing fits, the agent calls `search_next` for the next batch. Results already shown
   are not repeated.

Results and file lists are cached in SQLite for `search.cache_ttl_hours` and addressed by
opaque `result_id`s; the agent never sees URLs, magnet links or credentials.

### File lists and file selection

`list_files` reads the file list without starting a download (a source may list the files
itself); a `.torrent` is fetched from the source's own hosts with its key (a redirect to another host,
such as a tracker's own link, is followed without it; a redirect to a magnet is that magnet) and parsed; for magnet-only releases the metadata is fetched from the swarm
(DHT and the magnet's trackers) by an embedded client — nothing is added to qBittorrent. If the
list does not arrive within `files.metadata_timeout_sec`, the answer is `timeout` and nothing
keeps loading in the background.

`download` accepts `include`/`exclude` globs (or exact paths) relative to the result root;
`exclude` applies after `include`. They need the file list, so they are rejected when it could
not be obtained; without them the whole result is downloaded. A pattern that matches no file is
an error. For qBittorrent the selection becomes file priorities set before the torrent starts.

### Soulseek

A Soulseek result (the `slskd` source of the `Convy.Sources.Slskd` package) is one user's
folder: search hits are grouped by user and remote folder and filtered by the category's
`options.slskd.extensions`; availability shows the peer's free
upload slot, queue length and speed instead of seeders. A result includes the folder's subfolders (`CD2`,
`Scans`), and disc folders found by the search (`CD1`, `Disc 2`) are grouped into one release.
`list_files` browses the folder (adding the search hits, or relying on them when the peer
cannot be browsed), so covers and booklets can be included or excluded like any other file.
`download` queues only the selected files.

Convy needs **slskd 0.26 or newer**: it queues a download as batches with an explicit
destination, one per subfolder, under `<downloads>/convy/<key>/<folder>/` (the key identifies
the user's folder). The folder keeps its structure, and two folders with the same name (two
`CD2`s, two releases called "Greatest Hits") never clash. `<folder>` is the root replaced by
`subpath`. Convy treats all transfers of one user's folder as one item (`Provider == slskd`,
plus `Username`; there is no `Ratio`, `Tags` or `State`). Downloads started in slskd itself
keep slskd's default layout (`<downloads>/<last remote folder>/`) and are one item per remote
folder. When some files fail for good (rejected, errored, timed out, with no retry pending),
the job fails and lists them; placement does not happen. slskd's downloads directory must be on
the same filesystem as the rule paths, like qBittorrent's. Cleaning up `<downloads>/convy`
after placement is left to you.

Before adding, Convy checks the per-job size limit (`jobs.max_size_gb`) and the free space in
the client's download directory (`jobs.min_free_space_gb` is kept free). Asking the user before
downloading is up to the agent's instructions, not the service.

### Books (OPDS catalogs, Flibusta)

[OPDS](https://specs.opds.io/) is the catalog format of e-book libraries (Flibusta, Calibre,
Project Gutenberg, …). The catalogs are sources of the `Convy.Sources.Opds` package (`flibusta`
and a catalog of your own; their settings are on the Sources page); Convy downloads their books:

```yaml
opds:
  downloads_path: /data/downloads/opds   # same filesystem as the rule paths (hard links)
```

- **Search.** A result is one book: `Authors — Title (year, language) [formats]`. Flibusta is
  searched by title and by author: the books of the authors found come back as results as well,
  so an agent searches for "Пикник на обочине" and "Стругацкий" as two variants. Searches are
  slow on Flibusta, so its timeout (the source's `timeout_sec`, 120 by default) replaces
  `search.source_timeout_sec` for it; results that arrived before the timeout are kept.
- **Formats.** `list_files` shows a book's formats as files (`Author - Title.epub`, `.fb2`,
  `.mobi`, …). `download` without `include` takes the first available of the source's preferred
  formats; if that one keeps failing (Flibusta converts EPUB on the fly and sometimes answers with
  a web page), the next one is tried. `include: ["*.mobi"]` picks a format explicitly, without
  fallback.
- **Downloading.** Convy downloads books itself, through the source (its hosts, proxy and
  credentials), one at a time, into `<downloads_path>/<source>/<book>/<Author - Title>/`, and
  unpacks FB2 archives when the source asks for it. A failed file is tried again after 1 and 5
  minutes (the job shows `stalled` meanwhile), then the job fails; so does a job whose source was
  removed or disabled. Unfinished downloads resume after a restart. The job is placed like any
  other: the rules see the category's client category as `Category` (`Provider == opds`), and
  `subpath` replaces the `Author - Title` folder. Cleaning up `downloads_path` after placement is
  left to you.

### Galleries (manga and comics sites)

Sites that serve galleries of pages (e-hentai, MangaDex, …) are the same extension packages
Shizuka installs; Convy uses their sources that can download. A gallery is downloaded by Convy
itself:

```yaml
gallery:
  downloads_path: /data/downloads/gallery   # same filesystem as the rule paths (hard links)
  # category: other            # for jobs started through the REST API without a category
  # parallel_pages: 2
  # page_timeout_sec: 120
```

- **Downloading.** A gallery goes into `<downloads_path>/<source>/<key>/<title>/<title>.cbz`,
  pages in parallel (`parallel_pages`); a failed page is retried after 1 and 5 minutes, then the
  job fails. Unfinished downloads resume after a restart. Without `gallery.downloads_path` the
  sources can be searched but nothing is downloaded.
- **Metadata.** A result carries the site's metadata as `properties` (title, tags, artists,
  language, pages, …), so a client such as Shizuka can import a gallery with its tags.

#### REST API for other services

Shizuka (its `Shizuka.Sources.Convy` provider) and similar clients use the gallery sources
through a small REST API behind the MCP key (`MCP__APIKEY`, as `X-Api-Key` or
`Authorization: Bearer`) and the IP allow-list; without the key it answers `503`.

| Method and path | What it does |
| --- | --- |
| `GET /api/v1/sources` | the gallery sources: `id`, `name`, `status`, `domains`, `nsfw`, `languages`, `defaultAgeRating`, `canSearch`, `filters` |
| `GET /api/v1/sources/{id}/search?q=&language=&page=&<filter>=` | a page of releases (`items`, `nextPage`); an empty `q` is the site's front page; any other parameter is a filter of the source's `filters` |
| `GET /api/v1/sources/{id}/resolve?url=` | the release a link of the site points to (`404` when the source has none) |
| `GET /api/v1/jobs?status=&limit=` | lists jobs, optionally filtered by status (default limit 20, max 100); `400` on unknown status |
| `POST /api/v1/jobs` `{ "sourceId", "contentId", "category"? }` | starts a download job (or returns the running one for the same release): `jobId` |
| `GET /api/v1/jobs/{id}` | `status`, `title`, `pagesDone`, `pagesTotal`, `sizeBytes`, `archiveReady`, `error` |
| `GET /api/v1/jobs/{id}/archive` | streams the CBZ once `archiveReady` is true (range requests supported) |
| `POST /api/v1/jobs/{id}/claim` `{ "force"? }` | claims a `handed_off` / `processing_failed` (or `processing` with `force: true`) job for post-processing (`200` camelCase job object, `404` unknown job, `409` invalid state / conflict) |
| `POST /api/v1/jobs/{id}/complete` `{ "cleanup"?, "path"? }` | marks a `processing` or `handed_off` job `completed` and optionally cleans up `<processing_path>/<job_id>` (`200` `{ "job", "cleanedUp" }`) |
| `POST /api/v1/jobs/{id}/fail` `{ "error", "cleanup"? }` | marks a `processing` or `handed_off` job `processing_failed` (`200` `{ "job", "cleanedUp" }`, `400` missing error) |
| `/api/captcha/…` | the API of the service of checks, relayed with Convy's key (see [Bot checks](#bot-checks-and-captchas)) |

Errors follow RFC 7807 `ProblemDetails` (`application/problem+json` with `type`, `title`,
`status`, `detail`) with `400` (a bad request: a missing parameter, a source that
does not browse asked without `q`, an unknown category), `401` (missing/invalid API key, or
the site refused the source's credentials), `403` (blocked IP, or the site asks to prove this
is not a robot: `challengeUrl` names the page, and `challengeId` the check that waits for a
person at the service of checks), `404`
(unknown source, job or link), `409` (the same release is already being downloaded by a job
Convy could not reuse), `502` (the site failed), `503` (API key unset or downloads are off: no
`gallery.downloads_path`) or `504` (the site timed out). A job started here is placed like any
other: the rules see the category's client category as `Category` (`Provider == gallery`).

#### Bot checks and captchas

A site behind Cloudflare or DDoS-Guard answers a script with a check («Just a moment...») instead
of its page; some sites ask for their own captcha. With a
[captcha-solver](https://github.com/xcfa/captcha-solver) set up, Convy hands these to it:

```yaml
captcha:
  url: http://captcha-solver:8191/
  key: …            # a key with the solve and solver scopes; a Docker secret: Captcha__key
  # wait_sec: 25    # how long a request waits for a check to be passed
  # profile: convy  # Convy's own browser profiles there: <domain>#convy.<source>
```

- **An extension's request** that gets a check is handed to the service (`POST /solve`). Its browser,
  on the same IP, usually passes it by itself; the request then goes again with the browser's
  cookies and User-Agent, for every extension from then on (only the check's own cookies, such as
  `cf_clearance`, are taken). A site that still shows the check to those cookies (it looks at the
  TLS too) is asked through the service's browser (`POST /fetch`). The extension's own cookies (a
  sign-in) go along in its own profile at the service and reach no other extension, no
  client of Convy and no other client of the service.
- **A check that needs a person** waits at the service for `wait_sec`; then the request fails
  with the check, which stays open there: a person passes it in Convy's web UI, in a client's
  window (Shizuka's banner) or from the service's notification, and the next request takes its
  cookies. A call of
  the REST API (and a search) waits only as long as its source's time allows and answers `403` with
  `challengeId`. A site's own captcha an extension reports is handed to the service the same way.
- **Clients.** `/api/captcha` relays the service's API with Convy's key, behind the MCP key and
  the IP allow-list: Shizuka set up with `http://convy:8080/api/captcha/` and Convy's MCP key
  registers its tabs as solvers and shows the page of a check through Convy, while the cookies
  stay with Convy, which is the one that talks to the sites. A client cannot name Convy's own
  profiles, and answers about Convy's checks come without their cookies. A reverse proxy in
  front of Convy must pass WebSockets on `/api/captcha/`.
- **The web UI.** While it is open, its tab is a solver at the service for the extensions' domains:
  a check that needs a person is a banner under the top bar, and «Pass» opens a window with the
  page of the check in the service's browser (clicks, the wheel and keys go there). The tab's
  sockets (`/api/ui/captcha/`) are behind the UI's sign-in and take only the window's messages;
  a reverse proxy must pass WebSockets there too.

Without `captcha.url` a check is reported as the source's error («asks to prove this is not a
robot»), and a gallery download retries it like any other failure.

## Sources (extension packages)

Every source is an extension package: a `.zip` (or a single `.dll`) in `extensions.path`, loaded
at startup and on install, each in its own load context. One package format, index and loader
(`Shizuka.Sources.Hosting`) serve both Convy and [Shizuka](https://github.com/xcfa/shizuka):

- **Sites** (e-hentai, MangaDex, nhentai, …) implement Shizuka's API, `Shizuka.Sources.Abstractions`.
  Shizuka imports their metadata; Convy uses their sources that can download (galleries).
- **Convy's own sources** (`Convy.Sources.Prowlarr`, `Convy.Sources.Slskd`, `Convy.Sources.Opds`)
  implement `Convy.Sources.Abstractions`, built on the same API. Shizuka does not load them: the
  index marks them `"apps": ["convy"]` and their `requires` names Convy's API.

The packages are published from [xcfa/common-packages](https://github.com/xcfa/common-packages),
with an `index.json` that lists them; its README documents each package's settings.

### The Sources page

The web UI's **Sources** tab lists the installed packages with their sources (a provider such as
Prowlarr with the sources it lists), their state and the reason a source cannot be used; it
installs, updates and removes packages from the indexes or from a file, and edits a source's
settings: its own values (secrets are never shown back, only "saved"), a sign-in for sites that
have one, a proxy and a timeout. Changes apply at once (a proxy needs a restart). The page saves
into the settings database, over `configuration.yml`; the same can be written there:

```yaml
extensions:
  path: /data/extensions          # the default
  # trusted: false                # true skips the package audit: only for packages you built yourself
  indexes:                        # shown read-only on the page; more can be added there
    - url: https://example.org/packages/index.json
      # username: …  password: …  # basic authentication, or token: … (a bearer token)
  settings:                       # per source or provider, by its id
    prowlarr:
      values:                     # its own settings, as its manifest lists them
        url: http://prowlarr:9696
        api_key: …                # a Docker secret: Extensions__settings__prowlarr__values__api_key
    e-hentai:
      # enabled: true
      proxy: socks5://tor:9050    # optional
      timeout_sec: 60
      values:
        cookies: ipb_member_id=…; ipb_pass_hash=…
```

A source's id is its manifest's (`slskd`, `flibusta`, `e-hentai`); a provider's sources are
`<provider>-<id>` (`prowlarr-12`), and their only setting is on/off. The About page and the
Database tab never show the values the page saved.

- **Index.** The page lists the packages of every index that are for Convy (`apps`), marks the
  ones this Convy cannot load (an older API, or a missing `requires`) and checks a download
  against the index's `sha256`. An update replaces the package and keeps the old one if the new
  one fails to load.
- **Audit.** A package from outside is checked before it is loaded: every DLL's metadata is read
  and a package that opens its own connections (`HttpClient`, sockets), touches files, processes,
  the environment or native code, or loads assemblies by name is refused and shown as a problem.
  A source talks to its sites only through the HTTP client the host gives it, which allows the
  domains of its manifest (or of the address it was set up with) alone, every hop of a redirect
  included, and applies the source's rate limit, proxy and timeout.

### Writing a source

A site is written as for Shizuka (`docs/sources.md` there; `Shizuka.Sources.Testing` tests it).
A source of Convy's own API is a class library referencing `Convy.Sources.Abstractions` (NuGet,
GitHub Packages, tag `sources-api-v*`) with `ExcludeAssets="runtime"`, the host provides it:

- a public `ContentSource`: `Manifest` (Shizuka's `SourceManifest`: id, name, domains, settings),
  `Protocol` (`Torrent`, `Soulseek`, `Files`), `SearchAsync(ContentQuery)` (the query, the
  category and its `options` for this source), `ResolveAsync` (a `TorrentRelease`,
  `SoulseekRelease` or `FilesRelease`), optionally `CheckAsync` (why it cannot be used now),
  `ListFilesAsync` (otherwise Convy derives the files from the release) and `FetchHeaders`
  (sent when Convy fetches a `.torrent` or a book for the source);
- or a public `ContentSourceProvider` listing such sources from one connection (Prowlarr's
  indexers).

The host's `ISourceContext` gives the HTTP client, the settings and the log, as for a site.
`Tests/Convy.Tests.ContentExtension` is a complete example of all three protocols and a provider.

## Jobs and placement

Downloads started by the agent (see [MCP](#mcp-search-and-download)) become **jobs**. The
download is added to its client right away; once the client finishes, the sync worker
places the files with hard links and the job is `completed` — "files are in place", not
just "the client is done". Seeding continues from the original location.

| Status | Meaning |
| --- | --- |
| `queued` | Added, not downloading yet (client queue, peer queue, fetching metadata) |
| `downloading` | Downloading |
| `stalled` | No progress for `jobs.stalled_after_min` minutes (no seeds, peer offline), or a client problem that may clear (qBittorrent `error` / `missingFiles`); time in a queue does not count |
| `placing` | The client finished; placement waits for a sync cycle or a retry |
| `handed_off` | Downloaded and staged for post-processing by an external agent |
| `processing` | Claimed by a post-processing agent |
| `completed` | Files are at the target path (or post-processing completed) |
| `failed` | Client error, peer refusal, or `jobs.max_placement_attempts` exhausted |
| `processing_failed` | Post-processing failed; can be re-claimed with `claim_job` / `POST /api/v1/jobs/{id}/claim` |
| `cancelled` | Cancelled with `cancel_job`; for active downloads data and links are kept, and for post-processing the staging folder is cleaned up without touching seeding files |

A job can hold **several releases**: `download` with `releases` (e.g. three albums the user
asked for at once) starts one job, one `job_id`, instead of one per result. Each release is a
separate download with its own sub-path and selection and is placed on its own as soon as it
finishes; the job combines them:

- **status**: while any release is active the job is active (`downloading` if one downloads,
  else `stalled`, `queued`, `placing`); once all are done it is `failed` if one failed, else
  `cancelled` if one was cancelled, else `completed`;
- **progress and size** add up; the path is the directory holding every release;
- one `job_status` webhook per change of the job's status, not per release; `get_jobs` and the
  web UI list the releases with their own status;
- `cancel_job` stops every unfinished release.

Before anything is added, every release is checked (result, sub-path, duplicates, the size
limit against the total, free space); one problem rejects the whole request. A release the
download client then refuses is reported under `failed` and the job goes on with the rest.

A job may carry a `subpath` chosen by the agent. Where the files go depends on whether a
rule matches (the job's category is visible to the rules as `Category`) and on the sub-path:

| Rule | `subpath` | Result |
| --- | --- | --- |
| matches | given | `rule path / subpath`; the sub-path replaces the download's root folder |
| matches | — | `rule path` with the original structure, as for manual downloads |
| none | given | `save path / subpath`, inside the client's download directory |
| none | — | files stay where they are; the job is completed |

Replacing the root folder: `Movie.2019.2160p.WEB-DL/movie.mkv` with `subpath = "Movie (2019)"`
lands in `<rule path>/Movie (2019)/movie.mkv`; a single-file download goes straight into the
sub-path. Only selected files are linked (qBittorrent files with priority 0 are skipped).

A download that already lies inside the matching rule's folder (a client that saves into the
library, or `opds.downloads_path` inside a rule's path) is **not linked**: a link would only
give its files a second name in the same library. The files count as placed where they are,
and a sub-path is not applied. Downloads added by hand are treated the same way.

A download belongs to one job at a time: requesting a download that already has an unfinished
job is rejected with that job's id. A download that was placed before (by a rule, or by an earlier
job) is linked again to the new job's target. Paths a client reports that would leave the save
or target directory (`..` in a peer's folder name) are never linked.

A sub-path must be relative, use `/` as separator, contain no `.`/`..`/empty segments, no
control characters and none of `<>:"|?*`, have segments of at most 255 bytes, and stay inside
its base directory after resolving symbolic links. An invalid sub-path is rejected, never
corrected silently. Manual downloads (without a job) are handled exactly as before.

### Jobs with an instruction

Some downloads need work before they belong in the library: albums tagged with beets, books
converted to one format and style. Such a job carries an **instruction**, from the agent's
`download` request (`instruction`), from the matching rule (`instruction:` in `rules.yaml`), or
both: the rule's comes first, the request's is appended.

A job with an instruction is **handed off** into a closed post-processing loop instead of
placed directly:

1. Once downloaded, its files are staged into `<jobs.processing_path>/<job_id>/` (or
   `<jobs.processing_path>/<job_id>/<release_id>/` for multi-release jobs to avoid filename
   collisions) using **Linux copy-on-write reflinks (`ioctl(FICLONE)`)** with automatic
   fallback to full file copies when the filesystem does not support reflinks or spans mounts.
   Because staged files are isolated from the seeding files, tools that edit files in place
   (tag editors, beets, converters) never corrupt the torrent being seeded. Without
   `jobs.processing_path`, files stay where the client put them.
2. The job transitions to `handed_off` (not `completed`), and its `job_status` webhook carries
   `instruction`, `path` and `files` (what to process) and `destination`: where the rule would
   have put them, with the sub-path (`null` when no rule matches). For multi-release jobs, the
   `handed_off` event fires once all releases finish downloading/placing.
3. A processing agent discovers waiting jobs via the `job_status` webhook, `get_pending_jobs`
   (MCP), or `GET /api/v1/jobs?status=handed_off` (REST), then drives the loop:
   - **Claim**: `claim_job` / `POST /api/v1/jobs/{id}/claim` transitions `handed_off` (or
     `processing_failed`, or `processing` with `force: true`) to `processing` using optimistic
     concurrency (`409` on conflict).
   - **Complete**: `complete_job` / `POST /api/v1/jobs/{id}/complete` transitions `processing` (or
     `handed_off`) to `completed`, updates `path` (from `path` if given, else `destination`),
     and cleans up `<processing_path>/<job_id>` when `cleanup` is enabled (defaults to `true`
     when `destination` or `path` is set, and `false` otherwise unless `cleanup: true` is
     passed explicitly).
   - **Fail**: `fail_job` / `POST /api/v1/jobs/{id}/fail` transitions `processing` (or
     `handed_off`) to `processing_failed` with `error` (`cleanup` defaults to `false` so the
     job can be re-claimed).
   - **Cancel**: `cancel_job` / Web UI Cancel on a `handed_off` or `processing` job marks it
     `cancelled` and cleans up `<processing_path>/<job_id>` without stopping or touching the
     seeding download.

The `download` response and the job's events from `queued` on already show the instruction and
the expected `destination`, a forecast like `expected_path`; both are settled when the files are
handed off.

```yaml
jobs:
  processing_path: /data/downloads/pending-processing   # Btrfs/XFS on same mount for instant CoW reflinks; falls back to copies otherwise
```

### Immediate placement

The sync interval only decides how quickly finished downloads are placed. To place them
right away, call `POST /api/v1/sync/queue`: it queues a cycle outside the schedule (a call
during a running cycle starts another one right after it). It fits qBittorrent's *Run
external program on torrent finished* option:

```bash
curl -fsS -X POST http://convy:8080/api/v1/sync/queue
```

## Health check

`GET /health` reports whether Convy's own SQLite database is reachable and whether the
storage layout allows hard links. It returns `200` with `"status": "Healthy"` when the
database responds and `503` with `"status": "Unhealthy"` when it does not:

```json
{
  "status": "Healthy",
  "checks": [
    { "name": "database", "status": "Healthy", "description": "Database is reachable." },
    { "name": "storage", "status": "Healthy", "description": "Rule paths share a filesystem with the download directories." }
  ]
}
```

Whenever the rules are (re)loaded, Convy checks that every rule path is on the same mount as
every download directory of every client, and that those directories are visible inside the
container. Problems are logged as errors and turn the `storage` check (and the overall
status) into `Degraded`, which still answers `200`.

## Web UI

Convy serves a small web interface at `/`:

- **Overview** — sync state (schedule, last cycle, "Sync now"), every downloader with the
  outcome of its last read, search sources, the storage-layout check, job counts, version.
- **Jobs** — the agent's jobs with live progress, filtered by status; a job with several
  releases unfolds into them; active ones can be cancelled (downloaded data and links are kept).
  **Logs** opens the job's log entries.
- **Logs** — the last 5000 log entries kept in memory, followed live, filtered by level, text
  and job. Every entry about a job carries its id, also those of the downloader that only know
  the item (queued, downloaded into …), so a job's story reads in one place: added, downloaded,
  each failed placement attempt with what is missing and why. Entries can be grouped by job and
  shown as lines, as plain text like the log files, or as JSON Lines with the structured
  properties (`JobId`, `ItemRef`, `Attempt`, …), each ready to copy. The full log stays in the
  console and the log files.
- **Sources** — the extension packages and their sources: install, update and remove them from
  the indexes or a file, switch sources on and off, edit their settings and sign in (see
  [The Sources page](#the-sources-page)).
- **Database** — every table read-only, with search, sorting and paging. Values that hold
  secrets are never sent: a search result's content id (a Prowlarr link contains the API key)
  is left out, the settings the Sources page saved are masked and not searched, and binary columns (`.torrent` files) are shown only as their size.
- **Webhooks** — every webhook with its events, rule filter, parameters and headers. Webhooks
  can be added, edited, switched off and deleted here; they are stored in the database and used
  together with those from `configuration.yml`, which are shown read-only. Header values are
  write-only: the page shows the names, and a header left empty keeps its value. Any webhook,
  saved or still in the editor, can be **tested**: Convy sends sample data for the chosen event
  (`linked`, `job_status`, `source_error`) with the webhook's parameters and headers applied and
  an `X-Convy-Test: true` header, and shows the URL, the body sent, the status, the time and the
  answer.
- **Rules** — `rules.yaml` as it is now, with syntax highlighting (YAML and the condition
  language), next to the rules in effect and the properties each one reads. If the file
  cannot be loaded, the error is shown and the previous rules stay in effect. Read-only: edit
  the file to change the rules.
- **About** — the version and commit, runtime and system, the outgoing proxy (see
  [Connecting](#connecting)), the search sources (status,
  protocol, the downloader of their results, request timeout, and which categories search
  each one and in what place), with warnings for what keeps search from working: a provider
  that cannot list its sources, a category listing an unknown or disabled source, a category
  left without sources, results no downloader can fetch. Then the paths Convy uses (database,
  rules, sign-in keys, book downloads) with whether they exist, the configuration sources in
  the order they apply, and Convy's settings as they are in effect with the source of each
  (`configuration.yml`, environment, Docker secret, …). Passwords, API keys, secrets and
  credentials inside URLs are hidden; "Copy for a bug report" copies all of it as text.

The Overview and About pages never wait for a source: Convy lists the search sources in the
background, right after a start and then whenever the list is older than five minutes, and the
pages show the last list (for a few seconds after a start, "Listing the sources…").

The UI is **off until sign-in is configured**. Users sign in with OpenID Connect; Convy is
tested against Authelia's behaviour, but any provider with the authorization-code flow works.
Only `/`, its assets and `/api/ui` are protected this way: `/mcp`, `/api/v1/sources`,
`/api/v1/jobs` and `/api/captcha` keep the API key, and `/health` and the rest of `/api/v1`
stay behind the IP allow-list alone, so hooks and the agent need no sign-in. The IP
allow-list applies to the UI as well.

| Setting | Purpose |
| --- | --- |
| `UI__OIDC__AUTHORITY` | The provider, e.g. `https://auth.example.com` (Authelia's root URL). |
| `UI__OIDC__CLIENTID` | The client id registered at the provider. |
| `Ui__Oidc__ClientSecret` | The client secret. Pass it as a **Docker secret** with this name. |
| `UI__PUBLICURL` | The address users open, e.g. `https://convy.example.com`. Needed behind a reverse proxy, so the sign-in callback and cookies use the public scheme and host. Convy must be served at the root of that host. |
| `UI__OIDC__ALLOWEDGROUPS__0`, `__1`, … | Optional: only members of these groups get in (others see "Access denied"). Without it any user the provider lets through is accepted. |
| `UI__OIDC__LOGOUTURL` | Optional: where "Sign out" goes after ending Convy's session, e.g. `https://auth.example.com/logout`; Convy adds `rd=<public url>`. Without it only Convy's session ends. |
| `UI__OIDC__SCOPES__0`, … | Optional: scopes to request; default `openid profile email groups`. |
| `UI__OIDC__REQUIREHTTPSMETADATA` | `true` by default. Only turn off to test against a provider on plain HTTP. |
| `UI__SESSIONLIFETIME` | How long a sign-in lasts without using the UI, as `days.hh:mm:ss`: `30.00:00:00` (the default), `7.00:00:00`, `12:00:00`. Every visit renews it, and it survives browser restarts. 5 minutes to 400 days. |
| `UI__AUTH` | `oidc` (default) or `none`: no sign-in at all, the UI is protected by the IP allow-list only. |

These settings are read at startup. The startup log says which mode the UI is in, or why it
is off. The secret in docker-compose:

```yaml
services:
  convy:
    environment:
      UI__PUBLICURL: "https://convy.example.com"
      UI__OIDC__AUTHORITY: "https://auth.example.com"
      UI__OIDC__CLIENTID: "convy"
    secrets:
      - source: convy_oidc_secret
        target: Ui__Oidc__ClientSecret   # read from /run/secrets/Ui__Oidc__ClientSecret

secrets:
  convy_oidc_secret:
    file: ./secrets/convy_oidc_secret
```

### Authelia client

Register Convy in Authelia's `identity_providers.oidc.clients` (Authelia 4.38 or newer):

```yaml
- client_id: 'convy'
  client_name: 'Convy'
  client_secret: '$pbkdf2-sha512$310000$...'   # digest of the secret given to Convy
  public: false
  authorization_policy: 'two_factor'
  redirect_uris:
    - 'https://convy.example.com/signin-oidc'
  scopes: ['openid', 'profile', 'email', 'groups']
  response_types: ['code']
  grant_types: ['authorization_code']
  require_pkce: true
  pkce_challenge_method: 'S256'
  token_endpoint_auth_method: 'client_secret_post'   # required: Convy sends the secret in the body
  consent_mode: 'pre-configured'
  pre_configured_consent_duration: '1 month'
```

Generate the secret and its digest with
`authelia crypto hash generate pbkdf2 --variant sha512 --random --random.length 72 --random.charset rfc3986`:
the random password goes into Convy's Docker secret, the digest into `client_secret`.

Things that commonly go wrong:

- **`token_endpoint_auth_method`** must be `client_secret_post`. Authelia's default for a
  confidential client is `client_secret_basic`, and the sign-in then fails with
  `invalid_client`.
- **The redirect URI** must match exactly. It is `<UI__PUBLICURL>/signin-oidc`; without
  `UI__PUBLICURL` behind a proxy Convy would build an internal `http://…` address.
- **Groups**: Authelia 4.39+ puts groups and the user name only into the userinfo response;
  Convy reads them from there, nothing to configure.
- **Sign-out**: Authelia has no OIDC end-session endpoint. Set `UI__OIDC__LOGOUTURL` to
  `https://auth.example.com/logout` to end the Authelia session too (Authelia only follows
  `rd` to an https address inside its cookie domain).
- **Convy must reach Authelia by its public URL** (discovery, keys, token exchange) and
  trust its certificate. Inside Docker, give the reverse proxy a network alias for the
  Authelia host name.
- **Forward auth in front of Convy** (nginx `auth_request` / Traefik `forwardAuth` to
  Authelia) is a second sign-in on top of Convy's own. Pick one: either leave the Convy host
  out of forward auth (Convy signs users in itself), or keep forward auth and run Convy with
  `UI__AUTH=none`. With both, the proxy checks `/signin-oidc` too and sends Authelia the
  callback URL and the cookies; if that request outgrows Authelia's read buffer (`small read
  buffer. Increase ReadBufferSize` in its log, `auth request unexpected status: 431` in
  nginx's), the browser gets a 500. Convy keeps that request small — the `state` parameter
  is a short key (the sign-in state stays on the server) and every callback clears the
  cookies of earlier, abandoned sign-ins — but `server.buffers.read` in Authelia can also be
  raised. Either way, keep `/mcp`, `/api/v1`, `/api/captcha` and `/health` out of forward auth:
  the agent and hooks cannot sign in.

Sessions last 12 hours (sliding). The keys that protect the session cookie are stored next
to the database in `keys/` (e.g. `/var/lib/convy/keys`), so keep that directory on the
volume or every restart signs everyone out.

## Running

1. Copy `.env.example` to `.env` and fill in your qBittorrent details. `.env` is
   git-ignored and never committed.
2. Provide a `config/rules.yaml` with your rules.
3. Start it:

```bash
docker compose up -d --build
```

### Example docker-compose.yml

A minimal deployment using the published image. The single `/data` mount is what makes hard
links work (see [Storage layout](#storage-layout-one-filesystem-for-downloads-and-destinations)).

```yaml
services:
  convy:
    image: ghcr.io/xcfa/convy:latest
    container_name: convy
    restart: unless-stopped
    environment:
      # Optional — matches the default baked into the image; override to relocate the db.
      ConnectionStrings__SQLite: "Data Source=/var/lib/convy/convy.db"
      QBITTORRENT__URL: ""
      QBITTORRENT__USERNAME: ""
      QBITTORRENT__PASSWORD: ""
      QBITTORRENT__SYNCINTERVAL: "01:00:00"
    volumes:
      # One filesystem holding downloads AND media as subfolders, mounted at the SAME
      # absolute path qBittorrent uses for its save path.
      - /srv/media-stack:/data
      # User config: routing rules (rules.yaml) and webhooks (configuration.yml)
      - ./config:/app/config:ro
      # Persist the database. Optional — without it the db is ephemeral.
      - convy-db:/var/lib/convy
    healthcheck:
      # Probes /health, which reports unhealthy only when the SQLite database is
      # unreachable (see Health check above). NOTE: the base aspnet image ships no
      # curl/wget — either bake one in (RUN apt-get update && apt-get install -y curl)
      # or drop this block and probe /health from an external monitor instead.
      test: ["CMD", "curl", "-fsS", "http://localhost:8080/health"]
      interval: 30s
      timeout: 5s
      retries: 3
      start_period: 10s

volumes:
  convy-db:
```

Notes:

- **qBittorrent must mount the same storage at the same path.** If qBittorrent runs in
  another container/host, give it the same `/srv/media-stack:/data` mount and let it save
  under `/data/downloads/...`. Convy then links into `/data/media/...` on the same filesystem.
- The destinations in `rules.yaml` must live under that same mount (e.g. `/data/media/...`).
- The image runs as **root** by default and needs no mounts to start. To run as a non-root
  user, set `user:` in compose — then it's on you to make `/var/lib/convy` (the db) and the
  `/data` tree writable by that uid (e.g. `chown` them, or use volumes owned by it).
- The `healthcheck` probes from inside the container (loopback), so it passes the IP
  allow-list with the built-in defaults. Remove the block if you don't add curl to the image.

## Building and testing

Requires the .NET 10 SDK. `Shizuka.Sources.Abstractions` and `Shizuka.Sources.Hosting` come from
GitHub Packages, which NuGet reads only with a token: put a personal access token with
`read:packages` into `PACKAGES_TOKEN` (see `nuget.config`). CI and the image build take it from
the repository secret `PACKAGES_TOKEN` (`docker build --secret id=packages_token,env=PACKAGES_TOKEN`),
or, without the secret, use the job's own token: then each of the two packages must let this
repository in (package settings, «Manage Actions access»).

```bash
export PACKAGES_TOKEN=…
dotnet build Convy.slnx
dotnet test Convy.slnx
```

The web UI lives in `frontend/` (React, TypeScript, Vite) and needs Node.js 24. `npm run build`
writes it into `src/Convy/wwwroot`, where Convy serves it from; the Docker image builds it in
its own stage. For UI work, run Convy (`dotnet run --project src/Convy`) and the Vite dev
server, which forwards the API to it:

```bash
cd frontend
npm ci
npm run dev
```

The UI also runs without Convy, on example data (`frontend/src/mocks`):

```bash
npm run dev:mock    # the whole UI on the Vite dev server; a page reload brings the data back
npm run storybook   # every page and its states at http://127.0.0.1:6006
```

Both use the same fake backend: [MSW](https://mswjs.io) answers `/api/ui/*`, the sign-out and the
sockets of the bot checks in the browser, and actions change its data. A request it has no answer
for fails with an error in the console: add a handler to `src/mocks/handlers.ts`. A story changes
the backend with the `mock` parameter. `npm run build-storybook` writes a static Storybook to
`frontend/storybook-static`. The built UI contains nothing of this.

The worker script `mocks-public/mockServiceWorker.js` belongs to the installed version of MSW.
After an update of MSW, generate it again and commit it:

```bash
npx msw init mocks-public --no-save
```

The expression language is generated from an ANTLR grammar at build time; the build task
downloads a JRE automatically the first time, so no separate Java installation is needed.

## Project layout

| Project | Responsibility |
| --- | --- |
| `Convy` | ASP.NET host: the polling worker, dependency injection, HTTP endpoints |
| `frontend` | the web UI (React + Vite), built into `src/Convy/wwwroot` |
| `Convy.Services` | downloaders (qBittorrent, slskd, OPDS books, galleries behind `IDownloader`), the extension host and the Sources page's service (`Extensions/`), the client of the service of checks (`Captcha/`), sync cycle, file linking, state tracker, webhook notifier |
| `Convy.Sources.Abstractions` | Convy's API for extensions (`ContentSource`, `ContentSourceProvider`), built on `Shizuka.Sources.Abstractions`; a NuGet package for their authors |
| `Convy.Sources.Contracts` | what the host's services see of a source (`IContentSource`, `IGallerySource`, `SearchRequest`, payloads) |
| `Convy.Sources` | torrent metadata (.torrent parsing, magnet metadata from DHT), the slskd client of the downloader |
| `Convy.Mcp` | MCP tool definitions, a thin layer over the services |
| `skills/convy` | the agent skill: how to search, choose releases and download through the MCP tools |
| `Convy.PathExpressions` | the rule language: ANTLR grammar, expression tree over item properties, mapping-file loader |
| `Convy.Data` | EF Core (SQLite) entities and migrations |
| `Convy.Infrastructure` | low-level helpers (the native hard-link wrapper) |
| `Tests/*` | unit tests for the rule language and the state tracker; `Convy.Tests.TestExtension` (a site) and `Convy.Tests.ContentExtension` (Convy's own API) — extensions over fake sites the tests load; `Convy.Tests` — the host's endpoints (the relay of checks) over a test server |
