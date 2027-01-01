using System.ComponentModel;
using Convy.Services;
using Convy.Services.Media;
using Convy.Services.Rules;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Convy.Mcp;

/// <summary>
/// Read-only MCP resources exposing Convy's live configuration and job state
/// (<c>convy://categories</c>, <c>convy://sources</c>, <c>convy://rules</c>, <c>convy://jobs/{id}</c>).
/// </summary>
[McpServerResourceType]
public sealed class ConvyMcpResources
{
    private const string JsonMimeType = "application/json";

    private readonly MediaCatalogService _catalog;
    private readonly IRulesProvider _rulesProvider;

    public ConvyMcpResources(MediaCatalogService catalog, IRulesProvider rulesProvider)
    {
        _catalog = catalog;
        _rulesProvider = rulesProvider;
    }

    [McpServerResource(
        UriTemplate = "convy://categories",
        Name = "categories",
        Title = "Download Categories",
        MimeType = JsonMimeType)]
    [Description("Configured download categories with their description, path_hint, and sources in priority order.")]
    public async Task<TextResourceContents> GetCategories(CancellationToken cancellationToken)
    {
        var response = await _catalog.GetCategoriesAsync(cancellationToken).ConfigureAwait(false);
        return new TextResourceContents
        {
            Uri = "convy://categories",
            MimeType = JsonMimeType,
            Text = ToolRunner.SerializeCompact(response),
        };
    }

    [McpServerResource(
        UriTemplate = "convy://sources",
        Name = "sources",
        Title = "Search Sources",
        MimeType = JsonMimeType)]
    [Description("Configured search sources with protocol and current status.")]
    public async Task<TextResourceContents> GetSources(CancellationToken cancellationToken)
    {
        var response = await _catalog.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
        return new TextResourceContents
        {
            Uri = "convy://sources",
            MimeType = JsonMimeType,
            Text = ToolRunner.SerializeCompact(response),
        };
    }

    [McpServerResource(
        UriTemplate = "convy://rules",
        Name = "rules",
        Title = "Placement Rules",
        MimeType = JsonMimeType)]
    [Description("Active routing and placement rules in evaluation order (first match wins).")]
    public TextResourceContents GetRules()
    {
        var snapshot = _rulesProvider.GetCurrent();
        var ruleList = snapshot.Mappings.Rules;
        var catchAllIndex = -1;
        for (var i = 0; i < ruleList.Count; i++)
        {
            if (ruleList[i].MatchesEverything)
            {
                catchAllIndex = i;
                break;
            }
        }

        var rules = ruleList
            .Select((r, i) => new RuleResourceDto(
                r.Name,
                r.RawCondition,
                r.OutputPath,
                r.Instruction,
                r.ReferencedProperties.Order(StringComparer.Ordinal).ToList(),
                r.MatchesEverything,
                catchAllIndex >= 0 && i > catchAllIndex))
            .ToList();

        var response = new RulesResourceResponse(snapshot.Version, rules);
        return new TextResourceContents
        {
            Uri = "convy://rules",
            MimeType = JsonMimeType,
            Text = ToolRunner.SerializeCompact(response),
        };
    }

    [McpServerResource(
        UriTemplate = "convy://jobs/{id}",
        Name = "job",
        Title = "Job Status",
        MimeType = JsonMimeType)]
    [Description("Live state of a single download job by job id (e.g. j_42).")]
    public async Task<TextResourceContents> GetJob(
        [Description("Job id, e.g. j_42.")] string id,
        CancellationToken cancellationToken)
    {
        try
        {
            var job = await _catalog.GetJobAsync(id, cancellationToken).ConfigureAwait(false);
            return new TextResourceContents
            {
                Uri = $"convy://jobs/{id}",
                MimeType = JsonMimeType,
                Text = ToolRunner.SerializeCompact(job),
            };
        }
        catch (ConvyRequestException ex)
        {
            throw new McpException($"[{ex.Code.ToName()}] {ex.Message}");
        }
    }
}
