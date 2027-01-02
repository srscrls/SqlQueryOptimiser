using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class ScriptDomDependencyAnalyser(StringComparer? identifierComparer = null, IIndexAnalyser? indexAnalyser = null,
    IQueryBlockAnalyser? blocks = null) : IDependencyAnalyser
{
    public DependencyAnalysis Analyse(ExpandedQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var prepared = (blocks ?? new ScriptDomQueryBlockAnalyser(identifierComparer)).Analyse(query);
        var result = new Analysis(prepared, identifierComparer ?? StringComparer.OrdinalIgnoreCase, indexAnalyser ?? new IndexAnalyser()).Run();
        if (!prepared.Blocks.HasBoundaries)
            return result with { Ordering = OrderBinder.Read(result, identifierComparer ?? StringComparer.OrdinalIgnoreCase) };
        if (prepared.Blocks.Blocks.Count != 2 ||
            prepared.Diagnostics.Concat(result.Diagnostics).Any(d => d.Severity != DiagnosticSeverity.Information) ||
            AggregateJoinPlanner.TryPlan(result) is not { } plan) return result;
        return result with { Query = prepared with { Blocks = prepared.Blocks with { AggregatePlan = plan } } };
    }

    // Delay projection binding until a consumer requests the output. This avoids
    // charging a table for every column exposed by a view or derived table.
    private sealed record Output(string? Name, Action<ColumnUse> Require, BoundColumn? Origin = null)
    {
        private readonly HashSet<ColumnUse> applied = [];
        public void Use(ColumnUse use)
        {
            if (applied.Add(use)) Require(use);
        }
    }

    private sealed record Source(string Alias, List<Output> Columns);
    private sealed class Scope(Scope? parent)
    {
        public Scope? Parent => parent;
        public List<Source> Sources { get; } = [];
    }

    private sealed class Analysis(ExpandedQuery query, StringComparer comparer, IIndexAnalyser indexAnalyser)
    {
        private readonly Dictionary<ReferenceId, Dictionary<string, HashSet<ColumnUse>>> uses = [];
        public QueryParameters Parameters => query.Parameters;
        public bool Reused(string name) => query.Blocks.Blocks.Any(b =>
            b.Kind == BlockKind.Cte && b.References > 1 && comparer.Equals(name, b.Name));
        public AccessConditions Conditions { get; } = new(query.Parameters);
        private readonly Dictionary<ReferenceId, List<ColumnPredicate>> predicates = [];
        public void Record(ReferenceId id, ColumnPredicate predicate)
        {
            if (!predicates.TryGetValue(id, out var list)) predicates[id] = list = [];
            list.Add(predicate);
        }

        private readonly List<Diagnostic> diagnostics = [];
        private readonly ILookup<ReferenceId?, ObjectReference> children = query.References.ToLookup(r => r.ExpandedFrom);

        public DependencyAnalysis Run()
        {
            foreach (var table in query.UnderlyingTables) uses[table.Id] = new(comparer);
            ReadModule(query.BindingSql ?? query.Original.Sql, null, null);
            var resolved = new Dictionary<ReferenceId, ObjectMetadata>(query.ResolvedObjects);
            var dependencies = new List<ObjectDependency>();
            var complete = diagnostics.Count == 0 && !query.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information);
            foreach (var table in query.UnderlyingTables)
            {
                var original = query.ResolvedObjects[table.Id];
                var factsForFilter = complete ? Conditions.Literals(table.Id) : [];
                var metadata = original with
                {
                    Indexes = original.Indexes.Select(i => FilteredIndexBinding.Bind(i, original, factsForFilter, comparer)).ToArray()
                };
                resolved[table.Id] = metadata;
                var columns = metadata.Columns.Where(c => uses[table.Id].ContainsKey(c.Name))
                    .Select(c => new RequiredColumn(c.Name, uses[table.Id][c.Name])).ToArray();
                var indexes = complete ? CoveringIndexes.Find(metadata, columns, comparer) : [];
                var facts = predicates.GetValueOrDefault(table.Id) ?? [];
                dependencies.Add(new(table.Id, columns, indexes)
                {
                    Seeks = metadata.Indexes.ToDictionary(i => i.Name,
                        i => indexAnalyser.Assess(i, columns, facts, complete))
                });
            }
            var boundQuery = query with { ResolvedObjects = resolved };
            return new(boundQuery, dependencies, diagnostics)
            {
                Conditions = Conditions.Assess(boundQuery, indexAnalyser, complete)
            };
        }

        // A predicate in a correlated or reused query block need not constrain its outer table.
        private sealed class FilterScope : TSqlFragmentVisitor
        {
            public int Blocks { get; private set; }
            public bool Outer { get; private set; }
            public override void Visit(QuerySpecification node) => Blocks++;
            public override void Visit(QualifiedJoin node) => Outer |= node.QualifiedJoinType != QualifiedJoinType.Inner;
        }

        private List<Output> ReadModule(string sql, ReferenceId? parent, ObjectMetadata? metadata)
        {
            using var input = new StringReader(sql);
            var script = (TSqlScript)new TSql170Parser(true).Parse(input, out var errors);
            var scope = new FilterScope();
            script.Accept(scope);
            Conditions.AllowLiteralFilters = parent == null && scope.Blocks == 1 &&
                query.References.All(r => query.ResolvedObjects.GetValueOrDefault(r.Id)?.Kind == ObjectKind.Table);
            Conditions.HasOuterJoin = scope.Outer;
            var sites = ReferenceVisitor.Collect(script, comparer);
            var refs = children[parent].ToArray();
            if (errors.Count > 0 || !sites.Select(s => s.Name).SequenceEqual(refs.Select(r => r.Name)))
            {
                Warn("Incomplete or inconsistent expansion. Cannot bind module references.", parent);
                return [];
            }

            var bindings = new Dictionary<TSqlFragment, List<Output>>();
            for (var i = 0; i < sites.Length; i++)
            {
                var reference = refs[i];
                if (!query.ResolvedObjects.TryGetValue(reference.Id, out var obj))
                {
                    Warn($"Unresolved source {reference.Name.Name}.", reference.Id);
                    continue;
                }
                if (obj.Kind == ObjectKind.Table)
                {
                    bindings[sites[i].Node] = obj.Columns.Select(c => new Output(c.Name, use =>
                    {
                        var map = uses[reference.Id];
                        if (!map.TryGetValue(c.Name, out var roles)) map[c.Name] = roles = [];
                        roles.Add(use);
                    }, new(reference.Id, c.Name))).ToList();
                }
                else if (obj.DefinitionSql is { } definition)
                    bindings[sites[i].Node] = ReadModule(definition, reference.Id, obj);
                else Warn($"Definition unavailable for {obj.Name.Name}.", reference.Id);
            }

            var visitor = new ModuleVisitor(this, bindings, comparer);
            var statement = script.Batches.SelectMany(b => b.Statements).FirstOrDefault();
            var select = statement switch
            {
                ViewStatementBody view => view.SelectStatement,
                FunctionStatementBody { ReturnType: SelectFunctionReturnType result } => result.SelectStatement,
                _ => null
            };
            if (select != null)
            {
                var outputs = visitor.Select(select);
                if (statement is ViewStatementBody { Columns.Count: > 0 } viewBody)
                    Rename(outputs, viewBody.Columns.Select(c => c.Value));
                else if (metadata?.Columns.Count > 0)
                    Rename(outputs, metadata.Columns.Select(c => c.Name));
                return outputs;
            }

            script.Accept(visitor);
            // Procedural functions execute their own statements. Their return
            // variables cannot be mapped one-to-one to a particular SELECT.
            return metadata?.Columns.Select(c => new Output(c.Name, _ => { })).ToList() ?? [];
        }

        public void Rename(List<Output> outputs, IEnumerable<string> names)
        {
            var aliases = names.ToArray();
            if (aliases.Length == 0) return;
            if (aliases.Length != outputs.Count)
            {
                Warn("Output column count does not match the declared column list.");
                return;
            }
            for (var i = 0; i < aliases.Length; i++) outputs[i] = outputs[i] with { Name = aliases[i] };
        }

        public void Warn(string message, ReferenceId? id = null) =>
            diagnostics.Add(new(DiagnosticSeverity.Warning, message, id));
    }

    private sealed class ModuleVisitor(Analysis analysis, Dictionary<TSqlFragment, List<Output>> bindings,
        StringComparer comparer) : TSqlFragmentVisitor
    {
        private readonly Dictionary<string, List<Output>> ctes = new(comparer);

        public override void ExplicitVisit(SelectStatement node)
        {
            RequireAll(Select(node));
            ctes.Clear();
        }

        public override void ExplicitVisit(QuerySpecification node) => RequireAll(Query(node, null));

        public override void ExplicitVisit(InsertStatement node)
        {
            LoadCtes(node.WithCtesAndXmlNamespaces);
            node.InsertSpecification?.Accept(this);
            ctes.Clear();
        }

        public List<Output> Select(SelectStatement statement)
        {
            LoadCtes(statement.WithCtesAndXmlNamespaces);
            return Query(statement.QueryExpression, null);
        }

        private void LoadCtes(WithCtesAndXmlNamespaces? clause)
        {
            if (clause is null) return;
            foreach (var cte in clause.CommonTableExpressions)
            {
                var columns = Query(cte.QueryExpression, null);
                analysis.Rename(columns, cte.Columns.Select(c => c.Value));
                // Different consumers may apply mutually exclusive filters to the same definition.
                ctes[cte.ExpressionName.Value] = analysis.Reused(cte.ExpressionName.Value)
                    ? columns.Select(c => c with { Origin = null }).ToList() : columns;
            }
        }

        private static void RequireAll(IEnumerable<Output> outputs)
        {
            foreach (var output in outputs) output.Use(ColumnUse.Projection);
        }

        private List<Output> Query(QueryExpression expression, Scope? parent)
        {
            if (expression is QueryParenthesisExpression parens) return Query(parens.QueryExpression, parent);
            if (expression is BinaryQueryExpression binary)
            {
                var left = Query(binary.FirstQueryExpression, parent);
                var right = Query(binary.SecondQueryExpression, parent);
                if (!binary.All) { RequireAll(left); RequireAll(right); }
                if (left.Count != right.Count) analysis.Warn("Set operation column counts differ.");
                return left.Zip(right, (a,b) => new Output(a.Name, use => { a.Use(use); b.Use(use); })).ToList();
            }
            if (expression is not QuerySpecification select)
            {
                analysis.Warn("Unsupported query expression.");
                return [];
            }
            var scope = new Scope(parent);
            if (select.FromClause != null)
                foreach (var table in select.FromClause.TableReferences) AddSource(scope, table);

            var outputs = new List<Output>();
            foreach (var element in select.SelectElements)
            {
                if (element is SelectStarExpression star)
                {
                    var qualifier = star.Qualifier?.Identifiers.Last().Value;
                    var sources = scope.Sources.Where(s => qualifier == null || comparer.Equals(qualifier, s.Alias)).ToArray();
                    if (sources.Length == 0) analysis.Warn("Unresolved wildcard.");
                    outputs.AddRange(sources.SelectMany(s => s.Columns));
                }
                else if (element is SelectScalarExpression scalar)
                {
                    var name = scalar.ColumnName?.Value ??
                        (scalar.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers.Last().Value;
                    var origin = scalar.Expression is ColumnReferenceExpression direct
                        ? Resolve(direct, scope)?.Origin : null;
                    outputs.Add(new(name, use => Read(scalar.Expression, scope, use), origin));
                }
                else Read(element, scope, ColumnUse.Projection);
            }

            analysis.Conditions.Read(select.WhereClause?.SearchCondition, c => Resolve(c, scope)?.Origin);
            AnalysePredicate(select.WhereClause?.SearchCondition, scope);
            Read(select.WhereClause, scope, ColumnUse.Filter);
            Read(select.HavingClause, scope, ColumnUse.Filter);
            Read(select.GroupByClause, scope, ColumnUse.Grouping);
            Read(select.OrderByClause, scope, ColumnUse.Ordering, outputs);
            Read(select.TopRowFilter, scope, ColumnUse.Filter);
            if (select.UniqueRowFilter == UniqueRowFilter.Distinct) RequireAll(outputs);
            // A predicate outside a row limit or grouping cannot be assumed to reach the scan.
            if (select.TopRowFilter != null || select.OffsetClause != null || select.GroupByClause != null ||
                select.WindowClause != null || select.SelectElements.Any(e => e is SelectScalarExpression { Expression: FunctionCall { OverClause: not null } }))
                return outputs.Select(o => o with { Origin = null }).ToList();
            return outputs;
        }

        private void AnalysePredicate(BooleanExpression? condition, Scope scope) =>
            new PredicateReader(c => Resolve(c, scope)?.Origin, analysis.Record, analysis.Parameters).Read(condition);

        private void AddSource(Scope scope, TableReference table)
        {
            if (table is JoinTableReference join)
            {
                var start = scope.Sources.Count;
                AddSource(scope, join.FirstTableReference);
                var split = scope.Sources.Count;
                AddSource(scope, join.SecondTableReference);
                if (join is QualifiedJoin qualified)
                {
                    HashSet<ReferenceId> Origins(int from, int to) => scope.Sources.GetRange(from, to - from)
                        .SelectMany(s => s.Columns).Select(c => c.Origin).OfType<BoundColumn>()
                        .Select(c => c.Reference).ToHashSet();
                    analysis.Conditions.Read(qualified.SearchCondition, c => Resolve(c, scope)?.Origin,
                        qualified.QualifiedJoinType, Origins(start, split), Origins(split, scope.Sources.Count));
                    if (qualified.QualifiedJoinType == QualifiedJoinType.Inner)
                        AnalysePredicate(qualified.SearchCondition, scope);
                    Read(qualified.SearchCondition, scope, ColumnUse.Join);
                }
                return;
            }
            if (table is JoinParenthesisTableReference group)
            {
                AddSource(scope, group.Join);
                return;
            }
            if (table is QueryDerivedTable derived)
            {
                var columns = Query(derived.QueryExpression, scope);
                analysis.Rename(columns, derived.Columns.Select(c => c.Value));
                scope.Sources.Add(new(derived.Alias.Value, columns));
                return;
            }
            string? name = table switch
            {
                NamedTableReference named => named.SchemaObject.BaseIdentifier.Value,
                SchemaObjectFunctionTableReference function => function.SchemaObject.BaseIdentifier.Value,
                _ => null
            };
            if (name == null)
            {
                analysis.Warn($"Unsupported source {table.GetType().Name}.");
                return;
            }
            if (table is SchemaObjectFunctionTableReference call)
                foreach (var argument in call.Parameters) Read(argument, scope, ColumnUse.FunctionArgument);
            if (!bindings.TryGetValue(table, out var fields) && !ctes.TryGetValue(name, out fields))
            {
                analysis.Warn($"Cannot bind source {name}.");
                return;
            }
            scope.Sources.Add(new(((TableReferenceWithAlias)table).Alias?.Value ?? name, fields));
        }

        private void Read(TSqlFragment? fragment, Scope scope, ColumnUse use, List<Output>? aliases = null)
        {
            fragment?.Accept(new ExpressionVisitor(this, scope, use, aliases));
        }

        private Output? Resolve(ColumnReferenceExpression column, Scope scope, bool report = false)
        {
            var parts = column.MultiPartIdentifier?.Identifiers;
            if (parts == null || parts.Count == 0 || column.ColumnType == ColumnType.Wildcard) return null;
            var name = parts[^1].Value;
            var qualifier = parts.Count > 1 ? parts[^2].Value : null;
            for (Scope? current = scope; current != null; current = current.Parent)
            {
                var sources = current.Sources.Where(s => qualifier == null || comparer.Equals(s.Alias, qualifier)).ToArray();
                var found = sources.SelectMany(s => s.Columns).Where(c => comparer.Equals(c.Name, name)).ToArray();
                if (found.Length == 1) return found[0];
                if (found.Length > 1)
                {
                    if (report) analysis.Warn($"Ambiguous column {name}.");
                    return null;
                }
                if (qualifier != null && sources.Length > 0) break;
            }
            if (report) analysis.Warn($"Unresolved column {name}.");
            return null;
        }

        private void Bind(ColumnReferenceExpression column, Scope scope, ColumnUse use, List<Output>? aliases)
        {
            var parts = column.MultiPartIdentifier?.Identifiers;
            var alias = parts?.Count == 1 ? aliases?.FirstOrDefault(o => comparer.Equals(o.Name, parts[0].Value)) : null;
            (alias ?? Resolve(column, scope, report: true))?.Use(use);
        }
        private sealed class ExpressionVisitor(ModuleVisitor owner, Scope scope, ColumnUse use, List<Output>? aliases)
            : TSqlFragmentVisitor
        {
            private int functionDepth;

            public override void ExplicitVisit(ColumnReferenceExpression column)
            {
                owner.Bind(column, scope, use, aliases);
                if (functionDepth > 0 && use != ColumnUse.FunctionArgument)
                    owner.Bind(column, scope, ColumnUse.FunctionArgument, aliases);
            }

            public override void ExplicitVisit(ScalarSubquery query) =>
                RequireAll(owner.Query(query.QueryExpression, scope));

            public override void ExplicitVisit(ExistsPredicate predicate)
            {
                // EXISTS consumes only row presence, even for SELECT *.
                owner.Query(predicate.Subquery.QueryExpression, scope);
            }

            public override void ExplicitVisit(FunctionCall call)
            {
                functionDepth++;
                base.ExplicitVisit(call);
                functionDepth--;
            }

            public override void ExplicitVisit(OverClause window)
            {
                foreach (var partition in window.Partitions)
                    owner.Read(partition, scope, ColumnUse.Grouping);
                owner.Read(window.OrderByClause, scope, ColumnUse.Ordering);
            }
        }
    }
}
