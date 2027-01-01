using Convy.Services.Downloads;
using Convy.Services.Rules;

namespace Convy.Services.Tests;

public class RuleInputsTests
{
    private static DownloadItem Item(string provider, Dictionary<string, object?> properties) => new()
    {
        Provider = provider,
        ItemRef = "ref",
        Name = "name",
        SavePath = "/dl",
        State = DownloadState.Completed,
        Properties = properties,
    };

    [Fact]
    public void ProviderIsAlwaysPresent()
    {
        var input = RuleInputs.For(Item("slskd", new Dictionary<string, object?>()));

        Assert.Equal("slskd", input["Provider"]);
        Assert.False(input.ContainsKey("Category"));
    }

    [Fact]
    public void JobCategoryOverridesTheClientCategory()
    {
        var item = Item("qbittorrent", new Dictionary<string, object?> { ["Category"] = "Manual" });

        Assert.Equal("Manual", RuleInputs.For(item)["Category"]);
        Assert.Equal("Music", RuleInputs.For(item, "Music")["category"]);
    }

    [Fact]
    public void DownloaderPropertiesAreNotModified()
    {
        var properties = new Dictionary<string, object?> { ["Category"] = "Manual" };
        RuleInputs.For(Item("qbittorrent", properties), "Music");

        Assert.Equal("Manual", properties["Category"]);
        Assert.False(properties.ContainsKey("Provider"));
    }

    [Fact]
    public void MetadataProjectsToMetaPrefixAndWellKnownTopLevelPropertiesWhenAbsent()
    {
        var item = Item("gallery", new Dictionary<string, object?> { ["Name"] = "Sample Gallery" });
        var metadata = new Dictionary<string, string>
        {
            ["tags"] = "english, full color",
            ["language"] = "en",
            ["authors"] = "Jane Doe, John Smith",
            ["rating"] = "4.8",
            ["nsfw"] = "true",
            ["customField"] = "special",
        };

        var input = RuleInputs.For(item, jobCategory: "Manga", metadata: metadata, sourceId: "e-hentai");

        Assert.Equal("gallery", input["Provider"]);
        Assert.Equal("Manga", input["Category"]);
        Assert.Equal("e-hentai", input["SourceId"]);

        // Always projected under Meta.<key>
        Assert.Equal("english, full color", input["Meta.tags"]);
        Assert.Equal("en", input["Meta.language"]);
        Assert.Equal("Jane Doe, John Smith", input["Meta.authors"]);
        Assert.Equal("4.8", input["Meta.rating"]);
        Assert.Equal("true", input["Meta.nsfw"]);
        Assert.Equal("special", input["Meta.customField"]);

        // Well-known extension keys projected to top level when absent from item/job bag
        Assert.Equal("english, full color", input["Tags"]);
        Assert.Equal("en", input["Language"]);
        Assert.Equal("Jane Doe, John Smith", input["Authors"]);
        Assert.Equal("4.8", input["Rating"]);
        Assert.Equal("true", input["Nsfw"]);

        // Arbitrary keys stay only under Meta.<key>
        Assert.False(input.ContainsKey("customField"));
    }

    [Fact]
    public void DownloaderAndJobPropertiesTakePrecedenceOverMetadata()
    {
        var item = Item("qbittorrent", new Dictionary<string, object?>
        {
            ["Name"] = "Torrent Name",
            ["Category"] = "ClientCategory",
            ["Tags"] = new[] { "tracker-tag" },
            ["SavePath"] = "/downloads",
        });
        var metadata = new Dictionary<string, string>
        {
            ["provider"] = "override-provider",
            ["name"] = "override-name",
            ["category"] = "Doujinshi",
            ["tags"] = "meta-tag",
            ["state"] = "ongoing",
            ["language"] = "ja",
        };

        var input = RuleInputs.For(item, jobCategory: "JobCategory", metadata: metadata, sourceId: "prowlarr-1");

        // Downloader / job properties win over metadata
        Assert.Equal("qbittorrent", input["Provider"]);
        Assert.Equal("Torrent Name", input["Name"]);
        Assert.Equal("JobCategory", input["Category"]);
        Assert.Equal(new[] { "tracker-tag" }, input["Tags"]);
        Assert.Equal("prowlarr-1", input["SourceId"]);
        // Non-extension downloader keys like State are not populated from metadata
        Assert.False(input.ContainsKey("State"));

        // Every metadata key is still available under Meta.<key>
        Assert.Equal("Doujinshi", input["Meta.category"]);
        Assert.Equal("meta-tag", input["Meta.tags"]);
        Assert.Equal("ongoing", input["Meta.state"]);
        Assert.Equal("ja", input["Meta.language"]);
        Assert.Equal("ja", input["Language"]);
    }

    [Fact]
    public void EmptyOrNullMetadataProducesIdenticalBag()
    {
        var item = Item("slskd", new Dictionary<string, object?> { ["Name"] = "Album" });

        var withoutMeta = RuleInputs.For(item, "Music");
        var withEmptyMeta = RuleInputs.For(item, "Music", new Dictionary<string, string>());

        Assert.Equal(withoutMeta.Count, withEmptyMeta.Count);
        Assert.False(withEmptyMeta.ContainsKey("SourceId"));
    }
}
