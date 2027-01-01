using System.Text.RegularExpressions;
using Convy.PathExpressions.Properties;

namespace Convy.PathExpressions.Expressions;

/// <summary>
/// Regular expression match against a text-valued property — e.g. <c>Name.Matches("S\d{2}E\d{2}")</c>.
/// Enforces a match timeout to guard against catastrophic backtracking (ReDoS), returning <c>false</c>
/// if matching times out.
/// </summary>
public sealed class RegexMatchExpression : IExpression
{
    /// <summary>Default per-evaluation regex timeout protecting against ReDoS.</summary>
    public static readonly TimeSpan DefaultMatchTimeout = TimeSpan.FromMilliseconds(200);

    private readonly string _propertyName;
    private readonly string _pattern;
    private readonly Regex _regex;

    public RegexMatchExpression(
        string propertyName,
        string pattern,
        TimeSpan? matchTimeout = null,
        RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
    {
        var timeout = matchTimeout ?? DefaultMatchTimeout;
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(matchTimeout), "Match timeout must be positive.");

        _propertyName = propertyName;
        _pattern = pattern;
        _regex = new Regex(pattern, options, timeout);
    }

    public bool Evaluate(IReadOnlyDictionary<string, object?> properties)
    {
        var actual = PropertyValues.Text(properties, _propertyName);
        if (actual is null)
            return false;

        try
        {
            return _regex.IsMatch(actual);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public bool? EvaluatePartial(IReadOnlyDictionary<string, object?> knownProperties) =>
        knownProperties.ContainsKey(_propertyName) ? Evaluate(knownProperties) : null;

    public void CollectProperties(ISet<string> names) => names.Add(_propertyName);

    public override string ToString() => $"{_propertyName}.Matches({_pattern})";
}
