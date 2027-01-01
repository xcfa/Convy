namespace Convy.Services;

/// <summary>Machine-readable error codes returned by Convy services and MCP tool errors.</summary>
public enum ConvyErrorCode
{
    InvalidRequest,
    UnknownCategory,
    NoSources,
    InvalidArgument,
    InvalidSubpath,
    NotFound,
    Expired,
    SourceUnavailable,
    SourceTimeout,
    SourceError,
    FileListTimeout,
    FileSelectionEmpty,
    DuplicateJob,
    SizeLimitExceeded,
    InsufficientSpace,
    InvalidState,
    DownloaderError,
    SearchBusy,
    InternalError,
}

/// <summary>Wire names (<c>snake_case</c>) for <see cref="ConvyErrorCode"/>.</summary>
public static class ConvyErrorCodeNames
{
    public static string ToName(this ConvyErrorCode code) => code switch
    {
        ConvyErrorCode.InvalidRequest => "invalid_request",
        ConvyErrorCode.UnknownCategory => "unknown_category",
        ConvyErrorCode.NoSources => "no_sources",
        ConvyErrorCode.InvalidArgument => "invalid_argument",
        ConvyErrorCode.InvalidSubpath => "invalid_subpath",
        ConvyErrorCode.NotFound => "not_found",
        ConvyErrorCode.Expired => "expired",
        ConvyErrorCode.SourceUnavailable => "source_unavailable",
        ConvyErrorCode.SourceTimeout => "source_timeout",
        ConvyErrorCode.SourceError => "source_error",
        ConvyErrorCode.FileListTimeout => "file_list_timeout",
        ConvyErrorCode.FileSelectionEmpty => "file_selection_empty",
        ConvyErrorCode.DuplicateJob => "duplicate_job",
        ConvyErrorCode.SizeLimitExceeded => "size_limit_exceeded",
        ConvyErrorCode.InsufficientSpace => "insufficient_space",
        ConvyErrorCode.InvalidState => "invalid_state",
        ConvyErrorCode.DownloaderError => "downloader_error",
        ConvyErrorCode.SearchBusy => "search_busy",
        ConvyErrorCode.InternalError => "internal_error",
        _ => "invalid_request",
    };
}

/// <summary>
/// A request was rejected because of its input or the current configuration (unknown
/// category, invalid sub-path, expired result, …). The message explains the reason and is
/// meant to be shown to the caller as is; <see cref="Code"/> and <see cref="Details"/> give
/// callers a machine-readable classification.
/// </summary>
public class ConvyRequestException : Exception
{
    public ConvyErrorCode Code { get; }

    public IReadOnlyDictionary<string, object?>? Details { get; }

    public ConvyRequestException(string message)
        : this(ConvyErrorCode.InvalidRequest, message) { }

    public ConvyRequestException(string message, Exception inner)
        : this(ConvyErrorCode.InvalidRequest, message, inner) { }

    public ConvyRequestException(
        ConvyErrorCode code,
        string message,
        IReadOnlyDictionary<string, object?>? details = null)
        : base(message)
    {
        Code = code;
        Details = details;
    }

    public ConvyRequestException(
        ConvyErrorCode code,
        string message,
        Exception? inner,
        IReadOnlyDictionary<string, object?>? details = null)
        : base(message, inner)
    {
        Code = code;
        Details = details;
    }
}

/// <summary>The requested job id does not exist.</summary>
public sealed class JobNotFoundException : ConvyRequestException
{
    public JobNotFoundException(string jobId)
        : base(
            ConvyErrorCode.NotFound,
            $"Job {jobId} does not exist.",
            new Dictionary<string, object?> { ["job_id"] = jobId }) { }
}

/// <summary>The requested job transition is invalid for its current state or raced with another writer.</summary>
public sealed class JobStateConflictException : ConvyRequestException
{
    public JobStateConflictException(string message, IReadOnlyDictionary<string, object?>? details = null)
        : base(ConvyErrorCode.InvalidState, message, details) { }
}
