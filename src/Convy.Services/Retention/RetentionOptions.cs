using Microsoft.Extensions.Options;

namespace Convy.Services.Retention;

/// <summary>
/// Background SQLite retention settings (section <c>Retention</c>).
/// Setting any <c>*RetentionDays</c> property to <c>0</c> disables cleanup for that table.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    public static readonly TimeSpan DefaultRunInterval = TimeSpan.FromHours(6);

    /// <summary>How often the retention worker runs a cleanup pass.</summary>
    public TimeSpan RunInterval { get; set; } = DefaultRunInterval;

    /// <summary>
    /// Days to retain terminal job groups (<c>completed</c>, <c>failed</c>, <c>cancelled</c>).
    /// <c>0</c> disables job cleanup.
    /// </summary>
    public int JobsRetentionDays { get; set; } = 30;

    /// <summary>
    /// Days to retain terminal OPDS and Gallery download records.
    /// <c>0</c> disables download record cleanup.
    /// </summary>
    public int DownloadsRetentionDays { get; set; } = 30;

    /// <summary>
    /// Days to retain linked <c>FileEntries</c> history rows.
    /// <c>0</c> disables file entry cleanup.
    /// </summary>
    public int FileEntriesRetentionDays { get; set; } = 90;
}

public sealed class ValidateRetentionOptions : IValidateOptions<RetentionOptions>
{
    public ValidateOptionsResult Validate(string? name, RetentionOptions options)
    {
        var errors = new List<string>();

        if (options.RunInterval <= TimeSpan.Zero)
        {
            errors.Add("Retention:RunInterval must be greater than zero.");
        }

        if (options.JobsRetentionDays < 0)
        {
            errors.Add("Retention:JobsRetentionDays must be 0 or greater.");
        }

        if (options.DownloadsRetentionDays < 0)
        {
            errors.Add("Retention:DownloadsRetentionDays must be 0 or greater.");
        }

        if (options.FileEntriesRetentionDays < 0)
        {
            errors.Add("Retention:FileEntriesRetentionDays must be 0 or greater.");
        }

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }
}
