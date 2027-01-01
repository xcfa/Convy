namespace Convy.Services.Downloaders.BuiltIn;

/// <summary>Atomic file writes through a temporary sibling file (default <c>.part</c>) with cleanup on failure.</summary>
public static class PartFileWriter
{
    public const string DefaultSuffix = ".part";
    private const int BufferSize = 81920;

    /// <summary>
    /// Writes to <c>&lt;targetPath&gt;&lt;suffix&gt;</c> and moves it over <paramref name="targetPath"/> atomically.
    /// Creates the parent directory when missing and deletes the temporary file on error.
    /// </summary>
    public static async Task WriteAsync(
        string targetPath,
        Func<FileStream, CancellationToken, Task> write,
        CancellationToken cancellationToken,
        string suffix = DefaultSuffix)
    {
        await WriteAsync<object?>(targetPath, async (stream, ct) =>
        {
            await write(stream, ct).ConfigureAwait(false);
            return null;
        }, cancellationToken, suffix).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes to <c>&lt;targetPath&gt;&lt;suffix&gt;</c> and moves it over <paramref name="targetPath"/> atomically,
    /// returning the value produced by <paramref name="write"/>. Deletes the temporary file on error.
    /// </summary>
    public static async Task<TResult> WriteAsync<TResult>(
        string targetPath,
        Func<FileStream, CancellationToken, Task<TResult>> write,
        CancellationToken cancellationToken,
        string suffix = DefaultSuffix)
    {
        EnsureParentDirectory(targetPath);
        var part = targetPath + suffix;
        try
        {
            TResult result;
            await using (var output = OpenPart(part))
            {
                result = await write(output, cancellationToken).ConfigureAwait(false);
            }

            File.Move(part, targetPath, overwrite: true);
            return result;
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    /// <summary>
    /// Writes to a temporary file <c>&lt;targetPath&gt;&lt;suffix&gt;</c> and delegates commit/transform/discard to
    /// <paramref name="finish"/>. Always removes the temporary file if it still exists on exit or error.
    /// </summary>
    public static async Task<TResult> WriteStagedAsync<TWrite, TResult>(
        string targetPath,
        Func<FileStream, CancellationToken, Task<TWrite>> write,
        Func<string, TWrite, CancellationToken, Task<TResult>> finish,
        CancellationToken cancellationToken,
        string suffix = DefaultSuffix)
    {
        EnsureParentDirectory(targetPath);
        var part = targetPath + suffix;
        try
        {
            TWrite written;
            await using (var output = OpenPart(part))
            {
                written = await write(output, cancellationToken).ConfigureAwait(false);
            }

            return await finish(part, written, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(part);
        }
    }

    /// <summary>Deletes a file if it exists, ignoring I/O and permission errors.</summary>
    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind; overwritten by the next attempt.
        }
    }

    private static void EnsureParentDirectory(string targetPath)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static FileStream OpenPart(string partPath) =>
        new(partPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
}
