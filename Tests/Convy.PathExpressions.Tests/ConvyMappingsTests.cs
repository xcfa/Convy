using Convy.PathExpressions.Mappings;
using Convy.PathExpressions.Parsing;
using Xunit;

namespace Convy.PathExpressions.Tests;

public class ConvyMappingsTests
{
    private static Dictionary<string, object?> Anime() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Size"] = 500.0,
        ["Category"] = "Series",
        ["Tags"] = new[] { "anime" },
    };

    [Fact]
    public void FirstMatchingRuleWins()
    {
        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - condition: "Category == Movies"
                path: /data/media/movies
              - condition: "Tags.Contains(anime)"
                path: /data/media/anime
              - condition: "Size > 0"
                path: /data/media/fallback
            """);

        Assert.Equal("/data/media/anime", mappings.Resolve(Anime()));
    }

    [Fact]
    public void ReadsTheOptionalInstruction()
    {
        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - name: music
                condition: "Category == Music"
                path: /data/music
                instruction: |
                  Import the album with beets.
                  Keep the original year.
              - condition: "Category == Movies"
                path: /data/movies
                instruction: "  "
              - condition: ""
                path: /data/other
            """);

        Assert.Equal("Import the album with beets.\nKeep the original year.", mappings.Rules[0].Instruction);
        Assert.Null(mappings.Rules[1].Instruction);
        Assert.Null(mappings.Rules[2].Instruction);
    }

    [Fact]
    public void ReturnsNullWhenNoRuleMatches()
    {
        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - condition: "Category == Movies"
                path: /data/media/movies
            """);

        Assert.Null(mappings.Resolve(Anime()));
    }

    private static Dictionary<string, object?> SoulseekAlbum() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Provider"] = "slskd",
        ["Name"] = "Fallen",
        ["Size"] = 432000000.0,
        ["Category"] = "Music",
    };

    [Fact]
    public void RuleReferencingAMissingPropertyIsSkippedAsAWhole()
    {
        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - name: keep-unless-skip
                condition: "!Tags.Contains(skip)"
                path: /data/media/kept
              - name: seeded
                condition: "Ratio >= 2 || Category == Music"
                path: /data/media/seeded
              - name: soulseek
                condition: "Provider == slskd"
                path: /data/media/soulseek
            """);

        // A Soulseek item has neither Tags nor Ratio: both rules are skipped, even though
        // the first would be "true" and the second has a matching Category alternative.
        Assert.Equal("soulseek", mappings.ResolveRule(SoulseekAlbum())?.Name);
    }

    [Fact]
    public void PresentButNullPropertyStillTakesPartInTheEvaluation()
    {
        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - condition: "!Tags.Contains(skip)"
                path: /data/media/kept
            """);

        var torrent = new Dictionary<string, object?> { ["Provider"] = "qbittorrent", ["Tags"] = null };

        Assert.Equal("/data/media/kept", mappings.Resolve(torrent));
    }

    [Fact]
    public void ReferencedPropertiesAreCollectedWithCanonicalNames()
    {
        var rule = Assert.Single(ConvyMappings.ParseYaml(
            """
            rules:
              - condition: "(size > 1 || provider == slskd) && !tags.Contains(x)"
                path: /p
            """).Rules);

        Assert.Equal(new[] { "Provider", "Size", "Tags" }, rule.ReferencedProperties.Order());
    }

    [Fact]
    public void EmptyDocumentYieldsNoRules()
    {
        Assert.Empty(ConvyMappings.ParseYaml("").Rules);
        Assert.Empty(ConvyMappings.ParseYaml("rules: []").Rules);
    }

    [Fact]
    public void MissingConditionThrows()
    {
        var ex = Assert.Throws<FilterParseException>(() => ConvyMappings.ParseYaml(
            """
            rules:
              - path: /data/media/movies
            """));
        Assert.Contains("Rule #1", ex.Message);
        Assert.Contains("condition: \"\"", ex.Message);
    }

    [Fact]
    public void AMisspeltConditionKeyIsNotACatchAll()
    {
        var ex = Assert.Throws<FilterParseException>(() => ConvyMappings.ParseYaml(
            """
            rules:
              - conditon: "Category == Movies"
                path: /data/media/movies
            """));
        Assert.Contains("'condition' is required", ex.Message);
    }

    [Theory]
    [InlineData("condition: \"\"")]
    [InlineData("condition: \"   \"")]
    [InlineData("condition:")]
    [InlineData("condition: ''")]
    public void AnEmptyConditionMatchesEverything(string condition)
    {
        var mappings = ConvyMappings.ParseYaml(
            $"""
            rules:
              - name: movies
                condition: "Category == Movies"
                path: /data/media/movies
              - name: everything else
                {condition}
                path: /data/media/other
            """);

        var catchAll = mappings.Rules[1];
        Assert.True(catchAll.MatchesEverything);
        Assert.Equal("", catchAll.RawCondition);
        Assert.Empty(catchAll.ReferencedProperties);
        Assert.False(mappings.Rules[0].MatchesEverything);

        Assert.Equal("/data/media/other", mappings.Resolve(Anime()));
        Assert.Equal("/data/media/movies", mappings.Resolve(new Dictionary<string, object?> { ["Category"] = "Movies" }));
        // Even an item with none of the properties other rules use (e.g. a Soulseek download).
        Assert.Equal("/data/media/other", mappings.Resolve(new Dictionary<string, object?> { ["Provider"] = "slskd" }));
        Assert.Equal("/data/media/other", mappings.Resolve(new Dictionary<string, object?>()));
    }

    [Fact]
    public void RulesAfterACatchAllAreNeverReached()
    {
        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - condition: ""
                path: /data/media/all
              - condition: "Tags.Contains(anime)"
                path: /data/media/anime
            """);

        Assert.Equal("/data/media/all", mappings.Resolve(Anime()));
    }

    [Fact]
    public void MissingPathThrows()
    {
        var ex = Assert.Throws<FilterParseException>(() => ConvyMappings.ParseYaml(
            """
            rules:
              - condition: "Size > 0"
            """));
        Assert.Contains("Rule #1", ex.Message);
    }

    [Fact]
    public void BadConditionReportsRuleIndex()
    {
        var ex = Assert.Throws<FilterParseException>(() => ConvyMappings.ParseYaml(
            """
            rules:
              - condition: "Category == Movies"
                path: /data/media/movies
              - condition: "Bogus == 1"
                path: /data/media/bogus
            """));
        Assert.Contains("Rule #2", ex.Message);
    }

    [Fact]
    public void InvalidYamlThrows()
    {
        Assert.Throws<FilterParseException>(() => ConvyMappings.ParseYaml("rules: [ unclosed"));
    }

    [Fact]
    public void RuleReferencingMissingMetaPropertyIsSkippedAsAWhole()
    {
        var mappings = ConvyMappings.ParseYaml(
            """
            rules:
              - name: non-jp
                condition: "!Meta.language == \"jp\""
                path: /data/media/non-jp
              - name: en-or-gallery
                condition: "Meta.customTag.Contains(\"special\") || Provider == gallery"
                path: /data/media/special
              - name: fallback
                condition: "Provider == gallery"
                path: /data/media/gallery
            """);

        var itemWithoutMeta = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Provider"] = "gallery",
        };

        Assert.Equal("fallback", mappings.ResolveRule(itemWithoutMeta)?.Name);

        var itemWithMeta = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Provider"] = "gallery",
            ["Meta.language"] = "en",
        };

        Assert.Equal("non-jp", mappings.ResolveRule(itemWithMeta)?.Name);
    }
}
