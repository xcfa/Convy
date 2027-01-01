using Convy.Services.Downloads;

namespace Convy.Services.Downloaders.BuiltIn;

/// <summary>State of a download managed by one of Convy's built-in downloaders (OPDS, Gallery).</summary>
public enum BuiltInDownloadState
{
    Queued,
    Downloading,

    /// <summary>The last attempt failed; it is tried again at <see cref="IBuiltInDownload.NextAttemptAt"/>.</summary>
    Retrying,

    Completed,
    Failed,
    Cancelled,
}

/// <summary>Conversions and predicates for <see cref="BuiltInDownloadState"/>.</summary>
public static class BuiltInDownloadStateExtensions
{
    /// <summary>Maps a built-in download state to the common <see cref="DownloadState"/>.</summary>
    public static DownloadState ToDownloadState(this BuiltInDownloadState state) => state switch
    {
        BuiltInDownloadState.Queued => DownloadState.Queued,
        BuiltInDownloadState.Downloading => DownloadState.Downloading,
        BuiltInDownloadState.Retrying => DownloadState.Errored,
        BuiltInDownloadState.Completed => DownloadState.Completed,
        BuiltInDownloadState.Failed => DownloadState.Failed,
        _ => DownloadState.Paused,
    };

    /// <summary>Whether the download is still to be worked on.</summary>
    public static bool IsActive(this BuiltInDownloadState state) =>
        state is BuiltInDownloadState.Queued or BuiltInDownloadState.Downloading or BuiltInDownloadState.Retrying;

    /// <summary>Lowercase string stored in the database.</summary>
    public static string ToStorageName(this BuiltInDownloadState state) => state switch
    {
        BuiltInDownloadState.Queued => "queued",
        BuiltInDownloadState.Downloading => "downloading",
        BuiltInDownloadState.Retrying => "retrying",
        BuiltInDownloadState.Completed => "completed",
        BuiltInDownloadState.Failed => "failed",
        BuiltInDownloadState.Cancelled => "cancelled",
        _ => state.ToString().ToLowerInvariant(),
    };

    /// <summary>Parses a stored state string, defaulting to <see cref="BuiltInDownloadState.Failed"/> on unknown values.</summary>
    public static BuiltInDownloadState Parse(string? value) =>
        Enum.TryParse<BuiltInDownloadState>(value, ignoreCase: true, out var state) ? state : BuiltInDownloadState.Failed;
}
