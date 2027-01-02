using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed record RelationshipCandidate(RelationshipFinding Finding, ObjectName Table,
    ForeignKeyMetadata? Key = null, IndexMetadata? Index = null)
{
    public ObjectMetadata Apply(ObjectMetadata table)
    {
        if (Table != table.Name) return table;
        if (Index != null) return table with { Indexes = [.. table.Indexes, Index] };
        return table with { ForeignKeys = [.. table.ForeignKeys.Where(k => k.Name != Key!.Name), Key!] };
    }
}

internal static class RelationshipCandidates
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";
    private static string Sql(ObjectMetadata t) => Q(t.Name.Schema ?? "dbo") + "." + Q(t.Name.Name);
    private static string List(IEnumerable<string> names) => string.Join(", ", names.Select(Q));
    private static string Limit(string name) => name[..Math.Min(name.Length, 128)];

    public static IEnumerable<RelationshipCandidate> Find(string scope, QualifiedJoin join,
        IReadOnlyDictionary<string, ObjectMetadata> tables)
    {
        if (join.SecondTableReference is not NamedTableReference node) yield break;
        var alias = node.Alias?.Value ?? node.SchemaObject.BaseIdentifier.Value;
        if (!tables.TryGetValue(alias, out var right)) yield break;
        var pairs = new List<ForeignKeyPair>();
        var filters = new List<LiteralFilter>();
        ObjectMetadata? left = null;
        string? source = null;
        foreach (var term in AccessConditions.Terms(join.SearchCondition))
        {
            if (term is not BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } cmp)
                yield break;
            var (a, b) = (cmp.FirstExpression, cmp.SecondExpression);
            if (Column(b, alias) != null) (a, b) = (b, a);
            if (Column(a, alias) is not string name)
            {
                if (join.QualifiedJoinType == QualifiedJoinType.LeftOuter &&
                    a is ColumnReferenceExpression { MultiPartIdentifier.Identifiers: [var other, _] } &&
                    !Names.Equals(other.Value, alias) && b is IntegerLiteral) continue;
                yield break;
            }
            var column = right.Columns.FirstOrDefault(c => Names.Equals(c.Name, name));
            if (column == null || column.IsComputed) yield break;
            if (b is IntegerLiteral literal && int.TryParse(literal.Value, out var value) &&
                column.SqlType is "int" or "bigint" or "bit" or "smallint" or "tinyint")
            {
                filters.Add(new(column.Name, "=", value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                continue;
            }
            if (b is not ColumnReferenceExpression { Collation: null, MultiPartIdentifier.Identifiers: [var owner, var key] }
                || Names.Equals(owner.Value, alias) || source != null && !Names.Equals(source, owner.Value)
                || !tables.TryGetValue(owner.Value, out left)) yield break;
            source = owner.Value;
            var child = left.Columns.FirstOrDefault(c => Names.Equals(c.Name, key.Value));
            if (child == null || child.IsComputed || child.SqlType != column.SqlType) yield break;
            pairs.Add(new(child.Name, column.Name));
        }
        if (left == null || pairs.Select(p => p.Column).Distinct().Count() != pairs.Count ||
            pairs.Select(p => p.ReferencedColumn).Distinct().Count() != pairs.Count) yield break;
        var keys = pairs.Select(p => p.ReferencedColumn).ToArray();
        if (join.QualifiedJoinType == QualifiedJoinType.LeftOuter)
        {
            LiteralFilter[] facts = [.. filters, .. keys.Select(k => new LiteralFilter(k, "IS NOT NULL"))];
            if (right.Indexes.Any(i => i.IsUnique && !i.IsDisabled && i.OrderedKeys.Count > 0 &&
                i.OrderedKeys.All(k => facts.Any(f => Names.Equals(f.Column, k.Column))) &&
                (i.FilterPredicate == null || FilteredIndexBinding.Bind(i, right, facts, Names).Eligible))) yield break;
            var predicate = string.Join(" AND ", filters.Select(f => Q(f.Column) + " = " + f.SqlValue));
            var where = predicate.Length == 0 ? "" : " WHERE " + predicate;
            var name = Limit($"UX_{right.Name.Name}_{string.Join("_", keys)}_{alias}");
            var target = Sql(right);
            var check = $"""
                SELECT COUNT_BIG(*) AS DuplicateKeys, COALESCE(SUM(n - 1), 0) AS ExcessRows
                FROM (SELECT COUNT_BIG(*) AS n FROM {target}{where}
                      GROUP BY {List(keys)} HAVING COUNT_BIG(*) > 1) AS duplicates;
                """;
            var ddl = $"CREATE UNIQUE NONCLUSTERED INDEX {Q(name)} ON {target} ({List(keys)}){where};";
            yield return new(new(scope, RelationshipKind.UniqueIndex, $"{alias} · {target} ({List(keys)}){where}",
                "Candidate", name, "LEFT JOIN may multiply rows. Confirm uniqueness is a business rule.",
                check, ddl), right.Name, Index: new(name, "NONCLUSTERED", true, keys.Select(k => new IndexKey(k)).ToArray(),
                    [], predicate.Length == 0 ? null : predicate, false));
            yield break;
        }
        if (join.QualifiedJoinType != QualifiedJoinType.Inner || filters.Count != 0) yield break;
        var reverse = pairs.Select(p => new ForeignKeyPair(p.ReferencedColumn, p.Column)).ToArray();
        var forwardKey = Match(left, right, pairs);
        var reverseKey = Match(right, left, reverse);
        if (forwardKey != null) yield return Foreign(scope, left, right, pairs, forwardKey);
        if (reverseKey != null) yield return Foreign(scope, right, left, reverse, reverseKey);
        if (forwardKey != null || reverseKey != null) yield break;
        var parent = Unique(right, keys);
        if (parent == Unique(left, pairs.Select(p => p.Column).ToArray())) yield break;
        yield return parent ? Foreign(scope, left, right, pairs, null) : Foreign(scope, right, left, reverse, null);
    }

    private static string? Column(ScalarExpression expr, string alias) =>
        expr is ColumnReferenceExpression { Collation: null, MultiPartIdentifier.Identifiers: [var a, var c] }
            && Names.Equals(a.Value, alias) ? c.Value : null;

    private static bool Unique(ObjectMetadata table, string[] keys) => table.Indexes.Any(i =>
        i.IsUnique && !i.IsDisabled && i.FilterPredicate == null && i.OrderedKeys.Count == keys.Length &&
        keys.ToHashSet(Names).SetEquals(i.OrderedKeys.Select(k => k.Column)));

    private static ForeignKeyMetadata? Match(ObjectMetadata child, ObjectMetadata parent, IReadOnlyList<ForeignKeyPair> pairs) =>
        child.ForeignKeys.OrderByDescending(k => k.Trusted && !k.Disabled).FirstOrDefault(k =>
            k.Target == parent.Name && k.Columns.Count == pairs.Count && k.Columns.All(pairs.Contains));

    private static RelationshipCandidate Foreign(string scope, ObjectMetadata child, ObjectMetadata parent,
        IReadOnlyList<ForeignKeyPair> pairs, ForeignKeyMetadata? fk)
    {
        if (fk == null)
        {
            var index = parent.Indexes.First(i => i.IsUnique && !i.IsDisabled && i.FilterPredicate == null &&
                i.OrderedKeys.Count == pairs.Count && i.OrderedKeys.All(k => pairs.Any(p => p.ReferencedColumn == k.Column)));
            pairs = index.OrderedKeys.Select(k => pairs.Single(p => p.ReferencedColumn == k.Column)).ToArray();
        }
        var name = fk?.Name ?? Limit($"FK_{child.Name.Name}_{parent.Name.Name}_{pairs[0].Column}");
        var columns = List(pairs.Select(p => p.Column));
        var references = List(pairs.Select(p => p.ReferencedColumn));
        var target = Sql(child);
        var principal = Sql(parent);
        var nonNull = string.Join(" AND ", pairs.Select(p => "c." + Q(p.Column) + " IS NOT NULL"));
        var match = string.Join(" AND ", pairs.Select(p => $"p.{Q(p.ReferencedColumn)} = c.{Q(p.Column)}"));
        var check = $"""
            SELECT COUNT_BIG(*) AS Orphans, COUNT_BIG(*) AS AffectedRows FROM {target} AS c
            WHERE {nonNull} AND NOT EXISTS (SELECT 1 FROM {principal} AS p WHERE {match});
            """;
        var status = fk switch { null => "Missing", { Disabled: true } => "Disabled", { Trusted: true } => "Trusted", _ => "Untrusted" };
        var ddl = fk == null
            ? $"ALTER TABLE {target} WITH CHECK ADD CONSTRAINT {Q(name)} FOREIGN KEY ({columns}) REFERENCES {principal} ({references});"
            : $"ALTER TABLE {target} WITH CHECK CHECK CONSTRAINT {Q(name)};";
        var reason = child.Columns.Any(c => c.IsNullable && pairs.Any(p => p.Column == c.Name))
            ? "Nullable child key. Trust alone cannot eliminate the join."
            : fk == null ? "No visible FK. Confirm the inferred relationship." : "An INNER JOIN requires a trusted, enabled FK for elimination.";
        return new(new(scope, RelationshipKind.ForeignKey, $"{target} ({columns}) → {principal} ({references})",
            status, name, reason, check, status == "Trusted" ? "" : ddl), child.Name, new(name, parent.Name, pairs, true, false));
    }
}
