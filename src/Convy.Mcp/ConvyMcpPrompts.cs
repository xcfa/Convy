using System.ComponentModel;
using System.Text;
using Convy.Services;
using Convy.Services.Jobs;
using Convy.Services.Media;
using Convy.Services.Rules;
using Convy.Services.Security;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Convy.Mcp;

/// <summary>
/// Dynamic MCP prompts built from Convy's live categories, placement rules, operational
/// limits, and optional user preferences in <c>configuration.yml</c>.
/// </summary>
[McpServerPromptType]
public sealed class ConvyMcpPrompts
{
    private readonly CategoryCatalog _catalog;
    private readonly IRulesProvider _rulesProvider;
    private readonly IOptionsMonitor<SearchOptions> _searchOptions;
    private readonly IOptionsMonitor<FilesOptions> _filesOptions;
    private readonly IOptionsMonitor<JobOptions> _jobOptions;
    private readonly IOptionsMonitor<McpOptions> _mcpOptions;

    public ConvyMcpPrompts(
        CategoryCatalog catalog,
        IRulesProvider rulesProvider,
        IOptionsMonitor<SearchOptions> searchOptions,
        IOptionsMonitor<FilesOptions> filesOptions,
        IOptionsMonitor<JobOptions> jobOptions,
        IOptionsMonitor<McpOptions> mcpOptions)
    {
        _catalog = catalog;
        _rulesProvider = rulesProvider;
        _searchOptions = searchOptions;
        _filesOptions = filesOptions;
        _jobOptions = jobOptions;
        _mcpOptions = mcpOptions;
    }

