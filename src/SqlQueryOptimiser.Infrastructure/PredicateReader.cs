using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed record BoundColumn(ReferenceId Reference, string Name);

/// <summary>Only direct comparisons on an unmodified column can supply key bounds.</summary>
internal sealed class PredicateReader(Func<ColumnReferenceExpression, BoundColumn?> resolve,
    Action<ReferenceId, ColumnPredicate> record, QueryParameters? parameters = null)
{
    public void Read(BooleanExpression? expression)
    {
        switch (expression)
        {
            case BooleanParenthesisExpression group:
                Read(group.Expression);
                break;
            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and:
                Read(and.FirstExpression);
                Read(and.SecondExpression);
                break;
            case BooleanBinaryExpression alternative:
                if (!ReadPoints(alternative))
                    Mark(alternative, PredicateKind.Unknown, "OR branches need separate analysis");
                break;
            case BooleanComparisonExpression comparison:
                Compare(comparison.FirstExpression, comparison.SecondExpression, comparison.ComparisonType);
                Compare(comparison.SecondExpression, comparison.FirstExpression, comparison.ComparisonType, reverse: true);
                break;
            case BooleanIsNullExpression check:
                Add(check.Expression, check.IsNot ? PredicateKind.Range : PredicateKind.Equality,
                    check.IsNot ? "IS NOT NULL range" : "IS NULL equality");
                break;
            case BooleanTernaryExpression between when between.TernaryExpressionType == BooleanTernaryExpressionType.Between
                    && IsValue(between.SecondExpression) && IsValue(between.ThirdExpression):
                Add(between.FirstExpression, PredicateKind.Range, "BETWEEN range", Bound(between.SecondExpression, BoundKind.GreaterEqual));
                Add(between.FirstExpression, PredicateKind.Range, "BETWEEN range", Bound(between.ThirdExpression, BoundKind.LessEqual));
                break;
            case InPredicate { NotDefined: false, Subquery: null } list when list.Values.All(IsValue):
                if (!ReadPoints(list)) Add(list.Expression, PredicateKind.InList, "IN equality list");
                break;
            case LikePredicate { NotDefined: false, EscapeExpression: null } like:
                if (like.SecondExpression is not StringLiteral pattern)
                    Add(like.FirstExpression, PredicateKind.Unknown, "LIKE prefix depends on the pattern");
                else if (pattern.Value.StartsWith('%') || pattern.Value.StartsWith('_'))
                    Add(like.FirstExpression, PredicateKind.NonSargable, "leading wildcard prevents a prefix seek");
                else if (pattern.Value.StartsWith('['))
                    Add(like.FirstExpression, PredicateKind.Unknown, "LIKE character class");
                else
                    Add(like.FirstExpression, PredicateKind.Range, "LIKE literal prefix");
                break;
            case not null:
                Mark(expression, PredicateKind.Unknown, "unsupported predicate");
                break;
        }
    }

    // Collect the entire disjunction before publishing a bound. A partial OR is not a safe seek.
    private bool ReadPoints(BooleanExpression expression)
    {
        BoundColumn? target = null;
        var values = new Dictionary<(string Type, string Text), string?>();
        bool Point(ScalarExpression key, ScalarExpression scalar)
        {
            if (Unwrap(key) is not ColumnReferenceExpression column || resolve(column) is not { } bound ||
                !IsValue(scalar) || (target != null && bound != target)) return false;
            target = bound;
            var value = Unwrap(scalar);
            var literal = Bound(value, BoundKind.Equal)?.EstimateValue;
            var identity = literal ?? string.Concat(value.ScriptTokenStream.Skip(value.FirstTokenIndex)
                .Take(value.LastTokenIndex - value.FirstTokenIndex + 1).Select(t => t.Text));
            values.TryAdd((value.GetType().Name, identity), literal);
            return true;
        }

        bool Collect(BooleanExpression term) => term switch
        {
            BooleanParenthesisExpression group => Collect(group.Expression),
            BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } orTerm =>
                Collect(orTerm.FirstExpression) && Collect(orTerm.SecondExpression),
            BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } eq =>
                Point(eq.FirstExpression, eq.SecondExpression) || Point(eq.SecondExpression, eq.FirstExpression),
            InPredicate { NotDefined: false, Subquery: null } list => list.Values.All(v => Point(list.Expression, v)),
            _ => false
        };

        if (!Collect(expression) || target == null) return false;
        var label = expression is InPredicate ? "IN" : "OR";
        record(target.Reference, new(target.Name, PredicateKind.InList, $"{label} · {values.Count} equality probes")
        {
            Values = values.Values.ToArray()
        });
        return true;
    }

    private void Compare(ScalarExpression left, ScalarExpression right, BooleanComparisonType op, bool reverse = false)
    {
        left = Unwrap(left);
        right = Unwrap(right);
        if (left is not ColumnReferenceExpression column)
        {
            Transformed(left);
            return;
        }
        if (op is not (BooleanComparisonType.Equals or BooleanComparisonType.LessThan or
            BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.GreaterThan or
            BooleanComparisonType.GreaterThanOrEqualTo))
        {
            Add(left, PredicateKind.Unknown, "comparison may require multiple ranges");
            return;
        }
        if (IsValue(right))
        {
            var equality = op == BooleanComparisonType.Equals;
            var kind = op switch
            {
                BooleanComparisonType.LessThan => reverse ? BoundKind.Greater : BoundKind.Less,
                BooleanComparisonType.GreaterThan => reverse ? BoundKind.Less : BoundKind.Greater,
                BooleanComparisonType.LessThanOrEqualTo => reverse ? BoundKind.GreaterEqual : BoundKind.LessEqual,
                BooleanComparisonType.GreaterThanOrEqualTo => reverse ? BoundKind.LessEqual : BoundKind.GreaterEqual,
                _ => BoundKind.Equal
            };
            Add(left, equality ? PredicateKind.Equality : PredicateKind.Range, equality ? "equality" : "range",
                Bound(right, kind));
        }
        else if (right is ColumnReferenceExpression other && resolve(other) is { } bound && resolve(column) is { } target)
        {
            if (bound.Reference == target.Reference)
                Add(left, PredicateKind.NonSargable, "comparison depends on the same row");
            else if (op == BooleanComparisonType.Equals)
                Add(left, PredicateKind.Join, "join equality");
            else Add(left, PredicateKind.Unknown, "join range depends on the plan");
        }
        else Add(left, PredicateKind.Unknown, "comparison value requires further analysis");
    }

    private static ScalarExpression Unwrap(ScalarExpression value) =>
        value is ParenthesisExpression nested ? Unwrap(nested.Expression) : value;

    private static bool IsValue(ScalarExpression value) => Unwrap(value) switch
    {
        NullLiteral or DefaultLiteral => false,
        Literal or VariableReference or GlobalVariableExpression => true,
        UnaryExpression unary => IsValue(unary.Expression),
        _ => false
    };

    private SeekBound? Bound(ScalarExpression value, BoundKind kind) => Unwrap(value) switch
    {
        VariableReference parameter => new(kind, null)
        {
            ParameterName = parameter.Name, ParameterValue = parameters?.Estimate(parameter.Name)
        },
        GlobalVariableExpression => new(kind, null),
        IntegerLiteral or NumericLiteral or RealLiteral or StringLiteral => new(kind, ((Literal)Unwrap(value)).Value),
        UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative or UnaryExpressionType.Positive } unary
            when Unwrap(unary.Expression) is Literal number =>
                new(kind, (unary.UnaryExpressionType == UnaryExpressionType.Negative ? "-" : "") + number.Value),
        _ => null
    };

    private void Add(ScalarExpression expression, PredicateKind kind, string detail, SeekBound? bound = null)
    {
        if (Unwrap(expression) is not ColumnReferenceExpression column)
            Transformed(Unwrap(expression));
        else if (resolve(column) is { } target)
            record(target.Reference, new(target.Name, kind, bound?.ParameterName is string name
                ? $"{detail} · parameter {name} ({(bound.ParameterValue == null ? "unknown" : "supplied")})" : detail, bound));
    }

    private void Transformed(ScalarExpression expression)
    {
        var detail = expression switch
        {
            FunctionCall fn => $"{fn.FunctionName.Value} wraps the key",
            BinaryExpression => "arithmetic or concatenation changes the key",
            CastCall or ConvertCall => "conversion on the key may change seekability",
            _ => "expression on the key"
        };
        var kind = expression is FunctionCall or BinaryExpression ? PredicateKind.NonSargable : PredicateKind.Unknown;
        Mark(expression, kind, detail);
    }

    private void Mark(TSqlFragment fragment, PredicateKind kind, string detail) =>
        fragment.Accept(new Columns(column => Add(column, kind, detail)));

    private sealed class Columns(Action<ColumnReferenceExpression> add) : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(ColumnReferenceExpression node) => add(node);
        public override void ExplicitVisit(ScalarSubquery node) { }
    }
}
