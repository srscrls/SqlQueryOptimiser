using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal static class RelationshipAnalysis
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static async Task<RelationshipReport> InspectAsync(ExpandedQuery query, IDbConnectionFactory? factory,
        CancellationToken token)
    {
        var findings = new List<RelationshipFinding>();
        var impact = new List<RelationshipImpact>();
        var counts = new Dictionary<string, (long Violations, long Rows)>();
        await using var connection = factory == null ? null : await factory.OpenAsync(token).ConfigureAwait(false);
        await Inspect("Query", query.BindingSql ?? query.Original.Sql, null);
        foreach (var reference in query.References)
            if (reference.Name.Database == null && reference.Name.Server == null &&
                query.ResolvedObjects.GetValueOrDefault(reference.Id) is
                { Kind: ObjectKind.View, DefinitionSql: { } definition } view)
                await Inspect($"{view.Name.Name} · {reference.Alias ?? reference.Id.Value.ToString()}", definition, reference.Id);
        return new(findings, impact, connection != null);

        async Task Inspect(string scope, string sql, ReferenceId? owner)
        {
            token.ThrowIfCancellationRequested();
            var refs = query.References.Where(r => r.ExpandedFrom == owner).ToArray();
            if (refs.Length < 2) return;
            using var reader = new StringReader(sql);
            var script = new TSql170Parser(true).Parse(reader, out var errors);
            if (errors.Count != 0) return;
            var sites = ReferenceVisitor.Collect(script, Names);
            if (!sites.Select(s => s.Name).SequenceEqual(refs.Select(r => r.Name))) return;
            var objects = sites.Zip(refs).Where(x => x.First.Node is NamedTableReference &&
                x.First.Name.Server == null && x.First.Name.Database == null &&
                query.ResolvedObjects.GetValueOrDefault(x.Second.Id) is { Kind: ObjectKind.Table, HasSecurityPolicy: false })
                .ToDictionary(x => x.First.Node, x => query.ResolvedObjects[x.Second.Id]);
            var visitor = new Blocks();
            script.Accept(visitor);
            foreach (var block in visitor.Items)
            {
                if (block.FromClause?.TableReferences is not [QualifiedJoin tree]) continue;
                var joins = new List<QualifiedJoin>();
                TableReference start = tree;
                while (start is QualifiedJoin join)
                {
                    joins.Add(join);
                    start = join.FirstTableReference;
                }
                var sources = joins.Select(j => j.SecondTableReference).Append(start).OfType<NamedTableReference>()
                    .Where(objects.ContainsKey).ToArray();
                var tables = new Dictionary<string, ObjectMetadata>(Names);
                if (sources.Any(n => !tables.TryAdd(n.Alias?.Value ?? n.SchemaObject.BaseIdentifier.Value, objects[n]))) continue;
                var changes = new List<RelationshipCandidate>();
                foreach (var candidate in joins.AsEnumerable().Reverse()
                    .SelectMany(j => RelationshipCandidates.Find(scope, j, tables)).DistinctBy(c => c.Finding.Relationship))
                {
                    token.ThrowIfCancellationRequested();
                    var f = candidate.Finding;
                    if (connection != null)
                    {
                        if (!counts.TryGetValue(f.CheckSql, out var result))
                        {
                            await using var command = connection.CreateCommand();
                            command.CommandText = f.CheckSql;
                            command.CommandTimeout = 120;
                            await using var data = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                            if (!await data.ReadAsync(token).ConfigureAwait(false)) throw new InvalidOperationException("Missing relationship counts.");
                            counts[f.CheckSql] = result = (data.GetInt64(0), data.GetInt64(1));
                        }
                        f = f with
                        {
                            Violations = result.Violations,
                            AffectedRows = result.Rows,
                            ProposalSql = result.Violations == 0 ? f.ProposalSql : ""
                        };
                    }
                    findings.Add(f);
                    if (f.ProposalSql.Length > 0) changes.Add(candidate);
                }
                if (owner == null || changes.Count == 0 || visitor.Items.Count != 1 ||
                    visitor.Unsafe || sources.Length != sites.Length || sources.Length != joins.Count + 1) continue;
                var lookup = sites.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => objects[g.First().Node]);
                impact.AddRange(await Simulate(scope, sql, lookup, tables, visitor.Columns, changes, token));
            }
        }
    }

    private static async Task<List<RelationshipImpact>> Simulate(string scope, string sql,
        Dictionary<ObjectName, ObjectMetadata> lookup, Dictionary<string, ObjectMetadata> tables,
        List<ColumnReferenceExpression> columns, List<RelationshipCandidate> changes, CancellationToken token)
    {
        async Task<ViewJoinDecision[]> Removed(IEnumerable<RelationshipCandidate> actions)
        {
            token.ThrowIfCancellationRequested();
            var decisions = new List<ViewJoinDecision>();
            Task<ObjectMetadata?> Resolve(ObjectName name) => Task.FromResult<ObjectMetadata?>(
                lookup.TryGetValue(name, out var table) ? actions.Aggregate(table, (t, c) => c.Apply(t)) : null);
            await new ViewJoinPruner(Resolve, Names, scope, decisions).Reduce(sql, false);
            return decisions.Where(d => d.Decision == "Removed").ToArray();
        }

        var result = new List<RelationshipImpact>();
        var baseline = await Removed([]);
        var removed = (await Removed(changes)).ExceptBy(baseline.Select(d => d.Alias), d => d.Alias, Names).ToArray();
        if (removed.Length == 0) return result;
        var requirements = removed.ToDictionary(d => d.Alias, _ => new List<string>(), Names);
        // Bound the number of extra pruning passes for very wide views.
        if (changes.Count <= 16)
            foreach (var change in changes)
            {
                var remaining = await Removed(changes.Where(c => c != change));
                foreach (var d in removed.ExceptBy(remaining.Select(r => r.Alias), r => r.Alias, Names))
                    requirements[d.Alias].Add(change.Finding.Name);
            }
        foreach (var decision in removed)
        {
            var alias = decision.Alias;
            var table = tables[alias];
            var required = columns.Where(c => Names.Equals(c.MultiPartIdentifier.Identifiers[0].Value, alias))
                .Select(c => new RequiredColumn(c.MultiPartIdentifier.Identifiers[1].Value, new HashSet<ColumnUse> { ColumnUse.Join })).ToArray();
            var indexes = table.Indexes.Where(i => i.Eligible && i.FilterPredicate == null &&
                i.TypeDescription is "CLUSTERED" or "NONCLUSTERED").ToArray();
            var pages = indexes.Where(i => CoveringIndexes.Missing(table, i, required, Names).Length == 0).Min(i => i.LeafPages);
            var depth = indexes.Where(i => i.OrderedKeys.Count > 0 &&
                required.Any(c => Names.Equals(c.Name, i.OrderedKeys[0].Column))).Min(i => i.Depth);
            result.Add(new(scope, alias, table.Name.Name, decision.Reason, pages, depth,
                requirements[alias].Count > 0 ? string.Join(", ", requirements[alias]) : "Combined scenario"));
        }
        return result;
    }

    private sealed class Blocks : TSqlFragmentVisitor
    {
        public List<QuerySpecification> Items { get; } = [];
        public List<ColumnReferenceExpression> Columns { get; } = [];
        public bool Unsafe { get; private set; }
        public override void Visit(QuerySpecification node) => Items.Add(node);
        public override void Visit(SelectStarExpression node) => Unsafe = true;
        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers.Count != 2) Unsafe = true;
            else Columns.Add(node);
        }
    }
}
