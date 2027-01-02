using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Rebuilds the FROM tree of one bound SELECT. Never executes the generated SQL.</summary>
public sealed class OptimisedSqlGenerator : IOptimisedSqlGenerator
{
    private static SqlPreview Skip(string message) => new("", message);

    public SqlPreview Generate(ExpandedQuery query, JoinPlan plan)
    {
        if (plan.AggregateSql != null && ReferenceEquals(plan, query.Blocks.AggregatePlan))
            return new(plan.AggregateSql, plan.Summary);
        if (plan.Steps.Count == 0) return query.Blocks.RewrittenSql is { } rewrite
            ? new(rewrite, string.Join(" ", query.Blocks.Transformations)) : Skip(plan.Summary);
        var parser = new TSql170Parser(true);
        using var input = new StringReader(query.BindingSql ?? query.Original.Sql);
        if (parser.Parse(input, out var errors) is not TSqlScript
            {
                Batches: [
                    {
                        Statements: [SelectStatement
                        {
                            WithCtesAndXmlNamespaces: null, Into: null,
                            QueryExpression: QuerySpecification { FromClause.TableReferences: [var root], ForClause: null } body
                        } select]
                    }]
            }
            || errors.Count != 0)
            return Skip("Preview requires one SELECT with a single explicit join tree.");

        var sources = new List<NamedTableReference>();
        var joins = new List<QualifiedJoin>();
        if (!Collect(root, sources, joins) || sources.Count != plan.Steps.Count ||
            query.References.Count != sources.Count || query.UnderlyingTables.Count() != sources.Count)
            return Skip("Preview requires direct base tables. Nested queries and unexpanded views are unsupported.");
        var sites = ReferenceVisitor.Collect(select, StringComparer.OrdinalIgnoreCase);
        if (!sites.Select(s => s.Node).SequenceEqual(sources) ||
            !sites.Select(s => (s.Name, s.Alias)).SequenceEqual(query.References.Select(r => (r.Name, r.Alias))))
            return Skip("The query sources do not match the planned table references.");

        var order = plan.Steps.Select(s => s.Reference).ToArray();
        if (!order.ToHashSet().SetEquals(query.References.Select(r => r.Id)))
            return Skip("The plan must access every table reference exactly once.");
        var tables = query.References.Select((r, i) => (r.Id, Table: sources[i])).ToDictionary(p => p.Id, p => p.Table);
        var ordered = order.Select(id => tables[id]).ToArray();
        var reordered = !ordered.SequenceEqual(sources);
        var outer = joins.Any(j => j.QualifiedJoinType != QualifiedJoinType.Inner);
        if (outer && (joins.Count != 1 || joins[0].QualifiedJoinType !=
            (reordered ? QualifiedJoinType.RightOuter : QualifiedJoinType.LeftOuter)))
            return Skip("The proposed order does not preserve the outer join.");
        if (select.OptimizerHints.Any(h => h.HintKind is OptimizerHintKind.TableHints or OptimizerHintKind.UsePlan))
            return Skip("Remove OPTION TABLE HINT or USE PLAN before generating a preview.");

        var inputs = ordered.Cast<TableReference>().ToArray();
        foreach (var step in plan.Steps)
        {
            if (step.Intersection is { } intersection)
            {
                var names = intersection.Branches.Select(b => b.Index).ToArray();
                var indexes = query.ResolvedObjects[step.Reference].Indexes;
                if (names.Length != 2 || names[0] == names[1] || names.Any(name => !indexes.Any(i =>
                    i.Name == name && i.Eligible && i.TypeDescription == "NONCLUSTERED")))
                    return Skip($"The index pair is unavailable on {step.Table}.");
                // A single INDEX list requests index ANDing. Let SQL Server choose the access for each input.
                ApplyHints(tables[step.Reference], names, null);
                continue;
            }
            if (step.Union is { } union)
            {
                if (outer || union.Keys.Count == 0)
                    return Skip("An explicit index union needs a unique clustered key and a query without outer joins.");
                var replacement = UnionSource.Build(body, tables[step.Reference], union);
                if (replacement == null) return Skip("Cannot safely isolate the OR branches in this query.");
                inputs[Array.IndexOf(order, step.Reference)] = replacement;
                continue;
            }
            if (!query.ResolvedObjects[step.Reference].Indexes.Any(i => i.Name == step.Index && i.Eligible && i.TypeDescription is "CLUSTERED" or "NONCLUSTERED"))
                return Skip($"Index {step.Index} is unavailable on {step.Table}.");
            ApplyAccess(tables[step.Reference], step.Index, step.Access.StartsWith("Seek", StringComparison.Ordinal));
        }

        var conditions = joins.Select(j => j.SearchCondition).ToArray();
        if (reordered && !PreserveStars(body, sources))
            return Skip("Cannot preserve wildcard column order for these tables.");
        var regrouped = joins.Any(j => j.SecondTableReference is not NamedTableReference);
        if ((reordered || regrouped) && !outer && !ArrangeConditions(ordered, joins, conditions))
            return Skip("Cannot place every ON predicate safely. Qualify join columns with table aliases.");

        TableReference tree = inputs[0];
        for (var i = 1; i < ordered.Length; i++)
        {
            var hint = plan.Steps[i].Algorithm switch
            {
                "Nested loops" => JoinHint.Loop,
                "Hash join" => JoinHint.Hash,
                _ => JoinHint.None
            };
            if (hint == JoinHint.None) return Skip("Unsupported join algorithm.");
            tree = new QualifiedJoin
            {
                FirstTableReference = tree,
                SecondTableReference = inputs[i],
                QualifiedJoinType = outer ? QualifiedJoinType.LeftOuter : QualifiedJoinType.Inner,
                JoinHint = hint,
                SearchCondition = conditions[i - 1]
            };
        }
        body.FromClause.TableReferences[0] = tree;
        foreach (var hint in select.OptimizerHints.Where(h => h.HintKind is OptimizerHintKind.LoopJoin
            or OptimizerHintKind.HashJoin or OptimizerHintKind.MergeJoin or OptimizerHintKind.ForceOrder).ToArray())
            select.OptimizerHints.Remove(hint);
        if (plan.Ordering.FirstOrDefault() is { } grouping && body.GroupByClause != null &&
            !select.OptimizerHints.Any(h => h.HintKind is OptimizerHintKind.HashGroup or OptimizerHintKind.OrderGroup))
            select.OptimizerHints.Add(new OptimizerHint { HintKind = grouping.Hash ? OptimizerHintKind.HashGroup : OptimizerHintKind.OrderGroup });
        select.OptimizerHints.Add(new OptimizerHint { HintKind = OptimizerHintKind.ForceOrder });
        return Format(select);
    }

