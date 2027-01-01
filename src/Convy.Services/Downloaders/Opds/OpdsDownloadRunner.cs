using System.IO.Compression;
using Convy.Services.Downloaders.BuiltIn;
using Convy.Services.Downloads;
using Convy.Services.Media;
using Convy.Sources;
using Microsoft.Extensions.Logging;

namespace Convy.Services.Downloaders.Opds;

/// <summary>
/// Downloads the wanted files of one book. A failed file is tried again later (up to
/// <see cref="BuiltInDownloadRunnerBase{TDownload}.MaxAttempts"/> times); when it fails for good and the book was added
/// without a file selection, the next preferred format takes its place (an EPUB the catalog cannot convert falls back to FB2).
/// </summary>
public sealed class OpdsDownloadRunner : BuiltInDownloadRunnerBase<OpdsDownload>
{
    /// <summary>The largest file of a book.</summary>
    private const long MaxFileBytes = 2L * 1024 * 1024 * 1024;

    private readonly ISourceRegistry _sources;
    private readonly AsyncLocal<OpdsDownloadFile?> _failingFile = new();

    public OpdsDownloadRunner(
        IOpdsDownloadStore store, ISourceRegistry sources, OpdsDownloadQueue queue, TimeProvider timeProvider, ILogger<OpdsDownloadRunner> logger)
        : base(store, queue, timeProvider, logger)
    {
        _sources = sources;
    }

    public override string Provider => DownloadProviders.Opds;

