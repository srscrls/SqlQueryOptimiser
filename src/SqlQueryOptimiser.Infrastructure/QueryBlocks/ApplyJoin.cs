using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Decorrelate only equality predicates in a conjunctive WHERE. The right side
/// must preserve multiplicity and have no remaining dependency on the left.</summary>
internal sealed record ApplyJoin(string Body, string On, QueryBlock Input, IReadOnlyList<string> Keys)
{
    public static ApplyJoin? Read(UnqualifiedJoin join, QueryBlock block, QueryBlock consumer,
        ObjectMetadata table, StringComparer comparer, bool hasStar)
    {
        if (join.UnqualifiedJoinType != UnqualifiedJoinType.CrossApply ||
            join.SecondTableReference is not QueryDerivedTable { Columns.Count: 0, QueryExpression:
                QuerySpecification { FromClause.TableReferences: [NamedTableReference source],
                    TopRowFilter: null, GroupByClause: null, HavingClause: null, WindowClause: null,
                    UniqueRowFilter: not UniqueRowFilter.Distinct, OrderByClause: null, OffsetClause: null,
                    ForClause: null } spec } derived ||
            spec.SelectElements.Any(e => e is not SelectScalarExpression { Expression: ColumnReferenceExpression })) return null;

        var inner = source.Alias?.Value ?? source.SchemaObject.BaseIdentifier.Value;
        var columns = block.Columns.ToList();
        var projections = spec.SelectElements.Cast<SelectScalarExpression>()
            .Select(e => (ColumnReferenceExpression)e.Expression).ToList();
        if (!projections.All(Local)) return null;
        var keys = new List<string>();
        var predicates = new List<string>();
        var filters = new List<BooleanExpression>();
        var generator = new Sql170ScriptGenerator();
        foreach (var term in AccessConditions.Terms(spec.WhereClause?.SearchCondition))
        {
            if (term is BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals,
                FirstExpression: ColumnReferenceExpression a, SecondExpression: ColumnReferenceExpression b }
                && Local(a) != Local(b))
            {
                var (key, outer) = Local(a) ? (a, b) : (b, a);
                if (outer.MultiPartIdentifier?.Identifiers is not [var qualifier, var name] || outer.Collation != null ||
                    !consumer.Inputs.Any(i => i.BlockId != block.Id && comparer.Equals(i.Alias, qualifier.Value))) return null;
                var index = projections.FindIndex(c => comparer.Equals(Last(c), Last(key)));
                if (index < 0)
                {
                    // Extra join keys would change the result shape of SELECT *.
                    if (hasStar) return null;
                    var metadata = table.Columns.First(c => comparer.Equals(c.Name, Last(key)));
                    var label = $"__join{columns.Count}";
                    if (columns.Any(c => comparer.Equals(c.Name, label))) return null;
                    index = columns.Count;
                    columns.Add(new(label, metadata.SqlType, IndexSizeEstimator.MaxBytes(metadata),
                        metadata.IsNullable, [$"{table.Name.Name}.{metadata.Name}"]));
                    projections.Add(key);
                    spec.SelectElements.Add(new SelectScalarExpression { Expression = key,
                        ColumnName = new IdentifierOrValueExpression { Identifier = new Identifier { Value = label } } });
                }
                var output = columns[index].Name;
                keys.Add(output);
                predicates.Add($"{Q(derived.Alias.Value)}.{Q(output)} = {Q(qualifier.Value)}.{Q(name.Value)}");
            }
            else if (term is BooleanComparisonExpression cmp && Simple(cmp.FirstExpression) && Simple(cmp.SecondExpression)
                || term is BooleanIsNullExpression check && Simple(check.Expression)) filters.Add(term);
            else return null;
        }
        if (keys.Count == 0) return null;
        spec.WhereClause = null;
        generator.GenerateScript(spec, out var body);
        // Preserve the original local conjuncts verbatim, including parameter names and literal types.
        if (filters.Count > 0)
            body += "\nWHERE " + string.Join(" AND ", filters.Select(f => "(" +
                string.Concat(f.ScriptTokenStream.Skip(f.FirstTokenIndex)
                    .Take(f.LastTokenIndex - f.FirstTokenIndex + 1).Select(t => t.Text)) + ")"));
        // The original estimate is per invocation. The staging query reads the entire local input.
        return new(body, string.Join(" AND ", predicates), block with
        {
            Columns = columns, OutputRows = filters.Count == 0 ? block.InputRows : null
        }, keys);

        bool Simple(ScalarExpression value) => value is Literal or VariableReference ||
            value is ColumnReferenceExpression c && Local(c);
        bool Local(ColumnReferenceExpression c) => c.Collation == null &&
            c.MultiPartIdentifier?.Identifiers is { Count: 1 or 2 } parts &&
            (parts.Count == 1 || comparer.Equals(parts[0].Value, inner)) &&
            table.Columns.Any(col => comparer.Equals(col.Name, Last(c)));
        static string Last(ColumnReferenceExpression column) => column.MultiPartIdentifier.Identifiers.Last().Value;
        static string Q(string name) => SqlMaterialisationPlanner.Quote(name);
    }
}
