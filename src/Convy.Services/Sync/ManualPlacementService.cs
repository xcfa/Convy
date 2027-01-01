using Convy.Infrastructure.Helpers;
using Convy.PathExpressions.Mappings;
using Convy.Services.Downloads;
using Convy.Services.Files;
using Convy.Services.Linking;
using Convy.Services.Placement;
using Convy.Services.Rules;
using Convy.Services.Webhooks;
using Microsoft.Extensions.Logging;

namespace Convy.Services.Sync;

/// <summary>
/// Places finished downloads that do not belong to any job, guided purely by routing rules.
/// Persists file records and download-state baselines atomically via <see cref="PlacementTransaction"/>.
/// </summary>
public sealed class ManualPlacementService
{
    private readonly IFileEntryStore _fileEntries;
    private readonly FileLinkingService _linkingService;
    private readonly PlacementTransaction _transaction;
    private readonly IFileSystemInspector _fileSystem;
    private readonly ILogger<ManualPlacementService> _logger;

    public ManualPlacementService(
        IFileEntryStore fileEntries,
        FileLinkingService linkingService,
        PlacementTransaction transaction,
        IFileSystemInspector fileSystem,
        ILogger<ManualPlacementService> logger)
    {
        _fileEntries = fileEntries;
        _linkingService = linkingService;
        _transaction = transaction;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    public async Task<ProcessOutcome> ProcessAsync(
        IDownloader downloader,
        string itemRef,
        RulesSnapshot rules,
        WebhookBatch webhookBatch,
        CancellationToken cancellationToken)
    {
        var provider = downloader.Provider;

        var item = await downloader.GetItemAsync(itemRef, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            _logger.LogWarning("{Provider} item {ItemRef} info unavailable; will retry.", provider, itemRef);
            return ProcessOutcome.Retry;
        }

        var rule = rules.ResolveRule(RuleInputs.For(item));
        if (rule is null)
        {
            _logger.LogDebug("No rule matched {Provider} item {ItemRef}; marking skipped.", provider, itemRef);
            return ProcessOutcome.NoMatch;
        }

        var targetPath = rule.OutputPath;

        if (string.IsNullOrEmpty(item.SavePath))
        {
            _logger.LogWarning("{Provider} item {ItemRef} has no save path yet; will retry.", provider, itemRef);
            return ProcessOutcome.Retry;
        }

        if (PlacementHelpers.IsInRuleFolder(_fileSystem, rule, item.SavePath))
        {
            return await RecordInPlaceAsync(item, rule, webhookBatch, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("{Provider} item {ItemRef} -> {Target}", provider, itemRef, targetPath);

        var alreadyLinked = await _fileEntries.GetLinkedPathsAsync(provider, itemRef, cancellationToken)
            .ConfigureAwait(false);

        // Only hand the linker the complete, selected files we haven't linked yet.
        var pending = PlacementHelpers.SafePaths(_logger, item, item.Files
            .Where(f => f.IsComplete)
            .Select(f => f.Path)
            .Where(path => !alreadyLinked.Contains(path)));

        var links = PlacementPlanner.PlanLinks(pending, targetPath, stripRoot: null);
        var outcome = _linkingService.LinkPlanned(item.SavePath, links);
        var entries = PlacementHelpers.BuildFileEntries(item, links, outcome);

        if (outcome.MissingSources > 0)
        {
            _logger.LogWarning(
                "{Provider} item {ItemRef}: {Missing} file(s) not found under '{SavePath}' inside the container. " +
                "Is the download path mounted here at the same absolute path? Will retry.",
                provider, itemRef, outcome.MissingSources, item.SavePath);
        }

        if (!outcome.AllLinked)
        {
            if (entries.Count > 0)
            {
                await _transaction.CommitManualAsync(provider, itemRef, entries, markProcessed: false, cancellationToken)
                    .ConfigureAwait(false);
            }

            return ProcessOutcome.Retry;
        }

        await _transaction.CommitManualAsync(provider, itemRef, entries, markProcessed: true, cancellationToken)
            .ConfigureAwait(false);

        webhookBatch.AddLinked(rule.Name, PlacementHelpers.BuildWebhookProperties(item, targetPath));
        return ProcessOutcome.Handled;
    }

    /// <summary>
    /// A download that is already inside its rule's folder: nothing is linked, its files are
    /// recorded as placed where they are and reported in the <c>linked</c> batch once.
    /// </summary>
    private async Task<ProcessOutcome> RecordInPlaceAsync(
        DownloadItem item, MappingRule rule, WebhookBatch webhookBatch, CancellationToken cancellationToken)
    {
        var recorded = await _fileEntries.GetLinkedPathsAsync(item.Provider, item.ItemRef, cancellationToken)
            .ConfigureAwait(false);
        var fresh = PlacementHelpers.SafePaths(_logger, item, item.Files
            .Where(f => f.IsComplete)
            .Select(f => f.Path)
            .Where(path => !recorded.Contains(path)));

        if (fresh.Count == 0)
        {
            await _transaction.CommitTrackerOnlyAsync(item.Provider, item.ItemRef, cancellationToken)
                .ConfigureAwait(false);
            return ProcessOutcome.Handled;
        }

        _logger.LogInformation(
            "{Provider} item {ItemRef} is already in the folder of rule {Rule}, '{RulePath}' (in '{SavePath}'); nothing to link.",
            item.Provider, item.ItemRef, rule.Name ?? rule.RawCondition, rule.OutputPath, item.SavePath);

        var inPlace = fresh.Select(path => new PlannedLink(path, Path.Combine(item.SavePath, path))).ToList();
        var entries = PlacementHelpers.BuildFileEntries(item, inPlace, new LinkOutcome(fresh, [], AllLinked: true, []));

        await _transaction.CommitManualAsync(item.Provider, item.ItemRef, entries, markProcessed: true, cancellationToken)
            .ConfigureAwait(false);

        webhookBatch.AddLinked(rule.Name, PlacementHelpers.BuildWebhookProperties(item, item.SavePath));
        return ProcessOutcome.Handled;
    }
}