    /// <summary>
    /// Works on one queued download until its files are complete, it waits for a retry, or it fails.
    /// <paramref name="cancellationToken"/> stops it: a cancelled download stays cancelled, any
    /// other stop (shutdown) leaves it queued for the next start.
    /// </summary>
    public override async Task RunAsync(string itemRef, CancellationToken cancellationToken)
    {
        // Only queued downloads run: a retry is queued again when its time comes, so asking
        // twice never starts a download early or twice.
        var download = await Store.GetAsync(itemRef, cancellationToken).ConfigureAwait(false);
        if (download is null || download.State != BuiltInDownloadState.Queued)
        {
            return;
        }

        if (await _sources.FindAsync(download.CatalogId, cancellationToken).ConfigureAwait(false) is not IFileSource source)
        {
            await UpdateAsync(
                    download with { State = BuiltInDownloadState.Failed, Error = $"The source '{download.CatalogId}' is not installed or not enabled." },
                    download.State)
                .ConfigureAwait(false);
            return;
        }

        // Every save expects the state this run wrote last, so a cancellation always wins.
        var stored = download.State;
        download = download with { State = BuiltInDownloadState.Downloading, NextAttemptAt = null };
        if (!await UpdateAsync(download, stored).ConfigureAwait(false))
        {
            return;
        }

        stored = BuiltInDownloadState.Downloading;

        foreach (var file in download.WantedFiles.Where(f => !f.Done).ToList())
        {
            long bytes;
            try
            {
                bytes = await DownloadFileAsync(source, download, file, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Unless it was cancelled, Convy is shutting down: carry on after the next start.
                await UpdateAsync(download with { State = BuiltInDownloadState.Queued }, stored).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is SourceException or HttpRequestException or IOException or InvalidDataException
                                           or OperationCanceledException or UnauthorizedAccessException)
            {
                var reason = ex is OperationCanceledException ? "No data from the catalog in time." : ex.Message;
                _failingFile.Value = file;
                try
                {
                    await HandleFailureAsync(download, file.Name, reason).ConfigureAwait(false);
                }
                finally
                {
                    _failingFile.Value = null;
                }

                return;
            }

            download = download with { Files = Replace(download.Files, file, file with { Done = true, Bytes = bytes }), Attempts = 0 };
            if (!await UpdateAsync(download, stored).ConfigureAwait(false))
            {
                return;
            }
        }

        if (!await UpdateAsync(download with { State = BuiltInDownloadState.Completed, Error = null, Attempts = 0 }, stored).ConfigureAwait(false))
        {
            return;
        }

        Logger.LogInformation(
            "Downloaded {Files} from {Catalog} into {Directory}.",
            string.Join(", ", download.WantedFiles.Select(f => f.Name)), source.Name, Path.Combine(download.SavePath, download.Folder));
    }

    public override OpdsDownload WithQueued(OpdsDownload download, DateTimeOffset updatedAt) =>
        download with { State = BuiltInDownloadState.Queued, UpdatedAt = updatedAt };

    protected override OpdsDownload WithRetrying(
        OpdsDownload download, string error, int attempts, DateTimeOffset nextAttemptAt, DateTimeOffset updatedAt) =>
        download with
        {
            State = BuiltInDownloadState.Retrying,
            Error = error,
            Attempts = attempts,
            NextAttemptAt = nextAttemptAt,
            UpdatedAt = updatedAt,
        };

    protected override OpdsDownload WithFailed(
        OpdsDownload download, string error, int attempts, DateTimeOffset updatedAt) =>
        download with
        {
            State = BuiltInDownloadState.Failed,
            Error = error,
            Attempts = attempts,
            UpdatedAt = updatedAt,
        };

    protected override OpdsDownload WithUpdatedAt(OpdsDownload download, DateTimeOffset updatedAt) =>
        download with { UpdatedAt = updatedAt };

    protected override async Task OnAttemptsExhaustedAsync(
        OpdsDownload download, string subject, string reason, int attempts, DateTimeOffset now)
    {
        var file = _failingFile.Value;
        var next = file is not null && download.Fallback && file.Preference is { } rank
            ? download.Files
                .Where(f => !f.Wanted && !f.Failed && f.Preference > rank)
                .OrderBy(f => f.Preference)
                .FirstOrDefault()
            : null;

        if (file is not null && next is not null)
        {
            Logger.LogWarning("{File} failed for good ({Reason}); downloading {Next} instead.", file.Name, reason, next.Name);
            var files = Replace(download.Files, file, file with { Wanted = false, Failed = true });
            files = Replace(files, next, next with { Wanted = true });
            if (await UpdateAsync(download with
                {
                    Files = files,
                    State = BuiltInDownloadState.Queued,
                    Error = $"{file.Name}: {reason} Trying {next.Name} instead.",
                    Attempts = 0,
                }, BuiltInDownloadState.Downloading).ConfigureAwait(false))
            {
                Queue.Enqueue(download.ItemRef);
            }

            return;
        }

        await base.OnAttemptsExhaustedAsync(download, subject, reason, attempts, now).ConfigureAwait(false);
    }

    private async Task<long> DownloadFileAsync(IFileSource source, OpdsDownload download, OpdsDownloadFile file, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(download.SavePath, download.Folder);
        var target = Path.Combine(folder, file.Name);
        // The names come from a source's package: never a path outside the download's own folder.
        var root = Path.GetFullPath(download.SavePath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(target).StartsWith(root, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"The file {file.Name} of {download.Folder} would land outside {download.SavePath}.");
        }

        // A file may take a while (a large PDF, a slow catalog), but not forever.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter((source.Timeout ?? TimeSpan.FromMinutes(1)) * 3);

        await PartFileWriter.WriteStagedAsync<object?, object?>(
            target,
            async (output, ct) =>
            {
                await using var progress = new ProgressStream(output, total => Queue.ReportProgress(download.ItemRef, total));
                var (fits, _, mediaType) = await source.FetchFileAsync(new Uri(file.Url), progress, MaxFileBytes, ct).ConfigureAwait(false);
                if (!fits)
                {
                    throw new IOException($"{file.Name} is larger than {MaxFileBytes / (1024 * 1024)} MB.");
                }

                if (mediaType is "text/html" or "application/xhtml+xml")
                {
                    throw new SourceException(SourceErrorKind.Error,
                        $"{source.Name} sent a web page instead of {file.Name} (it may still be converting the book, or the book was removed).");
                }

                return null;
            },
            async (part, _, ct) =>
            {
                if (file.Unzip)
                {
                    await ExtractSingleAsync(part, target, ct).ConfigureAwait(false);
                }
                else
                {
                    File.Move(part, target, overwrite: true);
                }

                return null;
            },
            deadline.Token).ConfigureAwait(false);

        return new FileInfo(target).Length;
    }

    /// <summary>Stores the book inside a zip (an <c>.fb2</c> in a <c>.fb2.zip</c>) as <paramref name="target"/>.</summary>
    private static async Task ExtractSingleAsync(string zipPath, string target, CancellationToken cancellationToken)
    {
        await using var zip = await ZipFile.OpenReadAsync(zipPath, cancellationToken).ConfigureAwait(false);
        var extension = Path.GetExtension(target);
        var entry = zip.Entries
                        .Where(e => !string.IsNullOrEmpty(e.Name))
                        .OrderByDescending(e => e.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(e => e.Length)
                        .FirstOrDefault()
                    ?? throw new InvalidDataException("The archive is empty.");

        await PartFileWriter.WriteAsync(
            target,
            async (output, ct) =>
            {
                await using var input = await entry.OpenAsync(ct).ConfigureAwait(false);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            },
            cancellationToken,
            suffix: ".unzip").ConfigureAwait(false);
    }

    private static IReadOnlyList<OpdsDownloadFile> Replace(IReadOnlyList<OpdsDownloadFile> files, OpdsDownloadFile old, OpdsDownloadFile updated) =>
        files.Select(f => f.Name == old.Name ? updated : f).ToList();

    /// <summary>A non-owning stream wrapper that reports how many bytes have been written so far.</summary>
    private sealed class ProgressStream(Stream inner, Action<long> report) : Stream
    {
        private long _written;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Advance(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Advance(buffer.Length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void Advance(int count)
        {
            _written += count;
            report(_written);
        }
    }
}
