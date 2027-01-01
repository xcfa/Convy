using System.ComponentModel;
using System.Text.Json.Serialization;
using Convy.Services.Media;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Convy.Mcp;

/// <summary>
/// The MCP tools of Convy. A thin layer: every tool delegates to one service call and returns
/// compact JSON text plus schema-conforming <c>StructuredContent</c>. Parameter names are
/// snake_case because they are the agent-facing contract.
/// </summary>
[McpServerToolType]
public sealed class ConvyMcpTools
{
    private readonly MediaCatalogService _catalog;
    private readonly SearchService _search;
    private readonly FileListingService _files;
    private readonly MediaDownloadService _downloads;
    private readonly ToolRunner _run;

    public ConvyMcpTools(
        MediaCatalogService catalog,
        SearchService search,
        FileListingService files,
        MediaDownloadService downloads,
        ToolRunner run)
    {
        _catalog = catalog;
        _search = search;
        _files = files;
        _downloads = downloads;
        _run = run;
    }

    [McpServerTool(
        Name = "get_categories",
        Title = "List Categories",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(CategoriesResponse))]
    [Description("Lists download categories with their description, path_hint and sources in priority order. " +
                 "Pick the category matching the request; build subpath following its path_hint.")]
    public Task<CallToolResult> GetCategories(CancellationToken cancellationToken) =>
        _run.Run("get_categories", () => _catalog.GetCategoriesAsync(cancellationToken));

    [McpServerTool(
        Name = "get_sources",
        Title = "List Sources",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(SourcesResponse))]
    [Description("Lists search sources (trackers via Prowlarr, Soulseek, OPDS catalogs, manga and comics sites; each from an extension package) with id, name, protocol and status (ok, error, disabled).")]
    public Task<CallToolResult> GetSources(CancellationToken cancellationToken) =>
        _run.Run("get_sources", () => _catalog.GetSourcesAsync(cancellationToken));

