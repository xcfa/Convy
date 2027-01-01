---
name: convy
description: Find and download movies, series, music, books and other media through the Convy MCP server (tools get_categories, get_sources, search, search_next, list_files, download, get_jobs, get_job, get_pending_jobs, claim_job, complete_job, fail_job, cancel_job; resources convy://categories, convy://sources, convy://rules, convy://jobs/{id}; prompts convy_media_guide, convy_release_selection). Use whenever the user asks to find, download or check on media, post-process handed-off jobs, or mentions Convy, trackers, torrents or Soulseek.
---

# Convy: finding and downloading media

Convy searches configured sources (trackers via Prowlarr, Soulseek, OPDS book catalogs,
gallery/manga sites), downloads with the matching client and, once finished, hard-links the
files into the media library by its routing rules. **Choosing the release is your job**;
Convy does not judge release names. You never see URLs, magnets or credentials — only opaque
ids (`r_…` results, `s_…` searches, `j_…` jobs).

Talk to the user in their language. Show releases as short readable lines, never raw JSON.

## Dynamic context (MCP Resources & Prompts)

Do not hardcode categories, rules, limits or quality preferences. Load them live from Convy:

- **MCP Prompts**:
  - `convy_media_guide(category?)` — live categories, placement rules, operational limits, and
    user release preferences from `configuration.yml`.
  - `convy_release_selection(category)` — focused selection criteria, `path_hint`, rules and
    preferences for one category.
- **MCP Resources**:
  - `convy://categories` — configured categories, `path_hint` and sources in priority order.
  - `convy://sources` — active sources with protocol and status.
  - `convy://rules` — active placement rules (`version`, conditions, destinations, instructions).
  - `convy://jobs/{id}` — live state of one job (e.g. `convy://jobs/j_42`).

## Workflow

1. **Load context & pick category.** Read `convy_media_guide` (or `convy://categories` /
   `get_categories`) once per conversation. Pick the category matching the request; ask only if
   two fit equally. Remember its `path_hint` and preferences.
2. **Search.** Call `search(category, queries, sources?, limit?)` with up to 3 title variants
   (original title, localized title, alternate spelling like `Spider-Man` / `Spiderman`). Add
   the year only when the title is generic. For music: `Artist Album`. For series: search the
   show, not one episode. For books (OPDS): include the author's surname as a variant; searches
   may take up to two minutes (progress notifications keep the request alive).
3. **Read and paginate results.**
   - `sources[].status`: `ok` / `empty` are normal; `timeout`, `auth_failed`, `challenge`, `error`
     mean a source did not answer (`challenge` may include `challenge_url` and `challenge_id`
     when a bot check or captcha is required). Mention it briefly if it may hide the release.
   - `offset`, `next_offset`, `total`: if `next_offset` is non-null, more cached results exist
     for the current batch — call `search_next(search_id, offset: next_offset, limit?)`.
   - `has_more_sources: true`: call `search_next(search_id)` (without `offset`, or after
     exhausting cached pages) to query the next batch of sources.
   - `has_more` is `true` whenever `next_offset != null || has_more_sources`.
4. **Choose a release.** Follow the live preferences from `convy_release_selection(category)` /
   `convy_media_guide`. Inspect `title`, `size_bytes`, `file_count`, `availability` (omitted
   when unavailable: torrents have `seeders`/`leechers`; Soulseek has `free_slot`,
   `queue_length`, `speed_bytes_per_sec`), and `properties` (optional source metadata when
   present). Avoid 0-seeder torrents. If no release satisfies the
   user's preferences, show the closest options and ask rather than downgrading silently.
   - **Books (OPDS):** Convy picks EPUB (falling back to FB2); use `include: ["*.mobi"]` for
     another format.
   - **Galleries / comics / manga:** downloaded as CBZ; `include`/`exclude` are ignored.
5. **Check files** with `list_files(result_id, path?, glob?, offset?)` when structure matters
   (season packs, multi-disc albums, discographies, extras, or partial downloads). Without
   `path` you get the top level summarised per folder; `path` expands one directory; `glob`
   (`**/*.mkv`) lists matching files. `status: "timeout"` means metadata could not be obtained:
   pick another result or download whole (without `include`/`exclude`).
6. **Confirm.** Present your pick in 1–2 lines (title, quality/format, size, why) plus up to
   two alternatives, and ask the user to confirm. Never call `download` without confirmation.
   One confirmation may cover several releases requested together.
7. **Download.** Call `download(category, releases, instruction?)` where `releases` is always a
   non-empty array of `{ result_id, subpath?, include?, exclude? }`:
   - Single release: `releases: [{ result_id: "r_...", subpath: "..." }]`.
   - Multiple releases in one category (e.g. several albums or seasons): pass them together in
     `releases` so they form **one** job with one status and one notification. Use separate
     calls for different categories.
   - Releases rejected by a downloader appear in `failed`; tell the user.
   - Report `job_id`, `expected_path` (a forecast; rules re-evaluate on placement) and `rule`.
     When `rule` is `null`, files stay in the downloader's folder; say so.
   - When post-download processing is requested (format conversion, retagging, cleanup), write
     it in `instruction`. Files are then handed off for processing instead of placed; mention
     that processing follows.
8. **Follow up.** Use `get_job(job_id)` (or read `convy://jobs/{id}`) to inspect a specific
   job, and `get_jobs(status?, limit?)` to list recent jobs. Do not poll in a loop.

## Sub-path

`subpath` replaces the release's root folder relative to the rule's library folder
(`Dune.2021.2160p.BDRip/` → `Dune (2021)/`). Build it from the category's `path_hint` using
real values (e.g. `Dune (2021)`, `Evanescence/2003 - Fallen`).

Rules: relative path, `/` separator, no `..`, no empty segments, none of `<>:"|?*`. Replace `:`
in titles with ` -` (`Mission - Impossible (1996)`). Invalid subpaths are rejected, never
auto-fixed. Omit `subpath` only when the category has no `path_hint`.

## File selection

`include` / `exclude` take globs or exact paths relative to the result root as shown by
`list_files`; `exclude` applies after `include`. Without them everything is downloaded.

- One season of a pack: `include: ["Season 02/**"]` (use the real folder name).
- One album of a discography: `include: ["2003 - Fallen/**"]`.
- Skip samples: `exclude: ["**/*sample*"]` when `list_files` shows them.

A pattern matching no file fails with `file_selection_empty` — verify names with `list_files`.

## Jobs

| Status | Meaning | What to tell or do |
| --- | --- | --- |
| `queued` | Added, waiting (client queue, peer queue, metadata) | Normal at the start |
| `downloading` | In progress | Report `progress` and speed |
| `stalled` | No progress for a while (no seeds, peer offline) | Offer to wait, pick another result, or cancel |
| `placing` | Downloaded, waiting for placement | Normal; takes up to one sync cycle |
| `handed_off` | Downloaded and staged at `path` waiting for a post-processing agent | Claim with `claim_job` (or tell the user it awaits processing into `destination`) |
| `processing` | Claimed by an agent for post-processing | Wait for completion, or re-claim with `claim_job(job_id, force: true)` if stuck |
| `completed` | Placed at `path` (or post-processing completed) | Done |
| `failed` | Client error, peer refusal, placement failed | Quote `error`; offer another result |
| `processing_failed` | Post-processing failed (`error` explains why) | Quote `error`; retry with `claim_job` if staged files remain |
| `cancelled` | Cancelled by `cancel_job` | — |

Multi-release jobs list per-release states under `releases`. Call `cancel_job` only when the
user asks; for active downloads it stops unfinished releases and keeps downloaded data and
created links, and for `handed_off` / `processing` jobs it cancels post-processing and cleans
up the staging folder without touching seeding files.

## Post-processing

Jobs with an `instruction` (from `download` or a matching rule) are isolated in
`<processing_path>/<job_id>/` (or `<processing_path>/<job_id>/<release_id>/` for multi-release
jobs) via copy-on-write reflinks (`FICLONE` on Btrfs/XFS) with automatic fallback to copies, so
seeding files are never modified in place when the agent edits staged files.

Processing agents drive the closed-loop lifecycle via MCP tools (or the matching REST API under
`/api/v1/jobs`):

1. `get_pending_jobs(limit?)` — list `handed_off` jobs with their `instruction`, staged `path`,
   and `destination`.
2. `claim_job(job_id, force?)` — atomically transition `handed_off` (or `processing_failed`, or
   `processing` with `force: true`) to `processing`.
3. Process the files at `path` and place outputs into `destination` (or another final path).
4. `complete_job(job_id, cleanup?, path?)` — transition `processing` (or `handed_off`) to
   `completed`, record `path` (defaulting to `destination`), and clean up the staging folder
   (`cleanup` defaults to `true` when `destination` or `path` is set, and `false` otherwise).
5. `fail_job(job_id, error, cleanup?)` — transition `processing` (or `handed_off`) to
   `processing_failed` with `error` (`cleanup` defaults to `false` so the job can be re-claimed).

## Errors

Tool errors set `isError: true` and return `structuredContent: { code, message, details? }`.
Branch on `code` instead of parsing text:

| `code` | Meaning & action |
| --- | --- |
| `duplicate_job` | Already downloading (`details.existing_job_id`); inspect with `get_job` |
| `size_limit_exceeded` / `insufficient_space` | Exceeds job limit or free disk space; inform user and offer a smaller release |
| `expired` | Search or result id expired; run `search` again |
| `not_found` | Unknown job id or directory path |
| `file_list_timeout` | Metadata unavailable; download without `include`/`exclude` or pick another result |
| `file_selection_empty` | `include`/`exclude` matched no files; inspect with `list_files` |
| `no_sources` / `source_unavailable` | No active source available; inspect with `get_sources` / `convy://sources` |
| `invalid_subpath` | Subpath violates rules; fix it and retry |
| `unknown_category` / `invalid_argument` | Fix input parameters (`details.available` lists valid categories) |
| `search_busy` | Concurrent `search_next` advanced the cursor; retry `search_next` |
| `invalid_state` | Job is in an invalid status for the operation (e.g. already terminal, already claimed, or raced with another caller) |
| `source_timeout` / `source_error` / `downloader_error` | Upstream source or downloader failure; report `message` and offer alternatives |
| `internal_error` | Unexpected server error; report and check Convy logs |

Do not retry a failing `download` blindly; inspect `code` and `message` first.
