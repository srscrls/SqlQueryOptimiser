using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed class AccessConditions(QueryParameters parameters)
{
    private readonly List<AccessCondition> items = [];
    public bool AllowLiteralFilters { get; set; } = true;
    public bool HasOuterJoin { get; set; }

    public LiteralFilter[] Literals(ReferenceId id) => items.Where(c => c.Target == id && c.Join == null)
        .Select(c => c.LiteralFilter).OfType<LiteralFilter>().Distinct().ToArray();

    public AccessCondition[] Assess(ExpandedQuery query, IIndexAnalyser analyser, bool complete) =>
        items.Select(condition => condition with
        {
            // Only this condition supplies bounds. Coverage still uses the whole query.
            Seeks = query.ResolvedObjects[condition.Target].Indexes.ToDictionary(i => i.Name,
                i => analyser.Assess(i, [], condition.Predicates, complete))
        }).ToArray();

    public void Read(BooleanExpression? expression, Func<ColumnReferenceExpression, BoundColumn?> resolve,
        QualifiedJoinType? join = null, HashSet<ReferenceId>? left = null, HashSet<ReferenceId>? right = null)
    {
        var pairs = new List<(BoundColumn From, BoundColumn To, PredicateKind Kind, string Sql)>();
        foreach (var term in Terms(expression))
        {
            var sql = string.Concat(term.ScriptTokenStream.Skip(term.FirstTokenIndex)
                .Take(term.LastTokenIndex - term.FirstTokenIndex + 1).Select(t => t.Text));
            var facts = new List<(ReferenceId Id, ColumnPredicate Fact)>();
            new PredicateReader(resolve, (id, fact) => facts.Add((id, fact)), parameters).Read(term);
            if (join == null && term is BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } orTerm
                && TryUnion(orTerm, resolve, sql) is { } union)
            {
                items.Add(union);
                continue;
            }
            if (term is BooleanComparisonExpression comparison && facts.Count == 2 &&
                facts[0].Id != facts[1].Id && Direct(comparison.FirstExpression) is { } a &&
                Direct(comparison.SecondExpression) is { } b)
            {
                if (join == QualifiedJoinType.FullOuter) continue;
                if (join != null)
                {
                    if (right!.Contains(a.Reference)) (a, b) = (b, a);
                    if (!left!.Contains(a.Reference) || !right.Contains(b.Reference)) continue;
                }
                var kind = comparison.ComparisonType == BooleanComparisonType.Equals
                    ? PredicateKind.Join : PredicateKind.Unknown;
                if (join != QualifiedJoinType.RightOuter) pairs.Add((a, b, kind, sql));
                if (join is null or QualifiedJoinType.Inner or QualifiedJoinType.RightOuter)
                    pairs.Add((b, a, kind, sql));
                continue;
            }

            foreach (var group in facts.GroupBy(f => f.Id))
            {
                // An ON restriction cannot discard rows on the preserved side.
                if (join == QualifiedJoinType.FullOuter ||
                    join == QualifiedJoinType.LeftOuter && !right!.Contains(group.Key) ||
                    join == QualifiedJoinType.RightOuter && !left!.Contains(group.Key)) continue;
                var predicates = group.Select(f => f.Fact).ToArray();
                items.Add(new(sql, group.Key, predicates)
                {
                    LiteralFilter = AllowLiteralFilters && facts.Count == 1 &&
                        !(HasOuterJoin && join == null && term is BooleanIsNullExpression { IsNot: false })
                        ? FilteredIndexBinding.Read(term, predicates[0].Column) : null
                });
            }
        }

        var direction = join switch
        {
            QualifiedJoinType.LeftOuter => JoinKind.Left,
            QualifiedJoinType.RightOuter => JoinKind.Right,
            _ => JoinKind.Inner
        };
        foreach (var group in pairs.GroupBy(p => (Source: p.From.Reference, Target: p.To.Reference)))
            items.Add(new(string.Join(" AND ", group.Select(p => p.Sql)), group.Key.Target,
                group.Select(p => new ColumnPredicate(p.To.Name, p.Kind,
                    p.Kind == PredicateKind.Join ? "join equality" : "non-equality join")).ToArray(),
                direction, group.Key.Source, group.Select(p => p.From.Name).ToArray()));

        BoundColumn? Direct(ScalarExpression value) => value switch
        {
            ParenthesisExpression p => Direct(p.Expression),
            ColumnReferenceExpression column => resolve(column),
            _ => null
        };
    }

    private AccessCondition? TryUnion(BooleanBinaryExpression expression,
        Func<ColumnReferenceExpression, BoundColumn?> resolve, string sql)
    {
        ReferenceId? target = null;
        var alternatives = new List<IReadOnlyList<ColumnPredicate>>();
        var columns = new HashSet<string>();
        foreach (var branch in Branches(expression))
        {
            if (branch is BooleanBinaryExpression) return null;
            var facts = new List<(ReferenceId Id, ColumnPredicate Predicate)>();
            new PredicateReader(resolve, (id, predicate) => facts.Add((id, predicate)), parameters).Read(branch);
            if (facts.Count == 0) return null;
            target ??= facts[0].Id;
            var column = facts[0].Predicate.Column;
            if (!columns.Add(column) || facts.Any(f => f.Id != target || f.Predicate.Column != column ||
                f.Predicate.Kind is not (PredicateKind.Equality or PredicateKind.InList or PredicateKind.Range)))
                return null;
            alternatives.Add(facts.Select(f => f.Predicate).ToArray());
        }
        // Keep the disjunction out of the ordinary AND-based seek analysis.
        return new(sql, target!.Value, columns.Select(c =>
            new ColumnPredicate(c, PredicateKind.Unknown, "OR · index union candidate")).ToArray())
            { Alternatives = alternatives };
    }

    internal static IEnumerable<BooleanExpression> Branches(BooleanExpression value) => value switch
    {
        BooleanParenthesisExpression group => Branches(group.Expression),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.Or } either =>
            Branches(either.FirstExpression).Concat(Branches(either.SecondExpression)),
        _ => [value]
    };

    internal static IEnumerable<BooleanExpression> Terms(BooleanExpression? value) => value switch
    {
        null => [],
        BooleanParenthesisExpression group => Terms(group.Expression),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and =>
            Terms(and.FirstExpression).Concat(Terms(and.SecondExpression)),
        _ => [value]
    };
}
