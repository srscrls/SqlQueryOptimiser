using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class SqlMaterialisationPlanner(StringComparer? identifierComparer = null) : IMaterialisationPlanner
{
    // Comparison only accepts instances generated here, never user-supplied batches.
    internal sealed class Generated(string original, string sql, IReadOnlyList<TempTableStep> steps) : IMaterialisationPlan
    {
        public string Original { get; } = original;
        public string Sql { get; } = sql;
        public IReadOnlyList<TempTableStep> Steps { get; } = steps;
    }

    internal static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    public BlockReport Plan(ExpandedQuery query, BlockReport report) => Build(query, report, null);

    internal sealed class Alternative(QueryBlock block, BlockStrategy storage)
    {
        public QueryBlock Block { get; } = block;
        public BlockStrategy Storage { get; } = storage;
        public string? Preserve { get; set; }
        public string? Inline { get; set; }
        public BooleanExpression? PushedFilter { get; set; }
        public List<BooleanExpression?> ConsumerFilters { get; } = [];
    }

    internal BlockReport Build(ExpandedQuery query, BlockReport report, Alternative? alternative)
    {
        var comparer = identifierComparer ?? StringComparer.OrdinalIgnoreCase;
        var sql = query.BindingSql ?? query.Original.Sql;
        using var input = new StringReader(sql);
        if (new TSql170Parser(true).Parse(input, out var errors) is not TSqlScript
            { Batches: [{ Statements: [SelectStatement { Into: null, OptimizerHints.Count: 0 } select] }] }
            || errors.Count != 0 || select.WithCtesAndXmlNamespaces?.XmlNamespaces != null ||
            query.References.Any(r => !query.ResolvedObjects.TryGetValue(r.Id, out var obj) || obj.Kind != ObjectKind.Table))
            return Skip("Requires a single SELECT with resolved base tables and no query hints.");

        var nodes = new Nodes();
        select.Accept(nodes);
        if (nodes.Unsafe || sql.Contains("#sqo_", StringComparison.OrdinalIgnoreCase))
            return Skip("A volatile expression, row limit, hint or unsupported source prevents staging.");
        var sources = ReferenceVisitor.Collect(select, comparer).Zip(query.References)
            .ToDictionary(pair => pair.First.Node, pair => query.ResolvedObjects[pair.Second.Id]);
        var edits = new List<Edit>();
        var steps = new List<TempTableStep>();
        var commands = new List<string>();
        var ctes = report.Blocks.Where(b => b.Kind == BlockKind.Cte).ToArray();
        var root = report.Blocks[0];
        var targets = report.Blocks.Where(b => b.Kind is not (BlockKind.Main or BlockKind.Branch)).ToArray();
        if (targets.Length == 0) return Skip("Set branches alone do not require staging.");
        // CTEs are declared in dependency order. Stage nested inputs before their consumers.
        foreach (var cte in ctes)
        {
            var failure = Stage(cte);
            if (failure != null) return Skip(failure);
        }
        var problem = Stage(root);
        if (problem != null) return Skip(problem);
        var final = alternative == null ? Render(root) : Render(root with
        {
            Sql = sql.Substring(select.StartOffset, select.FragmentLength).TrimEnd(';'),
            StartOffset = select.StartOffset
        });
        commands.Add(final + ";");
        commands.AddRange(steps.AsEnumerable().Reverse().Select(s => $"DROP TABLE {Quote(s.Table)};"));
        var batch = string.Join(Environment.NewLine + Environment.NewLine, commands);
        if (!Valid(batch, steps)) return Skip("The generated batch could not be verified.");
        return report with
        {
            Materialisation = new Generated(query.Original.Sql, batch, steps),
            MaterialisationMessage = "Optional plan. Compare includes loading, index builds and cleanup. Pages estimate stored data only."
        };

        BlockReport Skip(string reason) => report with { MaterialisationMessage = reason };

        string Render(QueryBlock block)
        {
            var start = block.StartOffset;
            var end = start + block.Sql.Length;
            var output = block.Sql;
            var boundary = end;
            // Containing replacements already incorporate their descendants.
            foreach (var edit in edits.Where(e => e.Start >= start && e.End <= end)
                .OrderByDescending(e => e.End).ThenBy(e => e.Start))
            {
                if (edit.End > boundary) continue;
                output = output.Remove(edit.Start - start, edit.End - edit.Start).Insert(edit.Start - start, edit.Text);
                boundary = edit.Start;
            }
            return output;
        }

        string? Stage(QueryBlock block)
        {
            foreach (var child in report.Blocks.Where(b => b.ParentId == block.Id && b.Kind != BlockKind.Cte))
            {
                var failure = Stage(child);
                if (failure != null) return failure;
            }
            if (block.Kind is BlockKind.Main or BlockKind.Branch ||
                alternative != null && alternative.Block.Id != block.Id) return null;
            if (block.Correlated && block.Kind != BlockKind.Apply)
                return $"Block {block.Id} depends on an outer row and cannot be evaluated once.";
            if (block.Columns.Count == 0 || block.Columns.Count > 1024 ||
                block.Inputs.Any(i => i.BlockId == null && i.Rows == null && i.Source == i.Alias &&
                    ctes.Any(c => comparer.Equals(i.Source, c.Name))))
                return $"Block {block.Id} has incomplete or recursive output metadata.";

            var temp = "#sqo_" + block.Id;
            var name = Quote(temp);
            var body = Render(block);
            var inputBlock = block;
            var keys = new List<string>();
            var reason = "No eligible lookup key";
            var consumers = new List<(string Alias, int Offset)>();
            var derived = nodes.Derived.FirstOrDefault(d => d.QueryExpression.StartOffset == block.StartOffset);
            if (block.Kind == BlockKind.Cte)
            {
                var definition = select.WithCtesAndXmlNamespaces!.CommonTableExpressions
                    .First(c => c.QueryExpression.StartOffset == block.StartOffset);
                var uses = nodes.Named.Where(n => !sources.ContainsKey(n) &&
                    comparer.Equals(n.SchemaObject.BaseIdentifier.Value, block.Name)).ToArray();
                if (uses.Length == 0 || uses.Any(n => n.StartOffset < End(definition)))
                    return $"CTE {block.Name} is recursive or unused.";
                foreach (var use in uses)
                {
                    var alias = use.Alias?.Value ?? block.Name;
                    if (alternative == null) edits.Add(new(use.StartOffset, End(use), $"{name} AS {Quote(alias)}"));
                    consumers.Add((alias, use.StartOffset));
                }
                if (alternative != null)
                {
                    edits.Add(new(block.StartOffset, block.StartOffset + block.Sql.Length, $"SELECT * FROM {name}"));
                    var inline = sql;
                    foreach (var use in uses.OrderByDescending(u => u.StartOffset))
                    {
                        var alias = Quote(use.Alias?.Value ?? block.Name);
                        var columns = string.Join(", ", block.Columns.Select(c => Quote(c.Name)));
                        inline = inline.Remove(use.StartOffset, use.FragmentLength)
                            .Insert(use.StartOffset, $"({body}) AS {alias} ({columns})");
                    }
                    // Keep other definitions in declaration order.
                    var clause = select.WithCtesAndXmlNamespaces!;
                    var position = clause.CommonTableExpressions.IndexOf(definition);
                    var from = definition.StartOffset;
                    var until = End(definition);
                    if (clause.CommonTableExpressions.Count == 1) { from = clause.StartOffset; until = End(clause); }
                    else if (position > 0) from = End(clause.CommonTableExpressions[position - 1]);
                    else until = clause.CommonTableExpressions[1].StartOffset;
                    alternative.Inline = inline.Remove(from, until - from);
                }
            }
            else if (derived != null)
            {
                var alias = derived.Alias.Value;
                var replacement = $"{name} AS {Quote(alias)}";
                consumers.Add((alias, derived.StartOffset));
                if (block.Kind == BlockKind.Apply)
                {
                    var join = nodes.Applies.FirstOrDefault(j => j.SecondTableReference == derived);
                    var parent = report.Blocks.First(b => b.Id == block.ParentId);
                    if (join == null || parent != root || targets.Length != 1 ||
                        derived.QueryExpression is not QuerySpecification { FromClause.TableReferences: [var local] } ||
                        !sources.TryGetValue(local, out var metadata) ||
                        ApplyJoin.Read(join, block, parent, metadata, comparer, nodes.HasStar) is not { } apply)
                        return "APPLY requires a simple projection and direct equality correlations without row limits.";
                    body = apply.Body;
                    inputBlock = apply.Input;
                    keys.AddRange(apply.Keys);
                    reason = "APPLY equality join";
                    var start = End(join.FirstTableReference);
                    var end = End(join);
                    var suffix = $" AS {Quote(alias)} ON {apply.On}";
                    edits.Add(new(start, end, $" INNER JOIN {name}{suffix}"));
                    var direct = root.Sql[..(start - root.StartOffset)] + $" INNER JOIN ({body}){suffix}" +
                        root.Sql[(end - root.StartOffset)..];
                    if (alternative != null)
                    {
                        alternative.Inline = direct;
                        alternative.Preserve = root.Sql[..(start - root.StartOffset)] +
                            $" INNER JOIN ({body.Insert(6, " TOP (9223372036854775807)")}){suffix}" +
                            root.Sql[(end - root.StartOffset)..];
                    }
                    report = report with { RewrittenSql = direct,
                        Transformations = ["Converted CROSS APPLY equality predicates to an INNER JOIN."] };
                }
                else edits.Add(new(derived.StartOffset, End(derived), replacement));
            }
            else if (block.Kind is BlockKind.Scalar or BlockKind.Exists or BlockKind.In)
            {
                if (block.Kind != BlockKind.Exists && block.Columns.Count != 1)
                    return "A scalar or IN subquery must return one column.";
                var projection = block.Kind == BlockKind.Exists ? "1" : Quote(block.Columns[0].Name);
                edits.Add(new(block.StartOffset, block.StartOffset + block.Sql.Length, $"SELECT {projection} FROM {name}"));
                if (block.Kind == BlockKind.In)
                {
                    keys.Add(block.Columns[0].Name);
                    reason = "IN membership";
                }
            }
            else return "Unrecognised block source.";

            var labels = inputBlock.Columns.Select(c => c.Name).ToArray();
            if (labels.Length > 1024 || labels.Any(n => string.IsNullOrEmpty(n) || n.Length > 128) ||
                labels.Distinct(comparer).Count() != labels.Length)
                return $"Block {block.Id} requires distinct output names.";
            var names = string.Join(", ", labels.Select(Quote));
            var stagingAlias = "stage";
            var filter = "";
            if (consumers is [(var onlyAlias, var offsetOfUse)] && select.QueryExpression is QuerySpecification
                { FromClause.TableReferences: [TableReferenceWithAlias one], WhereClause: { } where } &&
                one.StartOffset == offsetOfUse && CanCopy(where.SearchCondition, onlyAlias, labels, comparer))
            {
                // A single consumer sees precisely the same named output. Keep the final predicate
                // and filter the load as well, so rejected rows never need to be written to tempdb.
                stagingAlias = onlyAlias;
                if (alternative != null) alternative.PushedFilter = where.SearchCondition;
                filter = "\n" + sql.Substring(where.StartOffset, where.FragmentLength);
                inputBlock = inputBlock with { OutputRows = root.FilteredRows };
                reason = "Filtered during load";
            }
            var fromSql = $"\nFROM (\n{body}\n) AS {Quote(stagingAlias)} ({names}){filter}";
            var prefix = "";
            if (alternative != null)
            {
                var preceding = select.WithCtesAndXmlNamespaces?.CommonTableExpressions
                    .Where(c => End(c) <= block.StartOffset)
                    .Select(c => sql.Substring(c.StartOffset, c.FragmentLength)).ToArray();
                if (preceding is { Length: > 0 }) prefix = "WITH " + string.Join(",\n", preceding) + "\n";
                alternative.Preserve ??= sql.Remove(block.StartOffset, block.Sql.Length)
                    .Insert(block.StartOffset, "SELECT TOP (9223372036854775807) *" + fromSql);
            }
            commands.Add($"{prefix}SELECT * INTO {name}{fromSql};");

            if (alternative != null && filter.Length == 0 && block.Kind is BlockKind.Cte or BlockKind.Derived)
            {
                // An open boundary can admit different restrictions for each reference.
                foreach (var (alias, offset) in consumers)
                {
                    var owner = nodes.Specs.Where(s => s.StartOffset <= offset && offset < End(s))
                        .MinBy(s => s.FragmentLength);
                    var local = AccessConditions.Terms(owner?.WhereClause?.SearchCondition)
                        .FirstOrDefault(t => t is BooleanComparisonExpression
                            { FirstExpression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: 2 } }
                            && CanCopy(t, alias, labels, comparer));
                    alternative.ConsumerFilters.Add(local);
                }
            }
            foreach (var (alias, offset) in consumers.Where(_ => filter.Length == 0 || alternative != null))
            {
                var owner = nodes.Specs.Where(s => s.StartOffset <= offset && offset < End(s))
                    .MinBy(s => s.FragmentLength);
                if (owner == null) continue;
                var usage = new TempIndexUsage(alias, comparer, owner.FromClause?.TableReferences is [TableReferenceWithAlias]);
                owner.Accept(usage);
                if (usage.Equalities.Count + usage.Ranges.Count == 0) continue;
                if (keys.Count == 0) reason = "Consumer join or filter";
                keys.AddRange(usage.Equalities);
                keys.AddRange(usage.Ranges.Take(1));
                break;
            }
            if (keys.Count == 0 && block.References > 1 && block.UniqueKey.Count > 0)
            {
                keys.AddRange(block.UniqueKey);
                reason = "Reused output key";
            }
            var index = TempIndexUsage.Eligible(inputBlock.Columns, keys, comparer);
            if (alternative?.Storage == BlockStrategy.Heap)
            {
                index.Clear();
                keys.Clear();
                reason = filter.Length == 0 ? "Heap without index build" : "Filtered during load";
            }
            else if (alternative != null && index.Count == 0)
            {
                index = TempIndexUsage.Eligible(inputBlock.Columns, labels, comparer).Take(1).ToList();
                if (index.Count == 0) return "No eligible temporary index key.";
                reason = "First eligible output key for comparison";
            }
            if (alternative?.Storage == BlockStrategy.Nonclustered)
            {
                if (inputBlock.Columns.Any(c => c.Type is "text" or "ntext" or "image"))
                    return "A legacy LOB cannot be included in a covering index.";
                var rest = labels.Except(index, comparer).Select(Quote).ToArray();
                var include = rest.Length == 0 ? "" : $" INCLUDE ({string.Join(", ", rest)})";
                commands.Add($"CREATE NONCLUSTERED INDEX [IX_sqo_{block.Id}] ON {name} ({string.Join(", ", index.Select(Quote))}){include};");
            }
            else if (index.Count > 0)
                commands.Add($"CREATE CLUSTERED INDEX [CX_sqo_{block.Id}] ON {name} ({string.Join(", ", index.Select(Quote))});");
            else if (keys.Count > 0) reason = "Key type or maximum width unsuitable for clustering";
            steps.Add(new(temp, block.Name, block.References, inputBlock.OutputRows, inputBlock.Pages,
                index.Count == 0 ? "Heap" : string.Join(", ", index), reason));
            return null;
        }
    }

    private static bool CanCopy(BooleanExpression condition, string alias, string[] names, StringComparer comparer)
    {
        foreach (var term in AccessConditions.Terms(condition))
        {
            if (term is not BooleanComparisonExpression
                { FirstExpression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: var parts },
                  SecondExpression: Literal or VariableReference } || parts.Count is not (1 or 2) ||
                parts.Count == 2 && !comparer.Equals(parts[0].Value, alias) ||
                !names.Contains(parts.Last().Value, comparer)) return false;
        }
        return true;
    }

    private static int End(TSqlFragment node) => node.StartOffset + node.FragmentLength;
    private sealed record Edit(int Start, int End, string Text);

    private static bool Valid(string sql, List<TempTableStep> steps)
    {
        using var input = new StringReader(sql);
        if (new TSql170Parser(true).Parse(input, out var errors) is not TSqlScript { Batches: [var batch] } ||
            errors.Count != 0) return false;
        var statements = new Queue<TSqlStatement>(batch.Statements);
        foreach (var step in steps)
        {
            if (!statements.TryDequeue(out var create) || create is not SelectStatement
                { Into.Identifiers: [var target] } || target.Value != step.Table) return false;
            if (statements.TryPeek(out var next) && next is CreateIndexStatement index)
            {
                if (index.OnName.Identifiers.Count != 1 || index.OnName.BaseIdentifier.Value != step.Table) return false;
                statements.Dequeue();
            }
        }
        if (!statements.TryDequeue(out var result) || result is not SelectStatement { Into: null }) return false;
        foreach (var step in steps.AsEnumerable().Reverse())
            if (!statements.TryDequeue(out var drop) || drop is not DropTableStatement
                { Objects: [{ Identifiers: [var target] }] } || target.Value != step.Table) return false;
        return statements.Count == 0;
    }

    private sealed class Nodes : TSqlFragmentVisitor
    {
        public List<QueryDerivedTable> Derived { get; } = [];
        public List<NamedTableReference> Named { get; } = [];
        public List<UnqualifiedJoin> Applies { get; } = [];
        public List<QuerySpecification> Specs { get; } = [];
        public bool HasStar { get; private set; }
        public bool Unsafe { get; private set; }
        public override void Visit(QueryDerivedTable node) => Derived.Add(node);
        public override void Visit(NamedTableReference node)
        {
            Named.Add(node);
            Unsafe |= node.TableHints.Count != 0 || node.TableSampleClause != null || node.TemporalClause != null;
        }
        public override void Visit(UnqualifiedJoin node) => Applies.Add(node);
        public override void Visit(SelectStarExpression node) => HasStar = true;
        public override void Visit(QuerySpecification node)
        {
            Specs.Add(node);
            Unsafe |= node.TopRowFilter != null || node.OffsetClause != null || node.ForClause != null;
        }
        public override void Visit(FunctionCall node) => Unsafe |= node.OverClause != null || node.CallTarget != null ||
            node.FunctionName.Value.ToUpperInvariant() is not ("SUM" or "MIN" or "MAX" or "COUNT" or "COUNT_BIG" or "AVG");
        public override void Visit(NextValueForExpression node) => Unsafe = true;
        public override void Visit(GlobalVariableExpression node) => Unsafe = true;
        public override void Visit(SelectSetVariable node) => Unsafe = true;
        public override void Visit(SchemaObjectFunctionTableReference node) => Unsafe = true;
    }
}