    [McpServerPrompt(Name = "convy_media_guide", Title = "Convy Media Guide")]
    [Description("Live overview of Convy categories, placement rules, limits, and configured release preferences.")]
    public GetPromptResult MediaGuide(
        [Description("Optional category id to focus on.")] string? category = null)
    {
        IReadOnlyList<Category> categories;
        if (!string.IsNullOrWhiteSpace(category))
        {
            categories = [GetCategoryOrThrow(category)];
        }
        else
        {
            categories = _catalog.All;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Convy Media Guide");
        sb.AppendLine();
        sb.AppendLine("Use this live configuration when searching, picking releases, building `subpath`, and calling `download`.");
        sb.AppendLine();

        AppendCategoriesSection(sb, categories);
        AppendPreferencesSection(sb, categories, _mcpOptions.CurrentValue.Preferences);
        AppendRulesSection(sb, _rulesProvider.GetCurrent());
        AppendLimitsSection(sb, _searchOptions.CurrentValue, _filesOptions.CurrentValue, _jobOptions.CurrentValue);

        return new GetPromptResult
        {
            Description = category is null
                ? "Live Convy categories, placement rules, limits, and user preferences."
                : $"Live Convy guide for category '{categories[0].Id}'.",
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock { Text = sb.ToString().TrimEnd() },
                },
            ],
        };
    }

    [McpServerPrompt(Name = "convy_release_selection", Title = "Convy Release Selection")]
    [Description("Release selection guidance for one category: path_hint, matching rules, limits, and user preferences.")]
    public GetPromptResult ReleaseSelection(
        [Description("Category id from get_categories or convy://categories.")] string category)
    {
        var selected = GetCategoryOrThrow(category);
        var sb = new StringBuilder();
        sb.AppendLine($"# Release Selection: `{selected.Id}`");
        sb.AppendLine();
        sb.AppendLine("Evaluate search results for this category using the live configuration below. Always ask the user to confirm before calling `download(category, releases, instruction?)`.");
        sb.AppendLine();

        AppendCategoriesSection(sb, [selected]);
        AppendPreferencesSection(sb, [selected], _mcpOptions.CurrentValue.Preferences);
        AppendRulesSection(sb, _rulesProvider.GetCurrent());
        AppendLimitsSection(sb, _searchOptions.CurrentValue, _filesOptions.CurrentValue, _jobOptions.CurrentValue);

        return new GetPromptResult
        {
            Description = $"Live release selection guidance for category '{selected.Id}'.",
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock { Text = sb.ToString().TrimEnd() },
                },
            ],
        };
    }

    private Category GetCategoryOrThrow(string categoryId)
    {
        try
        {
            return _catalog.Get(categoryId);
        }
        catch (ConvyRequestException ex)
        {
            throw new McpException($"[{ex.Code.ToName()}] {ex.Message}");
        }
    }

    private static void AppendCategoriesSection(StringBuilder sb, IReadOnlyList<Category> categories)
    {
        sb.AppendLine("## Categories");
        if (categories.Count == 0)
        {
            sb.AppendLine("- No categories are currently configured.");
            sb.AppendLine();
            return;
        }

        foreach (var cat in categories)
        {
            sb.Append($"- **{cat.Id}**");
            if (!string.IsNullOrWhiteSpace(cat.Description))
            {
                sb.Append($": {cat.Description}");
            }

            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(cat.PathHint))
            {
                sb.AppendLine($"  - `path_hint`: `{cat.PathHint}`");
            }

            if (!string.IsNullOrWhiteSpace(cat.ClientCategory))
            {
                sb.AppendLine($"  - rule `Category`: `{cat.ClientCategory}`");
            }

            if (cat.Sources is { Count: > 0 })
            {
                sb.AppendLine($"  - sources (priority order): {string.Join(", ", cat.Sources)}");
            }
            else
            {
                sb.AppendLine("  - sources: all active sources (alphabetical)");
            }
        }

        sb.AppendLine();
    }

    private static void AppendPreferencesSection(StringBuilder sb, IReadOnlyList<Category> categories, string? globalPreferences)
    {
        sb.AppendLine("## Release Preferences");
        var hasGlobal = !string.IsNullOrWhiteSpace(globalPreferences);
        var withPrefs = categories.Where(c => !string.IsNullOrWhiteSpace(c.Preferences)).ToList();

        if (!hasGlobal && withPrefs.Count == 0)
        {
            sb.AppendLine("No custom preferences are configured in `configuration.yml` (`mcp.preferences` or `categories.<id>.preferences`). Pick well-seeded, complete releases and confirm with the user.");
            sb.AppendLine();
            return;
        }

        if (hasGlobal)
        {
            sb.AppendLine("### Global (`mcp.preferences`)");
            sb.AppendLine(globalPreferences!.Trim());
            sb.AppendLine();
        }

        foreach (var cat in withPrefs)
        {
            sb.AppendLine($"### Category `{cat.Id}`");
            sb.AppendLine(cat.Preferences!.Trim());
            sb.AppendLine();
        }
    }

    private static void AppendRulesSection(StringBuilder sb, RulesSnapshot snapshot)
    {
        sb.AppendLine($"## Placement Rules (version {snapshot.Version})");
        var rules = snapshot.Mappings.Rules;
        if (rules.Count == 0)
        {
            sb.AppendLine("- No placement rules are active; downloaded files stay in the downloader's folder.");
            sb.AppendLine();
            return;
        }

        var catchAllIndex = -1;
        for (var i = 0; i < rules.Count; i++)
        {
            if (rules[i].MatchesEverything)
            {
                catchAllIndex = i;
                break;
            }
        }

        for (var i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            var name = string.IsNullOrWhiteSpace(r.Name) ? $"rule #{i + 1}" : r.Name;
            var condition = r.MatchesEverything ? "(catch-all)" : r.RawCondition;
            var unreachable = catchAllIndex >= 0 && i > catchAllIndex ? " [unreachable]" : string.Empty;
            sb.AppendLine($"- **{name}**{unreachable}: `{condition}` -> `{r.OutputPath}`");
            if (!string.IsNullOrWhiteSpace(r.Instruction))
            {
                sb.AppendLine($"  - rule instruction: {r.Instruction}");
            }
        }

        sb.AppendLine();
    }

    private static void AppendLimitsSection(StringBuilder sb, SearchOptions search, FilesOptions files, JobOptions jobs)
    {
        sb.AppendLine("## Operational Limits");
        sb.AppendLine($"- Search: `batch_size={search.BatchSize}`, `max_query_variants={search.MaxQueryVariants}`, `max_results={search.MaxResults}`, `source_timeout_sec={search.SourceTimeoutSeconds:0.#}`, `cache_ttl_hours={search.CacheTtlHours:0.#}`");
        sb.AppendLine($"- File listing: `metadata_timeout_sec={files.MetadataTimeoutSeconds:0.#}`, `max_entries={files.MaxEntries}`");
        sb.AppendLine($"- Jobs: `max_size_gb={(jobs.MaxSizeGb > 0 ? $"{jobs.MaxSizeGb:0.##}" : "unlimited")}`, `min_free_space_gb={(jobs.MinFreeSpaceGb > 0 ? $"{jobs.MinFreeSpaceGb:0.##}" : "none")}`, `stalled_after_min={jobs.StalledAfterMinutes:0.#}`");
    }
}