    [McpServerTool(
        Name = "search",
        Title = "Search Media",
        ReadOnly = true,
        Idempotent = false,
        Destructive = false,
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(SearchResponse))]
    [Description("Searches the first batch of the category's sources with every title variant. Returns search_id, paged results " +
                 "(with optional source properties), a status per searched source (ok, empty, timeout, auth_failed, challenge, error; " +
                 "challenge includes challenge_url and challenge_id when available), offset/next_offset, has_more_sources and has_more. " +
                 "If more results or sources exist (has_more is true), call search_next. File lists are not included: use list_files.")]
    public Task<CallToolResult> Search(
        [Description("Category id from get_categories.")] string category,
        [Description("Title variants: different spellings, with/without dashes, the original title. Extra variants are dropped.")] string[] queries,
        [Description("Optional source ids to search instead of the category's list, in priority order.")] string[]? sources = null,
        [Description("Maximum results to return in this page (default and max from server search.max_results).")] int? limit = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("search", () => _search.StartAsync(category, queries, sources, limit, AdaptProgress(progress), cancellationToken));

    [McpServerTool(
        Name = "search_next",
        Title = "Next Search Page or Sources",
        ReadOnly = true,
        Idempotent = false,
        Destructive = false,
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(SearchResponse))]
    [Description("Pages through cached results of an earlier search when offset is below total, or searches the next batch of sources. " +
                 "Results already cached are not duplicated.")]
    public Task<CallToolResult> SearchNext(
        [Description("search_id returned by search.")] string search_id,
        [Description("Optional result offset for paging cached results. Omit (or pass >= total) to query the next batch of sources.")] int? offset = null,
        [Description("Maximum results to return in this page (clamped to server search.max_results).")] int? limit = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("search_next", () => _search.NextAsync(search_id, offset, limit, AdaptProgress(progress), cancellationToken));

    [McpServerTool(
        Name = "list_files",
        Title = "List Result Files",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(ListFilesResponse))]
    [Description("Lists the files of a result without downloading it. Without path: the top level, each directory summarised " +
                 "(file count, size, extensions). path expands one directory by one level; glob returns matching files as a " +
                 "flat list. Paged with offset. status 'timeout' means the list could not be obtained: pick another result " +
                 "or download this one whole.")]
    public Task<CallToolResult> ListFiles(
        [Description("Result id from search.")] string result_id,
        [Description("Directory to expand, relative to the result root, e.g. 'Season 01'.")] string? path = null,
        [Description("Glob relative to the result root, e.g. '**/*.flac' or 'Season 02/**'.")] string? glob = null,
        [Description("Entries to skip (paging).")] int? offset = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("list_files", () => _files.ListAsync(result_id, path, glob, offset, AdaptProgress(progress), cancellationToken));

    [McpServerTool(
        Name = "download",
        Title = "Download Releases",
        ReadOnly = false,
        Idempotent = false,
        Destructive = true,
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(DownloadResponse))]
    [Description("Starts downloading one or more releases as a single job and returns job_id, the expected placement path and the rule " +
                 "that is expected to place it. Get the user's confirmation first. Pass one or more entries in releases, each with its " +
                 "result_id and optional subpath, include, exclude. include/exclude need the file list; without them everything is " +
                 "downloaded. instruction: what should be done with the files afterwards (e.g. 'convert to EPUB and unify the formatting'); " +
                 "the files are then handed off for processing by another agent instead of placed.")]
    public Task<CallToolResult> Download(
        [Description("Category id from get_categories.")] string category,
        [Description("Non-empty list of releases to download as one job, each with its own result_id and optional subpath/include/exclude.")] DownloadReleaseInput[] releases,
        [Description("What should be done with the files after the download, when the user asked for more than the " +
                     "download, e.g. 'convert to EPUB and unify the formatting'. Write it for the agent that will do it: it " +
                     "gets the instruction, the files and expected_path as their destination. The category's rule may add " +
                     "its own instruction. Leave it out for a plain download.")] string? instruction = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("download", () => _downloads.DownloadAsync(
            category, releases?.Select(r => r is null ? null! : r.ToRelease()).ToList(), instruction, cancellationToken));

    [McpServerTool(
        Name = "get_jobs",
        Title = "List Jobs",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(JobsResponse))]
    [Description("Lists jobs, newest first, with status (queued, downloading, stalled, placing, handed_off, processing, completed, failed, processing_failed, cancelled), " +
                 "progress, speed and path. Active downloads are read from their download client directly. 'handed_off' means " +
                 "a job with an instruction is staged at path waiting for a processing agent (destination is where the output belongs); " +
                 "'completed' means the files are in place.")]
    public Task<CallToolResult> GetJobs(
        [Description("Only jobs with this status.")] string? status = null,
        [Description("Maximum number of jobs (default 20, at most 100).")] int? limit = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("get_jobs", () => _catalog.GetJobsAsync(status, limit, cancellationToken));

    [McpServerTool(
        Name = "get_job",
        Title = "Get Job",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(JobDto))]
    [Description("Returns the live state of a single job by job_id (e.g. j_42), avoiding listing all jobs.")]
    public Task<CallToolResult> GetJob(
        [Description("Job id, e.g. j_42.")] string job_id,
        CancellationToken cancellationToken = default) =>
        _run.Run("get_job", () => _catalog.GetJobAsync(job_id, cancellationToken));

    [McpServerTool(
        Name = "get_pending_jobs",
        Title = "List Pending Post-Processing Jobs",
        ReadOnly = true,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(JobsResponse))]
    [Description("Lists jobs with status 'handed_off' waiting for post-processing by an external agent, newest first, " +
                 "with their instruction, staged path, and destination.")]
    public Task<CallToolResult> GetPendingJobs(
        [Description("Maximum number of jobs (default 20, at most 100).")] int? limit = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("get_pending_jobs", () => _catalog.GetPendingJobsAsync(limit, cancellationToken));

    [McpServerTool(
        Name = "claim_job",
        Title = "Claim Job for Post-Processing",
        ReadOnly = false,
        Idempotent = false,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(JobDto))]
    [Description("Claims a handed_off (or processing_failed, or processing with force=true) job for post-processing, " +
                 "transitioning it to 'processing' with optimistic concurrency.")]
    public Task<CallToolResult> ClaimJob(
        [Description("Job id, e.g. j_42.")] string job_id,
        [Description("Allow re-claiming a job that is already in 'processing' status (e.g. after an agent crash).")] bool? force = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("claim_job", () => _catalog.ClaimJobAsync(job_id, force ?? false, cancellationToken));

    [McpServerTool(
        Name = "complete_job",
        Title = "Complete Post-Processing Job",
        ReadOnly = false,
        Idempotent = false,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(ProcessingActionResponse))]
    [Description("Marks a processing or handed_off job as 'completed' and optionally cleans up its staging folder under processing_path. " +
                 "When cleanup is omitted, defaults to true if destination or path is set, and false otherwise.")]
    public Task<CallToolResult> CompleteJob(
        [Description("Job id, e.g. j_42.")] string job_id,
        [Description("Whether to delete the staging folder under processing_path (defaults to true when destination or path is present, false otherwise).")] bool? cleanup = null,
        [Description("Optional final output path to record as the job's path (defaults to destination if set).")] string? path = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("complete_job", () => _catalog.CompleteJobAsync(job_id, cleanup, path, cancellationToken));

    [McpServerTool(
        Name = "fail_job",
        Title = "Fail Post-Processing Job",
        ReadOnly = false,
        Idempotent = false,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(ProcessingActionResponse))]
    [Description("Marks a processing or handed_off job as 'processing_failed' with an error message. " +
                 "Failed post-processing jobs can be re-claimed later with claim_job unless cleanup=true removed the staged files.")]
    public Task<CallToolResult> FailJob(
        [Description("Job id, e.g. j_42.")] string job_id,
        [Description("Reason post-processing failed.")] string error,
        [Description("Whether to delete the staging folder under processing_path (default false).")] bool? cleanup = null,
        CancellationToken cancellationToken = default) =>
        _run.Run("fail_job", () => _catalog.FailJobAsync(job_id, error, cleanup ?? false, cancellationToken));

    [McpServerTool(
        Name = "cancel_job",
        Title = "Cancel Job",
        ReadOnly = false,
        Idempotent = true,
        Destructive = false,
        OpenWorld = false,
        UseStructuredContent = true,
        OutputSchemaType = typeof(CancelJobResponse))]
    [Description("Cancels a job: stops unfinished downloads (keeping downloaded data and links), or cancels post-processing " +
                 "(cleaning up the staging folder without touching seeding files).")]
    public Task<CallToolResult> CancelJob(
        [Description("Job id, e.g. j_42.")] string job_id,
        CancellationToken cancellationToken = default) =>
        _run.Run("cancel_job", () => _catalog.CancelJobAsync(job_id, cancellationToken));

    private static IProgress<OperationProgress>? AdaptProgress(IProgress<ProgressNotificationValue>? progress) =>
        progress is null ? null : new ProgressAdapter(progress);

    private sealed class ProgressAdapter(IProgress<ProgressNotificationValue> inner) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => inner.Report(new ProgressNotificationValue
        {
            Progress = (float)value.Progress,
            Total = value.Total is { } total ? (float)total : null,
            Message = value.Message,
        });
    }
}

/// <summary>One release entry of a <c>download</c> request.</summary>
public sealed class DownloadReleaseInput
{
    [JsonPropertyName("result_id")]
    [Description("Result id from search.")]
    public required string ResultId { get; init; }

    [JsonPropertyName("subpath")]
    [Description("Relative folder replacing this release's root folder, following the category's path_hint, e.g. 'Show (2019)'. No '..', no leading '/', no <>:\"|?*.")]
    public string? Subpath { get; init; }

    [JsonPropertyName("include")]
    [Description("Glob patterns or exact paths (relative to the result root) to download from this release, e.g. 'Season 02/**'.")]
    public string[]? Include { get; init; }

    [JsonPropertyName("exclude")]
    [Description("Glob patterns or exact paths to skip, applied after include, e.g. '**/*sample*'.")]
    public string[]? Exclude { get; init; }

    public DownloadRelease ToRelease() => new(ResultId, Subpath, Include, Exclude);
}
