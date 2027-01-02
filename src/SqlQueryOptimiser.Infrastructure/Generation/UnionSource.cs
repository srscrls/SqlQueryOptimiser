using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal static class UnionSource
{
    public static QueryDerivedTable? Build(QuerySpecification body, NamedTableReference table, IndexUnion plan)
    {
        var terms = AccessConditions.Terms(body.WhereClause?.SearchCondition).ToList();
        var matches = terms.Where(t => string.Concat(t.ScriptTokenStream.Skip(t.FirstTokenIndex)
            .Take(t.LastTokenIndex - t.FirstTokenIndex + 1).Select(token => token.Text)) == plan.Predicate).ToArray();
        if (matches is not [var predicate]) return null;
        var branches = AccessConditions.Branches(predicate).ToArray();
        if (branches.Length != plan.Branches.Count) return null;
        var alias = table.Alias ?? table.SchemaObject.BaseIdentifier;
        var qualified = new MultipartNames();
        body.Accept(qualified);
        if (qualified.Found) return null;

        // Keep the row identity in every branch. UNION removes overlap without collapsing
        // distinct base rows that happen to have equal projected values.
        var columns = plan.LookupIndex == null ? plan.Output : plan.Keys;
        if (!plan.Keys.All(columns.Contains)) return null;
        QueryExpression? union = null;
        for (var i = 0; i < branches.Length; i++)
        {
            var source = Copy(table, plan.Branches[i].Index);
            var select = new QuerySpecification
            {
                FromClause = new FromClause { TableReferences = { source } },
                WhereClause = new WhereClause { SearchCondition = branches[i] }
            };
            foreach (var column in columns)
                select.SelectElements.Add(new SelectScalarExpression { Expression = Column(alias, column) });
            union = union == null ? select : new BinaryQueryExpression
            {
                BinaryQueryExpressionType = BinaryQueryExpressionType.Union,
                FirstQueryExpression = union, SecondQueryExpression = select
            };
        }

        if (plan.LookupIndex != null)
        {
            var ids = Quote("__union_keys");
            var row = Quote("__base_row");
            var lookup = Copy(table, plan.LookupIndex);
            lookup.Alias = row;
            var join = new QualifiedJoin
            {
                FirstTableReference = new QueryDerivedTable { QueryExpression = union, Alias = ids },
                SecondTableReference = lookup, QualifiedJoinType = QualifiedJoinType.Inner, JoinHint = JoinHint.Loop,
                SearchCondition = And(plan.Keys.Select(k => new BooleanComparisonExpression
                {
                    FirstExpression = Column(ids, k), SecondExpression = Column(row, k),
                    ComparisonType = BooleanComparisonType.Equals
                }))
            };
            union = new QuerySpecification
            {
                FromClause = new FromClause { TableReferences = { join } },
                SelectElements = { new SelectStarExpression { Qualifier = new MultiPartIdentifier { Identifiers = { row } } } }
            };
        }

        terms.Remove(predicate);
        body.WhereClause = terms.Count == 0 ? null : new WhereClause
        {
            SearchCondition = And(terms.Select(t => new BooleanParenthesisExpression { Expression = t }))
        };
        return new QueryDerivedTable { QueryExpression = union, Alias = alias };
    }

    private static BooleanExpression And(IEnumerable<BooleanExpression> terms) =>
        terms.Aggregate((a, b) => new BooleanBinaryExpression
        { FirstExpression = a, SecondExpression = b, BinaryExpressionType = BooleanBinaryExpressionType.And });

    private static NamedTableReference Copy(NamedTableReference table, string index)
    {
        var copy = new NamedTableReference { SchemaObject = table.SchemaObject, Alias = table.Alias };
        foreach (var hint in table.TableHints) copy.TableHints.Add(hint);
        OptimisedSqlGenerator.ApplyAccess(copy, index, true);
        return copy;
    }

    private static Identifier Quote(string value) => new() { Value = value, QuoteType = QuoteType.SquareBracket };
    private static ColumnReferenceExpression Column(Identifier alias, string name) =>
        new() { MultiPartIdentifier = new MultiPartIdentifier { Identifiers = { alias, Quote(name) } } };

    private sealed class MultipartNames : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }
        public override void Visit(ColumnReferenceExpression node) =>
            Found |= node.MultiPartIdentifier?.Identifiers.Count > 2;
        public override void Visit(SelectStarExpression node) => Found |= node.Qualifier?.Identifiers.Count > 1;
    }
}
