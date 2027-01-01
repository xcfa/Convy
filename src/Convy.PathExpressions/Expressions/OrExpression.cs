namespace Convy.PathExpressions.Expressions;

/// <summary>Logical disjunction (<c>||</c>). Short-circuits on the left operand.</summary>
public sealed class OrExpression : IExpression
{
    private readonly IExpression _left;
    private readonly IExpression _right;

    public OrExpression(IExpression left, IExpression right)
    {
        _left = left;
        _right = right;
    }

    public bool Evaluate(IReadOnlyDictionary<string, object?> properties) =>
        _left.Evaluate(properties) || _right.Evaluate(properties);

    public bool? EvaluatePartial(IReadOnlyDictionary<string, object?> knownProperties)
    {
        var left = _left.EvaluatePartial(knownProperties);
        if (left == true)
            return true;

        var right = _right.EvaluatePartial(knownProperties);
        if (right == true)
            return true;

        return left == false && right == false ? false : null;
    }

    public void CollectProperties(ISet<string> names)
    {
        _left.CollectProperties(names);
        _right.CollectProperties(names);
    }

    public override string ToString() => $"({_left} || {_right})";
}