    internal static SqlPreview Format(SelectStatement select)
    {
        var parser = new TSql170Parser(true);
        var options = new SqlScriptGeneratorOptions
        {
            NewLineBeforeJoinClause = true,
            NewLineAfterJoinKeyword = false,
            NewLineBeforeOnClause = false
        };
        new Sql170ScriptGenerator(options).GenerateScript(select, out var sql);
        using var check = new StringReader(sql);
        var generated = parser.Parse(check, out var syntax);
        if (syntax.Count != 0) return Skip($"Generated SQL failed syntax validation. {syntax[0].Message}");
        var edits = new List<SqlEdit>();
        generated.Accept(new CompactConditions(edits));
        return new(SqlEdit.Apply(sql, edits),
            "Read-only candidate. Existing access and join hints are replaced. Verify the execution plan before use.");
    }

    // ScriptDom still wraps AND/OR inside ON. Only change whitespace tokens, never literal or identifier text.
    private sealed class CompactConditions(List<SqlEdit> edits) : TSqlFragmentVisitor
    {
        public override void Visit(QualifiedJoin node)
        {
            var condition = node.SearchCondition;
            for (int i = condition.FirstTokenIndex; i <= condition.LastTokenIndex; i++)
            {
                var token = condition.ScriptTokenStream[i];
                if (token.TokenType != TSqlTokenType.WhiteSpace) continue;
                while (i < condition.LastTokenIndex && condition.ScriptTokenStream[i + 1].TokenType == TSqlTokenType.WhiteSpace)
                    i++;
                var last = condition.ScriptTokenStream[i];
                var length = last.Offset + last.Text.Length - token.Offset;
                if (length > 1) edits.Add(new(token.Offset, length, " "));
            }
        }
    }

