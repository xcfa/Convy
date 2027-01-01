namespace Convy.PathExpressions.Expressions;

/// <summary>
/// A node in a compiled filter expression tree. Every node knows how to decide, for a
/// concrete item's property bag, whether it matches.
/// </summary>
public interface IExpression
{
    /// <summary>
    /// Evaluates this node against the given item properties (keyed by
    /// <see cref="Properties.RuleProperty.Name"/>).
    /// </summary>
    /// <remarks>
    /// A missing/<c>null</c> property is treated as "does not match" rather than
    /// throwing, so an incomplete property bag simply fails the comparison.
    /// </remarks>
    bool Evaluate(IReadOnlyDictionary<string, object?> properties);

    /// <summary>
    /// Partially evaluates this node using only the properties present in <paramref name="knownProperties"/>.
    /// Returns <c>true</c> if the node definitely matches, <c>false</c> if it definitely cannot match
    /// regardless of unknown properties, or <c>null</c> if the result depends on unknown properties.
    /// </summary>
    bool? EvaluatePartial(IReadOnlyDictionary<string, object?> knownProperties);

    /// <summary>Adds the canonical names of every property this node references.</summary>
    void CollectProperties(ISet<string> names);
}
