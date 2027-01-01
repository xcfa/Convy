using Convy.PathExpressions.Properties;

namespace Convy.PathExpressions.Expressions;

/// <summary>How <see cref="ContainsExpression"/> interprets the target property's value.</summary>
public enum ContainsTarget
{
    /// <summary>Exact element match against a collection (or comma-separated string).</summary>
    Collection,

    /// <summary>Substring match against a text value.</summary>
    Text,

    /// <summary>Element match if the runtime value is <see cref="IEnumerable{T}"/> of strings; otherwise substring match.</summary>
    Auto,
}

/// <summary>
/// Membership or substring test — e.g. <c>Tags.Contains(Test)</c> (exact element match on
/// collections) or <c>Name.Contains("1080p")</c> (substring match on text).
/// </summary>
public sealed class ContainsExpression : IExpression
{
    private readonly string _propertyName;
    private readonly string _value;
    private readonly ContainsTarget _target;
    private readonly StringComparison _comparison;

    public ContainsExpression(
        string propertyName,
        string value,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
        : this(propertyName, value, ContainsTarget.Collection, comparison)
    {
    }

    public ContainsExpression(
        string propertyName,
        string value,
        ContainsTarget target,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        _propertyName = propertyName;
        _value = value;
        _target = target;
        _comparison = comparison;
    }

    public bool Evaluate(IReadOnlyDictionary<string, object?> properties) => _target switch
    {
        ContainsTarget.Collection => EvaluateCollection(PropertyValues.Collection(properties, _propertyName)),
        ContainsTarget.Text => EvaluateText(PropertyValues.Text(properties, _propertyName)),
        ContainsTarget.Auto => PropertyValues.Raw(properties, _propertyName) is IEnumerable<string> items
            ? EvaluateCollection(items)
            : EvaluateText(PropertyValues.Text(properties, _propertyName)),
        _ => false,
    };

    public bool? EvaluatePartial(IReadOnlyDictionary<string, object?> knownProperties) =>
        knownProperties.ContainsKey(_propertyName) ? Evaluate(knownProperties) : null;

    public void CollectProperties(ISet<string> names) => names.Add(_propertyName);

    public override string ToString() => $"{_propertyName}.Contains({_value})";

    private bool EvaluateCollection(IEnumerable<string>? items)
    {
        if (items is null)
            return false;

        foreach (var item in items)
        {
            if (string.Equals(item, _value, _comparison))
                return true;
        }

        return false;
    }

    private bool EvaluateText(string? actual) =>
        actual is not null && actual.Contains(_value, _comparison);
}
