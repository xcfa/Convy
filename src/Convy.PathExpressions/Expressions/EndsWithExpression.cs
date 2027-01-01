using Convy.PathExpressions.Properties;

namespace Convy.PathExpressions.Expressions;

/// <summary>
/// Suffix test against a text-valued property — e.g. <c>Name.EndsWith(".mkv")</c>.
/// </summary>
public sealed class EndsWithExpression : IExpression
{
    private readonly string _propertyName;
    private readonly string _value;
    private readonly StringComparison _comparison;

    public EndsWithExpression(
        string propertyName,
        string value,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        _propertyName = propertyName;
        _value = value;
        _comparison = comparison;
    }

    public bool Evaluate(IReadOnlyDictionary<string, object?> properties)
    {
        var actual = PropertyValues.Text(properties, _propertyName);
        return actual is not null && actual.EndsWith(_value, _comparison);
    }

    public bool? EvaluatePartial(IReadOnlyDictionary<string, object?> knownProperties) =>
        knownProperties.ContainsKey(_propertyName) ? Evaluate(knownProperties) : null;

    public void CollectProperties(ISet<string> names) => names.Add(_propertyName);

    public override string ToString() => $"{_propertyName}.EndsWith({_value})";
}
