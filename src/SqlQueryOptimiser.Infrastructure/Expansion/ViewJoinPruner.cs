using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Remove one proven redundant input at a time. Rebinding the remaining
/// clauses after each edit exposes join chains without reusing stale source offsets.</summary>
internal sealed class ViewJoinPruner(Func<ObjectName, Task<ObjectMetadata?>> lookup, StringComparer comparer,
    string label, List<ViewJoinDecision> decisions)
{
    private sealed record Source(string Alias, NamedTableReference Node, ObjectMetadata? Table);
    private sealed record Link(string ParentKey, Source Child, string ChildKey);

    public async Task<string> Reduce(string sql, bool distinct)
    {
        var parser = new TSql170Parser(true);
        while (true)
        {
            using var input = new StringReader(sql);
            if (parser.Parse(input, out var errors) is not TSqlScript
                { Batches: [{ Statements: [ViewStatementBody { SelectStatement.QueryExpression:
                    QuerySpecification { FromClause.TableReferences: [var root] } spec }] }] } ||
                errors.Count > 0 || root is not QualifiedJoin) return sql;

            var chain = new List<QualifiedJoin>();
            var first = root;
            while (first is QualifiedJoin join)
            {
                chain.Add(join);
                first = join.FirstTableReference;
            }
            chain.Reverse();
            if (first is not NamedTableReference start || chain.Any(j => j.SecondTableReference is not NamedTableReference ||
                j.QualifiedJoinType is not (QualifiedJoinType.Inner or QualifiedJoinType.LeftOuter) || j.JoinHint != JoinHint.None))
            {
                foreach (var part in chain)
                    decisions.Add(new(label, SqlEdit.Apply(sql, [], part.SecondTableReference),
                        part.QualifiedJoinType.ToString(), "Retained", "Unsupported join shape or join hint."));
                return sql;
            }

            var sources = new Dictionary<string, Source>(comparer);
            var sites = ReferenceVisitor.Collect(spec, comparer);
            foreach (var site in sites)
            {
                if (site.Node is not NamedTableReference named || named.TableHints.Count != 0 ||
                    named.TableSampleClause != null || named.TemporalClause != null) return sql;
                var alias = site.Alias ?? site.Name.Name;
                if (!sources.TryAdd(alias, new(alias, named, await lookup(site.Name)))) return sql;
            }
            var refs = new Columns();
            spec.Accept(refs);
            var retained = new List<ViewJoinDecision>();
            var changed = false;
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                var join = chain[i];
                var right = (NamedTableReference)join.SecondTableReference;
                var isLeft = join.QualifiedJoinType == QualifiedJoinType.LeftOuter;
                var reason = "";
                foreach (var candidate in i == 0 && !isLeft ? new[] { right, start } : new[] { right })
                {
                    var alias = candidate.Alias?.Value ?? candidate.SchemaObject.BaseIdentifier.Value;
                    var source = sources[alias];
                    var uses = refs.Items.Where(c => !Inside(c, join.SearchCondition) &&
                        comparer.Equals(Alias(c), alias)).ToArray();
                    var edits = new List<SqlEdit>();
                    var result = Prove(source, sources, join, uses, distinct, spec, edits, chain);
                    if (result.Proof == null)
                    {
                        if (candidate == right) reason = result.Reason;
                        else reason += $" Reverse ({alias}): {result.Reason}";
                        continue;
                    }
                    if (candidate == right)
                        edits.Add(new(End(join.FirstTableReference), End(join) - End(join.FirstTableReference), ""));
                    else edits.Add(new(join.StartOffset, join.FragmentLength, SqlEdit.Apply(sql, [], right)));
                    sql = SqlEdit.Apply(sql, edits);
                    decisions.Add(new(label, alias, isLeft ? "LEFT" : "INNER", "Removed", result.Proof));
                    changed = true;
                    break;
                }
                if (changed) break;
                retained.Add(new(label, right.Alias?.Value ?? right.SchemaObject.BaseIdentifier.Value,
                    isLeft ? "LEFT" : "INNER", "Retained", reason));
            }
            if (changed) continue;
            decisions.AddRange(retained.AsEnumerable().Reverse());
            return sql;
        }
    }

    private (string? Proof, string Reason) Prove(Source target, Dictionary<string, Source> sources,
        QualifiedJoin join, ColumnReferenceExpression[] uses, bool distinct, QuerySpecification spec,
        List<SqlEdit> edits, List<QualifiedJoin> chain)
    {
        var left = join.QualifiedJoinType == QualifiedJoinType.LeftOuter;
        if (left && uses.Length != 0)
            return (null, "Required by a surviving output, predicate or join.");
        if (left && distinct) return ("The outer DISTINCT absorbs duplicates.", "");
        if (target.Table is not { Kind: ObjectKind.Table } table)
            return (null, "Base table metadata unavailable.");
        var keys = new HashSet<string>(comparer);
        var facts = new List<LiteralFilter>();
        var links = new List<Link>();
        var terms = AccessConditions.Terms(join.SearchCondition).ToArray();
        foreach (var term in terms)
        {
            if (term is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } cmp) continue;
            var (a,b) = (cmp.FirstExpression,cmp.SecondExpression);
            if (b is ColumnReferenceExpression reverse && comparer.Equals(Alias(reverse), target.Alias))
                (a,b) = (b,a);
            if (a is not ColumnReferenceExpression col || !comparer.Equals(Alias(col), target.Alias) ||
                col.Collation != null) continue;
            var name = Name(col);
            var type = table.Columns.FirstOrDefault(c => comparer.Equals(c.Name, name))?.SqlType;
            if (type == null) continue;
            if (b is ColumnReferenceExpression other && other.Collation == null &&
                sources.TryGetValue(Alias(other), out var child) && child != target &&
                child.Table?.Columns.FirstOrDefault(c => comparer.Equals(c.Name, Name(other)))?.SqlType == type)
            {
                keys.Add(name);
                links.Add(new(name, child, Name(other)));
                facts.Add(new(name, "IS NOT NULL"));
            }
            else if (b is IntegerLiteral && type is "int" or "bigint" or "smallint" or "tinyint" or "bit" &&
                FilteredIndexBinding.Read(term,name) is { } literal)
            {
                keys.Add(name);
                facts.Add(literal);
            }
        }

        var unique = table.Indexes.FirstOrDefault(i => i.IsUnique && !i.IsDisabled && i.OrderedKeys.Count > 0 &&
            i.OrderedKeys.All(k => keys.Contains(k.Column)) && (i.FilterPredicate == null ||
            left && FilteredIndexBinding.Bind(i,table,facts.ToArray(),comparer).Eligible));
        if (unique == null) return (null, "No applicable unique key covers the ON equalities. Matches may multiply rows.");
        if (left) return ($"Unused input. {unique.Name} permits at most one match.", "");
        if (table.HasSecurityPolicy) return (null, "Row-level security may hide matching rows.");
        if (links.Count != terms.Length || links.Count == 0 || links.Any(l => l.Child != links[0].Child))
            return (null, "Additional ON conditions can filter rows.");
        var from = links[0].Child;
        if (from.Table is not { Kind: ObjectKind.Table } childTable ||
            chain.Any(j => j.QualifiedJoinType == QualifiedJoinType.LeftOuter && j.SecondTableReference == from.Node))
            return (null, "Referencing input may be null-extended or unresolved.");
        var candidates = childTable.ForeignKeys.Where(f => SameObject(f.Target, table.Name) &&
            f.Columns.Count == links.Count && f.Columns.All(p => links.Any(l =>
                comparer.Equals(l.ParentKey,p.ReferencedColumn) && comparer.Equals(l.ChildKey,p.Column)))).ToArray();
        var fk = candidates.FirstOrDefault(f => f.Trusted && !f.Disabled);
        if (fk == null) return (null, candidates.Length > 0 ?
            $"{candidates[0].Name} is untrusted or disabled." : "No matching trusted foreign key.");
        if (links.Any(l => childTable.Columns.First(c => comparer.Equals(c.Name,l.ChildKey)).IsNullable))
            return (null, $"{fk.Name} has a nullable referencing column.");
        foreach (var use in uses)
        {
            var link = links.FirstOrDefault(l => comparer.Equals(l.ParentKey, Name(use)));
            if (link == null || table.Columns.First(c => comparer.Equals(c.Name,link.ParentKey)).SqlType
                is not ("int" or "bigint" or "smallint" or "tinyint" or "uniqueidentifier"))
                return (null, "Required value cannot be substituted by an identical foreign key.");
            var text = Quote(from.Alias) + "." + Quote(link.ChildKey);
            if (spec.SelectElements.Any(e => e is SelectScalarExpression { ColumnName: null } s && s.Expression == use))
                text += " AS " + Quote(Name(use));
            edits.Add(new(use.StartOffset, use.FragmentLength, text));
        }
        return ($"{fk.Name} is trusted and non-nullable. {unique.Name} ensures exactly one match.", "");
    }

    private bool SameObject(ObjectName a,ObjectName b) => comparer.Equals(a.Name,b.Name) &&
        comparer.Equals(a.Schema,b.Schema) && comparer.Equals(a.Database,b.Database) && comparer.Equals(a.Server,b.Server);
    private static int End(TSqlFragment node) => node.StartOffset + node.FragmentLength;
    private static bool Inside(TSqlFragment node, TSqlFragment parent) =>
        node.StartOffset >= parent.StartOffset && End(node) <= End(parent);
    private static string Alias(ColumnReferenceExpression c) =>
        c.MultiPartIdentifier?.Identifiers is [var alias, _] ? alias.Value : "";
    private static string Name(ColumnReferenceExpression c) => c.MultiPartIdentifier.Identifiers.Last().Value;
    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private sealed class Columns : TSqlFragmentVisitor
    {
        public List<ColumnReferenceExpression> Items { get; } = [];
        public override void Visit(ColumnReferenceExpression node) => Items.Add(node);
    }
}