    private static bool Collect(TableReference node, List<NamedTableReference> sources, List<QualifiedJoin> joins)
    {
        switch (node)
        {
            case NamedTableReference { TableSampleClause: null, TemporalClause: null, SchemaObject.ServerIdentifier: null } table:
                sources.Add(table);
                return true;
            case JoinParenthesisTableReference group:
                return Collect(group.Join, sources, joins);
            case QualifiedJoin join when join.JoinHint is JoinHint.None or JoinHint.Loop or JoinHint.Hash or JoinHint.Merge:
                if (!Collect(join.FirstTableReference, sources, joins) || !Collect(join.SecondTableReference, sources, joins))
                    return false;
                joins.Add(join);
                return true;
            default:
                return false;
        }
    }

    internal static void ApplyAccess(NamedTableReference table, string indexName, bool seek) =>
        ApplyHints(table, [indexName], seek);

    private static void ApplyHints(NamedTableReference table, IEnumerable<string> names, bool? seek)
    {
        foreach (var hint in table.TableHints.Where(h => h.HintKind is TableHintKind.Index
            or TableHintKind.ForceScan or TableHintKind.ForceSeek).ToArray())
            table.TableHints.Remove(hint);
        var index = new IndexTableHint { HintKind = TableHintKind.Index };
        foreach (var name in names)
            index.IndexValues.Add(new IdentifierOrValueExpression
            {
                Identifier = new Identifier { Value = name, QuoteType = QuoteType.SquareBracket }
            });
        table.TableHints.Add(index);
        if (seek.HasValue)
            table.TableHints.Add(new TableHint
            {
                HintKind = seek.Value
                ? TableHintKind.ForceSeek : TableHintKind.ForceScan
            });
    }

    private static Identifier Name(NamedTableReference table) => table.Alias ?? table.SchemaObject.BaseIdentifier;

    private static bool PreserveStars(QuerySpecification body, List<NamedTableReference> sources)
    {
        for (int i = body.SelectElements.Count - 1; i >= 0; i--)
        {
            if (body.SelectElements[i] is not SelectStarExpression { Qualifier: null }) continue;
            if (sources.Select(s => Name(s).Value).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Count)
                return false;
            body.SelectElements.RemoveAt(i);
            foreach (var source in sources.AsEnumerable().Reverse())
            {
                var qualifier = new MultiPartIdentifier();
                qualifier.Identifiers.Add(Name(source));
                body.SelectElements.Insert(i, new SelectStarExpression { Qualifier = qualifier });
            }
        }
        return true;
    }

    // Move whole conjuncts to the first join where their aliases are available. Keep OR groups intact.
    private static bool ArrangeConditions(NamedTableReference[] ordered, List<QualifiedJoin> joins,
        BooleanExpression[] conditions)
    {
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ordered.Length; i++)
            if (!positions.TryAdd(Name(ordered[i]).Value, i)) return false;
        var buckets = ordered.Select(_ => new List<BooleanExpression>()).ToArray();
        foreach (var term in joins.SelectMany(j => Terms(j.SearchCondition)))
        {
            var visitor = new Aliases();
            term.Accept(visitor);
            if (visitor.Names.Any(n => !positions.ContainsKey(n))) return false;
            var last = visitor.Names.Select(n => positions[n]).DefaultIfEmpty(1).Max();
            buckets[Math.Max(1, last)].Add(term);
        }
        for (int i = 1; i < ordered.Length; i++)
        {
            if (buckets[i].Count == 0) return false;
            conditions[i - 1] = buckets[i].Select(t => (BooleanExpression)new BooleanParenthesisExpression { Expression = t })
                .Aggregate((a, b) => new BooleanBinaryExpression
                { FirstExpression = a, SecondExpression = b, BinaryExpressionType = BooleanBinaryExpressionType.And });
        }
        return true;
    }

    private static IEnumerable<BooleanExpression> Terms(BooleanExpression term) => term switch
    {
        BooleanParenthesisExpression group => Terms(group.Expression),
        BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } and =>
            Terms(and.FirstExpression).Concat(Terms(and.SecondExpression)),
        _ => [term]
    };

    private sealed class Aliases : TSqlFragmentVisitor
    {
        public List<string> Names { get; } = [];
        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            var parts = node.MultiPartIdentifier?.Identifiers;
            Names.Add(parts is { Count: >= 2 } ? parts[^2].Value : "");
        }
    }
}
