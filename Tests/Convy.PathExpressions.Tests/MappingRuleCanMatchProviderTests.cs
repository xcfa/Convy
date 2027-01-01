using Convy.PathExpressions.Mappings;

namespace Convy.PathExpressions.Tests;

public class MappingRuleCanMatchProviderTests
{
    private static MappingRule ParseSingleRule(string condition)
    {
        var yamlCondition = $"'{condition.Replace("'", "''")}'";
        var yaml = $"rules:\n  - name: test\n    condition: {yamlCondition}\n    path: /data/out\n";
        return ConvyMappings.ParseYaml(yaml).Rules.Single();
    }

    [Theory]
    [InlineData("Provider == opds", "opds", true)]
    [InlineData("Provider == opds", "OPDS", true)]
    [InlineData("Provider == opds", "qbittorrent", false)]
    [InlineData("Provider == \"opds\"", "opds", true)]
    [InlineData("Provider == \"opds\"", "qbittorrent", false)]
    [InlineData("Provider != qbittorrent", "qbittorrent", false)]
    [InlineData("Provider != qbittorrent", "QBITTORRENT", false)]
    [InlineData("Provider != qbittorrent", "opds", true)]
    [InlineData("!(Provider == qbittorrent)", "qbittorrent", false)]
    [InlineData("!(Provider == qbittorrent)", "slskd", true)]
    public void EvaluatesDirectProviderPredicates(string condition, string provider, bool expected)
    {
        var rule = ParseSingleRule(condition);

        Assert.Equal(expected, rule.CanMatchProvider(provider));
    }

    [Theory]
    [InlineData("Provider == opds && Category == books", "opds", true)]
    [InlineData("Provider == opds && Category == books", "qbittorrent", false)]
    [InlineData("Provider == opds || Category == books", "opds", true)]
    [InlineData("Provider == opds || Category == books", "qbittorrent", true)]
    [InlineData("Provider == opds || Provider == gallery", "opds", true)]
    [InlineData("Provider == opds || Provider == gallery", "gallery", true)]
    [InlineData("Provider == opds || Provider == gallery", "qbittorrent", false)]
    [InlineData("Provider == opds && !(Category == skip)", "opds", true)]
    [InlineData("Provider == opds && !(Category == skip)", "qbittorrent", false)]
    [InlineData("Category == movies", "qbittorrent", true)]
    [InlineData("Category == movies", "opds", true)]
    [InlineData("", "qbittorrent", true)]
    [InlineData("", "opds", true)]
    public void EvaluatesCompositeAndUnscopedConditionsWithThreeValuedLogic(string condition, string provider, bool expected)
    {
        var rule = ParseSingleRule(condition);

        Assert.Equal(expected, rule.CanMatchProvider(provider));
    }

    [Theory]
    [InlineData("Provider.StartsWith(\"qbit\")", "qbittorrent", true)]
    [InlineData("Provider.StartsWith(\"qbit\")", "opds", false)]
    [InlineData("Provider.EndsWith(\"torrent\")", "qbittorrent", true)]
    [InlineData("Provider.EndsWith(\"torrent\")", "slskd", false)]
    [InlineData("Provider.Contains(\"bit\")", "qbittorrent", true)]
    [InlineData("Provider.Contains(\"bit\")", "gallery", false)]
    [InlineData("Provider.Matches(\"^(opds|gallery)$\")", "opds", true)]
    [InlineData("Provider.Matches(\"^(opds|gallery)$\")", "gallery", true)]
    [InlineData("Provider.Matches(\"^(opds|gallery)$\")", "qbittorrent", false)]
    public void EvaluatesStringMethodPredicatesOnProvider(string condition, string provider, bool expected)
    {
        var rule = ParseSingleRule(condition);

        Assert.Equal(expected, rule.CanMatchProvider(provider));
    }
}
