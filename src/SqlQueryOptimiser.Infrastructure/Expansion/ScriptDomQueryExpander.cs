using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class ScriptDomQueryExpander(IObjectCatalog catalog, StringComparer? identifierComparer = null)
    : IQueryExpander
{
    public Task<ExpandedQuery> ExpandAsync(ParsedQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return new Expansion(catalog, identifierComparer ?? StringComparer.OrdinalIgnoreCase, cancellationToken)
            .RunAsync(query);
    }

    // Each request owns its cache, reference sequence and active recursion path.
    private sealed class Expansion(IObjectCatalog catalog, StringComparer comparer, CancellationToken token)
    {
        private readonly Dictionary<ObjectName, ObjectMetadata?> cache = [];
        private readonly List<ObjectReference> references = [];
        private readonly Dictionary<ReferenceId, ObjectMetadata> resolved = [];
        private readonly List<Diagnostic> diagnostics = [];
        private readonly List<ObjectName> path = [];
        private readonly List<string> annotations = [];
        private readonly List<ViewJoinDecision> decisions = [];
        private readonly Dictionary<TSqlFragment, QuerySpecification> callers = [];

        private void Register(TSqlFragment script)
        {
            var visitor = new JoinDiagnostics(comparer, diagnostics);
            script.Accept(visitor);
            foreach (var (node, owner) in visitor.Owners) callers[node] = owner;
        }

        private async Task<ObjectMetadata?> Lookup(ObjectName name)
        {
            if (!cache.TryGetValue(name, out var metadata))
                cache[name] = metadata = await catalog.FindAsync(name, token);
            return metadata;
        }
        private int lastId;

        public async Task<ExpandedQuery> RunAsync(ParsedQuery query)
        {
            token.ThrowIfCancellationRequested();
            references.AddRange(query.References);
            lastId = references.Count == 0 ? 0 : references.Max(r => r.Id.Value);
            var script = Parse(query.Sql, out var errors);
            if (errors.Count == 0) Register(script);
            var sites = ReferenceVisitor.Collect(script, comparer);
            var edits = new List<SqlEdit>();
            var aligned = errors.Count == 0 && sites.Select(s => s.Name).SequenceEqual(references.Select(r => r.Name));
            for (var i = 0; i < query.References.Count; i++)
                await VisitAsync(query.References[i], aligned ? sites[i] : null, query.Sql, edits);

            var preview = SqlEdit.Apply(query.Sql, edits);
            if (annotations.Count > 0)
                preview += Environment.NewLine + string.Join(Environment.NewLine, annotations);
            return RedundantJoinEliminator.Apply(new ExpandedQuery(query, preview, references, resolved, diagnostics)
                { ViewJoins = decisions }, comparer);
        }

        private async Task VisitAsync(ObjectReference reference, SqlOccurrence? site, string sql, List<SqlEdit> edits)
        {
            token.ThrowIfCancellationRequested();
            void Warn(string message) => diagnostics.Add(new(DiagnosticSeverity.Warning, message, reference.Id));

            var metadata = await Lookup(reference.Name);
            if (metadata is null)
            {
                Warn($"Cannot resolve {reference.Name.Name}.");
                return;
            }

            resolved.Add(reference.Id, metadata);
            if (metadata.Kind == ObjectKind.Table) return;
            if (path.Contains(metadata.Name))
            {
                var chain = path.Append(metadata.Name).Select(n => $"{n.Schema}.{n.Name}");
                Warn($"Circular dependency: {string.Join(" -> ", chain)}");
                return;
            }
            if (path.Count >= 32 || references.Count >= 10000)
            {
                Warn("Expansion limit reached. Dependencies are incomplete.");
                return;
            }
            if (string.IsNullOrWhiteSpace(metadata.DefinitionSql))
            {
                Warn($"Definition unavailable for {metadata.Name.Name}.");
                return;
            }

            var definition = metadata.DefinitionSql;
            var script = Parse(definition, out var errors);
            var statements = script.Batches.SelectMany(b => b.Statements).ToArray();
            if (errors.Count > 0 || statements.Length != 1 ||
                statements[0] is not (ViewStatementBody or FunctionStatementBody))
            {
                Warn($"Cannot parse definition of {metadata.Name.Name}: {errors.FirstOrDefault()?.Message ?? "Expected a view or function."}");
                return;
            }

            var module = statements[0];
            if (site != null && callers.TryGetValue(site.Node, out var caller) &&
                module is ViewStatementBody view && view.SelectStatement.QueryExpression is QuerySpecification viewQuery &&
                (metadata.Columns.Count == 0 || metadata.Columns.Count == viewQuery.SelectElements.Count))
            {
                var pruning = new List<SqlEdit>();
                var ordinals = new List<int>();
                var label = $"{metadata.Name.Name} #{reference.Id.Value}";
                var pending = new List<ViewJoinDecision>();
                await ViewPruner.PruneAsync(caller, site, view, definition, pruning, ordinals, comparer,
                    Lookup, label, pending);
                if (pending.Count == 0 && viewQuery.FromClause?.TableReferences is [QualifiedJoin tree])
                {
                    for (QualifiedJoin? join = tree; join != null; join = join.FirstTableReference as QualifiedJoin)
                    {
                        var right = join.SecondTableReference;
                        var alias = (right as TableReferenceWithAlias)?.Alias?.Value ??
                            (right as NamedTableReference)?.SchemaObject.BaseIdentifier.Value ?? "Expression";
                        pending.Add(new(label, alias, join.QualifiedJoinType.ToString(), "Retained",
                            "The view projection or caller scope could not be safely reduced."));
                    }
                }
                if (pruning.Count == 0) decisions.AddRange(pending);
                if (pruning.Count > 0)
                {
                    var reduced = SqlEdit.Apply(definition, pruning);
                    var parsed = Parse(reduced, out var parseErrors);
                    if (parseErrors.Count == 0 && parsed.Batches is [{ Statements: [ViewStatementBody pruned] }])
                    {
                        decisions.AddRange(pending);
                        // Keep the catalog cache intact. Another alias may need different outputs.
                        resolved[reference.Id] = metadata with
                        {
                            DefinitionSql = reduced,
                            Columns = metadata.Columns.Count == 0 ? [] : ordinals.Select(i => metadata.Columns[i]).ToArray()
                        };
                        definition = reduced;
                        module = pruned;
                    }
                }
            }

            if (module is ViewStatementBody) Register(module);
            var nested = new List<SqlEdit>();
            SqlEdit.BindArguments(module, site, sql, edits, nested, comparer);
            path.Add(metadata.Name);
            foreach (var child in ReferenceVisitor.Collect(module, comparer))
            {
                if (references.Count >= 10000)
                {
                    Warn("Reference limit reached. Dependencies are incomplete.");
                    break;
                }
                var dependency = new ObjectReference(new(++lastId), child.Name, child.Alias, reference.Id);
                references.Add(dependency);
                await VisitAsync(dependency, child, definition, nested);
            }
            path.RemoveAt(path.Count - 1);

            var edit = SqlEdit.Inline(module, definition, nested, site);
            if (edit is not null)
                edits.Add(edit);
            else
            {
                var body = SqlEdit.Apply(definition, nested);
                annotations.Add($"-- Reference {reference.Id.Value} (definition only)\n" +
                    string.Join("\n", body.ReplaceLineEndings("\n").Split('\n').Select(line => "-- " + line)));
            }
        }

        private static TSqlScript Parse(string sql, out IList<ParseError> errors)
        {
            using var reader = new StringReader(sql);
            return (TSqlScript)new TSql170Parser(true).Parse(reader, out errors);
        }
    }
}
