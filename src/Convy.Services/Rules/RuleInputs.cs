using Convy.PathExpressions.Properties;
using Convy.Services.Downloads;

namespace Convy.Services.Rules;

/// <summary>Builds the property bag the routing rules are evaluated against.</summary>
public static class RuleInputs
{
    /// <summary>
    /// The downloader's properties plus <c>Provider</c>, which every item has. When the item
    /// belongs to an agent job, <paramref name="jobCategory"/> (the job's client category)
    /// overrides <c>Category</c>, so one category rule works for every protocol, including
    /// downloaders without categories of their own. Optional source <paramref name="metadata"/>
    /// is always projected under <c>Meta.&lt;key&gt;</c> and also populates well-known top-level
    /// extension properties when not already present in the downloader/job property bag.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> For(
        DownloadItem item,
        string? jobCategory = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        string? sourceId = null)
    {
        var properties = new Dictionary<string, object?>(item.Properties, StringComparer.OrdinalIgnoreCase)
        {
            ["Provider"] = item.Provider,
        };

        if (jobCategory is not null)
        {
            properties["Category"] = jobCategory;
        }

        ApplyMetadata(properties, metadata, sourceId);
        return properties;
    }

    internal static void ApplyMetadata(
        Dictionary<string, object?> properties,
        IReadOnlyDictionary<string, string>? metadata,
        string? sourceId)
    {
        if (!string.IsNullOrEmpty(sourceId))
        {
            properties["SourceId"] = sourceId;
        }

        if (metadata is not { Count: > 0 })
        {
            return;
        }

        foreach (var (key, value) in metadata)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            properties[RuleProperties.MetaPrefix + key] = value;

            if (RuleProperties.IsExtensionMetadataKey(key) && RuleProperties.Find(key) is { } known)
            {
                properties.TryAdd(known.Name, value);
            }
        }
    }
}
