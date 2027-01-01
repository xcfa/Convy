using Convy.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Convy.Services.Files;

/// <inheritdoc />
public sealed class FileEntryQueryService : IFileEntryQueryService
{
    private readonly IDbContextFactory<ConvyDbContext> _dbFactory;

    public FileEntryQueryService(IDbContextFactory<ConvyDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    /// <inheritdoc />
    public async Task<List<FileEntryDto>> QueryAsync(
        FileEntryFilter filter, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);

        var query = db.FileEntries.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(filter.Provider))
        {
            var provider = filter.Provider.Trim().ToLowerInvariant();
            query = query.Where(e => e.Provider.ToLower() == provider);
        }

        if (!string.IsNullOrEmpty(filter.InfoHash))
        {
            query = query.Where(e => e.InfoHash == filter.InfoHash);
        }

        if (!string.IsNullOrEmpty(filter.TorrentName))
        {
            query = query.Where(e => e.TorrentName != null && e.TorrentName.Contains(filter.TorrentName));
        }

        if (!string.IsNullOrEmpty(filter.Path))
        {
            query = query.Where(e => e.FilePath.Contains(filter.Path) || e.TargetPath.Contains(filter.Path));
        }

        // EF Core's SQLite provider cannot translate DateTimeOffset comparisons or ORDER BY to SQL.
        // Push the SQL-translatable filters to SQLite, then apply LinkedDate filtering and ordering
        // in memory so existing ISO-8601 TEXT rows remain compatible.
        IEnumerable<FileEntryDto> results = await query
            .Select(e => new FileEntryDto
            {
                Provider = e.Provider,
                InfoHash = e.InfoHash,
                FilePath = e.FilePath,
                TargetPath = e.TargetPath,
                TorrentName = e.TorrentName,
                LinkedDate = e.LinkedDate,
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (filter.Date.HasValue)
        {
            var day = new DateTimeOffset(filter.Date.Value.Date, filter.Date.Value.Offset);
            var nextDay = day.AddDays(1);
            results = results.Where(e => e.LinkedDate >= day && e.LinkedDate < nextDay);
        }
        else
        {
            if (filter.From.HasValue)
            {
                results = results.Where(e => e.LinkedDate >= filter.From.Value);
            }

            if (filter.To.HasValue)
            {
                results = results.Where(e => e.LinkedDate < filter.To.Value);
            }
        }

        return results
            .OrderByDescending(e => e.LinkedDate)
            .Take(filter.Limit)
            .ToList();
    }
}
