using Convy.PathExpressions.Expressions;
using Convy.PathExpressions.Parsing;
using Xunit;

namespace Convy.PathExpressions.Tests;

public class TorrentFilterTests
{
    private static Dictionary<string, object?> Sample() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Size"] = 500L,
        ["Uploaded"] = 0L,
        ["Category"] = "Test",
        ["Tags"] = new List<string> { "Test", "anime" },
        ["Ratio"] = 1.8f,
        ["Name"] = "My Favourite Show",
        ["SeedingTime"] = TimeSpan.FromHours(30),
        ["AutoTmmEnabled"] = true,
        ["State"] = "StalledUpload",
    };

    private static bool Eval(string filter) => TorrentFilter.Parse(filter).Evaluate(Sample());

    [Fact]
    public void ExampleFromSpecMatches()
    {
        Assert.True(Eval("Size > 100 && Uploaded == 0 && Tags.Contains(Test) && Category == Test"));
    }

    [Theory]
    [InlineData("Size > 100", true)]
    [InlineData("Size > 1000", false)]
    [InlineData("Size >= 500", true)]
    [InlineData("Size < 500", false)]
    [InlineData("Size <= 500", true)]
    [InlineData("Size == 500", true)]
    [InlineData("Size != 500", false)]
    public void NumericComparisons(string filter, bool expected) => Assert.Equal(expected, Eval(filter));

    [Theory]
    [InlineData("Ratio >= 1.5", true)]
    [InlineData("Ratio > 2.0", false)]
    public void FloatComparisons(string filter, bool expected) => Assert.Equal(expected, Eval(filter));

    [Theory]
    [InlineData("Category == Test", true)]
    [InlineData("Category == test", true)]   // case-insensitive
    [InlineData("Category == Movies", false)]
    [InlineData("Category != Movies", true)]
    [InlineData("Name == \"My Favourite Show\"", true)]
    public void StringComparisons(string filter, bool expected) => Assert.Equal(expected, Eval(filter));

    [Theory]
    [InlineData("AutoTmmEnabled == true", true)]
    [InlineData("AutoTmmEnabled == false", false)]
    [InlineData("AutoTmmEnabled != false", true)]
    public void BoolComparisons(string filter, bool expected) => Assert.Equal(expected, Eval(filter));

    [Theory]
    [InlineData("Tags.Contains(Test)", true)]
    [InlineData("Tags.Contains(ANIME)", true)]   // case-insensitive membership
    [InlineData("Tags.Contains(missing)", false)]
    [InlineData("!Tags.Contains(skip)", true)]
    public void Contains(string filter, bool expected) => Assert.Equal(expected, Eval(filter));

    [Theory]
    [InlineData("Category == Movies || Category == Test", true)]
    [InlineData("Size > 1000 && Category == Test", false)]
    [InlineData("(Size > 1000 || Ratio >= 1.5) && Category == Test", true)]
    [InlineData("!(Category == Movies)", true)]
    public void LogicalOperatorsAndPrecedence(string filter, bool expected) =>
        Assert.Equal(expected, Eval(filter));

    [Theory]
    [InlineData("SeedingTime > 86400", true)]      // 30h > 24h, durations are seconds
    [InlineData("SeedingTime < 3600", false)]
    public void DurationIsProjectedToSeconds(string filter, bool expected) =>
        Assert.Equal(expected, Eval(filter));

    [Theory]
    [InlineData("State == StalledUpload", true)]
    [InlineData("State == Downloading", false)]
    public void EnumStateMatchesByName(string filter, bool expected) =>
        Assert.Equal(expected, Eval(filter));

    [Fact]
    public void NullPropertyDoesNotMatch()
    {
        // Category left null -> any comparison against it is false, not an exception.
        var item = new Dictionary<string, object?> { ["Size"] = 10.0, ["Category"] = null, ["Tags"] = null };
        Assert.False(TorrentFilter.Parse("Category == Test").Evaluate(item));
        Assert.False(TorrentFilter.Parse("Tags.Contains(x)").Evaluate(item));
    }

    [Theory]
    [InlineData("Bogus == 1")]                 // unknown property
    [InlineData("Sise > 100")]                 // typo in top-level property
    [InlineData("Foo.bar == \"x\"")]           // non-Meta dotted prefix
    [InlineData("Foo.bar.Contains(x)")]        // non-Meta dotted prefix with method
    [InlineData("Category > 5")]               // relational op on a string
    [InlineData("AutoTmmEnabled > 1")]         // relational op on a bool
    [InlineData("Size > abc")]                 // non-numeric literal
    [InlineData("Meta.rating >= high")]        // non-numeric literal on dynamic ordering comparison
    [InlineData("Tags == x")]                  // comparing a list
    [InlineData("Size.Contains(1)")]           // .Contains on a numeric property
    [InlineData("PrivateEnabled.Contains(true)")] // .Contains on a boolean property
    [InlineData("Size.StartsWith(1)")]         // .StartsWith on numeric
    [InlineData("AutoTmmEnabled.StartsWith(t)")] // .StartsWith on bool
    [InlineData("Tags.StartsWith(an)")]        // .StartsWith on collection
    [InlineData("Size.EndsWith(0)")]           // .EndsWith on numeric
    [InlineData("AutoTmmEnabled.EndsWith(e)")] // .EndsWith on bool
    [InlineData("Tags.EndsWith(me)")]          // .EndsWith on collection
    [InlineData("Size.Matches(\"\\d+\")")]     // .Matches on numeric
    [InlineData("AutoTmmEnabled.Matches(\"true\")")] // .Matches on bool
    [InlineData("Tags.Matches(\"an.*\")")]     // .Matches on collection
    [InlineData("Name.UnknownMethod(x)")]      // unknown method name
    [InlineData("Name.Matches(\"[unclosed\")")] // invalid regex at parse time
    [InlineData("Size >")]                     // syntax error
    [InlineData("")]                           // empty
    public void InvalidFiltersThrow(string filter) =>
        Assert.Throws<FilterParseException>(() => TorrentFilter.Parse(filter));

    [Fact]
    public void TryParseReportsErrorWithoutThrowing()
    {
        bool ok = TorrentFilter.TryParse("Bogus == 1", out var expr, out var error);
        Assert.False(ok);
        Assert.Null(expr);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("Name.Contains(\"Favourite\")", true)]
    [InlineData("Name.Contains(\"favourite\")", true)]
    [InlineData("Name.Contains(\"Missing\")", false)]
    [InlineData("Tags.Contains(\"anime\")", true)]
    [InlineData("Tags.Contains(\"ani\")", false)] // exact element match on collection, not substring
    [InlineData("Name.StartsWith(\"My\")", true)]
    [InlineData("Name.StartsWith(\"my fav\")", true)]
    [InlineData("Name.StartsWith(\"Show\")", false)]
    [InlineData("Name.EndsWith(\"Show\")", true)]
    [InlineData("Name.EndsWith(\"show\")", true)]
    [InlineData("Name.EndsWith(\"My\")", false)]
    [InlineData("Name.Matches(\"^My\\s+Fav.*Show$\")", true)]
    [InlineData("Name.Matches(\"S\\d{2}E\\d{2}\")", false)]
    public void StringAndRegexPredicates(string filter, bool expected) =>
        Assert.Equal(expected, Eval(filter));

    [Fact]
    public void RegexPreservesBackslashEscapesInQuotedStrings()
    {
        var expr = TorrentFilter.Parse("""Name.Matches("\[Sub\]\s+\d+\.mkv")""");

        Assert.True(expr.Evaluate(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = "[Sub] 01.mkv",
        }));
        Assert.False(expr.Evaluate(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = "Sub 01xmkv",
        }));

        // Escaped quotes and escaped backslashes still unescape properly.
        var quoted = TorrentFilter.Parse("""Name == "My \"quoted\" \\ show" """);
        Assert.True(quoted.Evaluate(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = """My "quoted" \ show""",
        }));
    }

    [Fact]
    public void RegexTimeoutReturnsFalseWithoutThrowing()
    {
        // Classic catastrophic backtracking pattern with a short timeout.
        var expr = new RegexMatchExpression("Name", "(a+)+$", matchTimeout: TimeSpan.FromMilliseconds(20));
        var input = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = new string('a', 40) + "!",
        };

        Assert.False(expr.Evaluate(input));
    }

    [Fact]
    public void BarewordMethodNamesRemainValidValuesAndMetaKeys()
    {
        var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Category"] = "StartsWith",
            ["Name"] = "EndsWith",
            ["Tags"] = new[] { "Matches", "Contains" },
            ["Meta.Matches"] = "x",
            ["Meta.StartsWith"] = "Contains",
        };

        Assert.True(TorrentFilter.Parse("Category == StartsWith").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Tags.Contains(Matches)").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Tags.Contains(Contains)").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Name == EndsWith").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.Matches == \"x\"").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.StartsWith == Contains").Evaluate(item));
    }

    [Fact]
    public void DynamicMetaPropertiesSupportComparisonsAndPredicates()
    {
        var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Meta.language"] = "en",
            ["Meta.score"] = "4.75",
            ["Meta.nsfw"] = "true",
            ["Meta.scanGroup"] = "Team Alpha Release",
            ["Meta.customList"] = new[] { "one", "two" },
            ["Meta.badNumber"] = "not-a-number",
            ["Meta.badBool"] = "maybe",
        };

        Assert.True(TorrentFilter.Parse("Meta.language == \"en\"").Evaluate(item));
        Assert.True(TorrentFilter.Parse("meta.LANGUAGE != \"jp\"").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.score >= 4.5").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.score < 5").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.score == 4.75").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.nsfw == true").Evaluate(item));
        Assert.False(TorrentFilter.Parse("Meta.nsfw == false").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.scanGroup.Contains(\"alpha\")").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.scanGroup.StartsWith(\"team\")").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.scanGroup.EndsWith(\"release\")").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.scanGroup.Matches(\"Team\\s+\\w+\")").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Meta.customList.Contains(\"one\")").Evaluate(item));
        Assert.False(TorrentFilter.Parse("Meta.customList.Contains(\"on\")").Evaluate(item));

        // Unparseable numeric / boolean values evaluate to false without throwing.
        Assert.False(TorrentFilter.Parse("Meta.badNumber >= 1").Evaluate(item));
        Assert.False(TorrentFilter.Parse("Meta.badBool == true").Evaluate(item));
    }

    [Fact]
    public void WellKnownExtensionPropertiesCoerceStringValues()
    {
        var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["SourceId"] = "e-hentai",
            ["Language"] = "en",
            ["Rating"] = "4.5",
            ["AgeRating"] = "18",
            ["Pages"] = "42",
            ["Nsfw"] = "true",
            ["Tags"] = "english, full color, tankoubon",
            ["Authors"] = "Jane Doe, John Smith",
            ["Title"] = "Sample Gallery",
        };

        Assert.True(TorrentFilter.Parse("SourceId == \"e-hentai\" && Language == en").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Rating >= 4.5 && AgeRating == 18 && Pages > 40").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Nsfw == true").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Tags.Contains(\"full color\")").Evaluate(item));
        Assert.False(TorrentFilter.Parse("Tags.Contains(\"color\")").Evaluate(item)); // exact element match
        Assert.True(TorrentFilter.Parse("Authors.Contains(\"Jane Doe\")").Evaluate(item));
        Assert.True(TorrentFilter.Parse("Title.StartsWith(\"Sample\") && Title.EndsWith(\"Gallery\")").Evaluate(item));
    }
}
