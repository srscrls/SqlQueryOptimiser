using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Follow each consumer from the root. A temporary producer is charged once,
/// whereas an open CTE is costed in the predicate context of each reference.</summary>
internal sealed class WholeQueryEstimator(ExpandedQuery query, BlockReport report, StringComparer comparer)
{
    private readonly Dictionary<int, QueryBlock> blocks = report.Blocks.ToDictionary(b => b.Id);
    private readonly Dictionary<int, QuerySpecification?> specs = report.Blocks.ToDictionary(b => b.Id, Parse);

    private sealed record Work(double Reads, double Rows, double Cpu, string Path, double Memory = 0)
    {
        public bool OrderedGroup { get; init; }
        public double Cost => Reads + Cpu;
        public Work With(Work other) => new(Reads + other.Reads, Rows, Cpu + other.Cpu,
            Path + " · " + other.Path, Math.Max(Memory, other.Memory));
    }

    private static QuerySpecification? Parse(QueryBlock block)
    {
        using var reader = new StringReader(block.Sql);
        return new TSql170Parser(true).Parse(reader, out _) is TSqlScript
            { Batches: [{ Statements: [SelectStatement { QueryExpression: QuerySpecification spec }] }] }
            ? spec : null;
    }

    public StrategyEstimate Estimate(QueryBlock target, StrategyEstimate option, bool copied) =>
        Estimate(new Dictionary<int, StrategyEstimate> { [target.Id] = option with { CopiedFilter = copied } },
            option with { CopiedFilter = copied });

    public StrategyEstimate Estimate(IReadOnlyDictionary<int, StrategyEstimate> choices, StrategyEstimate option)
    {
        var boundaries = choices.Where(p => p.Value.Strategy != BlockStrategy.Inline).Select(p => p.Key).ToHashSet();
        var builds = new Dictionary<int, Work>();
        double writes = 0, sorting = 0, tempKb = 0;
        var root = Visit(report.Blocks[0], []);
        if (root == null || choices.Any(p => p.Value.Plan != null && !builds.ContainsKey(p.Key)))
            return option with { Explanation = option.Explanation + " Whole-query cost unavailable for this shape or metadata." };
        var total = builds.Values.Aggregate(root, (current, load) => current.With(load));
        return option with { Reads = total.Reads, Writes = writes, CpuWork = total.Cpu,
            EstimatedCpuMs = (total.Cpu + sorting) * query.Cpu.MillisecondsPerUnit, TempKb = tempKb,
            SortWork = sorting, MemoryKb = total.Memory, Explanation = option.Explanation + " " + total.Path };

        Work? Visit(QueryBlock block, List<ColumnPredicate> outer)
        {
            var rewrittenApply = block.Kind == BlockKind.Apply && report.RewrittenSql != null;
            if (specs[block.Id] is not { } spec || block.Correlated && !rewrittenApply || spec.TopRowFilter != null ||
                spec.OffsetClause != null || spec.HavingClause != null) return null;
            var fenced = boundaries.Contains(block.Id);
            var choice = choices.GetValueOrDefault(block.Id);
            var stage = choice?.Plan?.Steps.Single();
            var copied = choice?.CopiedFilter == true;
            var incoming = fenced && !copied ? new List<ColumnPredicate>() : outer;
            var filters = block.Inputs.Select(_ => new List<ColumnPredicate>()).ToArray();
            foreach (var filter in incoming)
            {
                var direct = Projection(block, spec, filter.Column);
                if (direct != null && Bind(block, direct) is { } binding)
                    filters[binding.Index].Add(filter with { Column = binding.Name });
            }
            var reader = new PredicateReader(c => Bind(block, c) is { } binding
                ? new(new ReferenceId(binding.Index), binding.Name) : null,
                (id, predicate) => filters[id.Value].Add(predicate), query.Parameters);
            foreach (var term in AccessConditions.Terms(spec.WhereClause?.SearchCondition))
            {
                if (rewrittenApply && term is BooleanComparisonExpression
                    { FirstExpression: ColumnReferenceExpression l, SecondExpression: ColumnReferenceExpression r }
                    && (Bind(block, l) == null || Bind(block, r) == null)) continue;
                reader.Read(term);
            }

            var parts = new List<Work>();
            for (var i = 0; i < block.Inputs.Count; i++)
            {
                var input = block.Inputs[i];
                var part = input.BlockId is int id ? Visit(blocks[id], filters[i])
                    : Access(input, spec, filters[i], block.Inputs.Count == 1);
                if (part == null) return null;
                parts.Add(part);
            }
            Work result = parts.Count == 0 ? new(0, 1, 0, "Constant") : parts[0];
            for (var i = 1; i < parts.Count; i++)
            {
                var right = parts[i];
                var smaller = Math.Min(result.Rows, right.Rows);
                var larger = Math.Max(result.Rows, right.Rows);
                var hash = result.With(right);
                var best = hash with { Rows = block.InputRows ?? larger,
                    Cpu = hash.Cpu + query.Cpu.Hash(smaller, larger),
                    Memory = Math.Max(hash.Memory, smaller * (block.RowBytes ?? 32) / 1024),
                    Path = hash.Path + " (hash)" };
                if (parts.Count == 2 && spec.FromClause?.TableReferences is [QualifiedJoin
                    { QualifiedJoinType: QualifiedJoinType.Inner, SearchCondition: BooleanComparisonExpression
                    { ComparisonType: BooleanComparisonType.Equals, FirstExpression: ColumnReferenceExpression a,
                        SecondExpression: ColumnReferenceExpression b } }] &&
                    Bind(block, a) is { } x && Bind(block, b) is { } y && x.Index != y.Index)
                {
                    // Each unique inner key can match at most one row per driver row.
                    // Carry that bound into downstream loads, even when the hash join wins.
                    if (Unique(block.Inputs[x.Index], x.Name))
                        best = best with { Rows = Math.Min(best.Rows, parts[y.Index].Rows) };
                    if (Unique(block.Inputs[y.Index], y.Name))
                        best = best with { Rows = Math.Min(best.Rows, parts[x.Index].Rows) };
                    TryLoops(x.Index, y.Index, y.Name);
                    TryLoops(y.Index, x.Index, x.Name);
                }
                result = best;

                void TryLoops(int driver, int inner, string key)
                {
                    if (filters[inner].Count > 0) return;
                    var left = parts[driver];
                    var seek = Probe(block.Inputs[inner], key, left.Rows, boundaries);
                    if (seek == null) return;
                    var loops = left.With(seek);
                    loops = loops with { Rows = seek.Rows, Cpu = loops.Cpu + query.Cpu.Loop(left.Rows, seek.Rows),
                        Path = loops.Path + " (loops)" };
                    if (loops.Cost < best.Cost) best = loops;
                }
            }
            foreach (var child in report.Blocks.Where(b => b.ParentId == block.Id &&
                b.Kind is BlockKind.Scalar or BlockKind.Exists or BlockKind.In))
            {
                var cost = Visit(child, []);
                if (cost == null) return null;
                result = result.With(cost);
            }
            if (spec.GroupByClause != null || spec.UniqueRowFilter == UniqueRowFilter.Distinct)
            {
                var ordered = parts.Count == 1 && result.OrderedGroup && spec.GroupByClause != null;
                var groups = Math.Min(result.Rows, block.OutputRows ?? result.Rows);
                result = result with { Rows = groups, Cpu = result.Cpu + query.Cpu.Aggregate(result.Rows, ordered),
                    Memory = ordered ? result.Memory : Math.Max(result.Memory, groups * (block.RowBytes ?? 32) / 1024),
                    OrderedGroup = false, Path = result.Path + (ordered ? " (stream aggregate)" : " (hash aggregate)") };
            }
            else if (block.Explanation.Contains("Scalar aggregate"))
                result = result with { Rows = 1, Cpu = result.Cpu + query.Cpu.Aggregate(result.Rows, true) };

            if (spec.OrderByClause != null)
            {
                sorting += query.Cpu.Sort(result.Rows);
                result = result with { Memory = Math.Max(result.Memory, result.Rows * (block.RowBytes ?? 32) / 1024) };
            }
            if (!fenced) return result;
            var returned = result.Rows;
            if (!copied && outer.Count > 0)
            {
                // The filter above the boundary can still reduce the driving rows of a later join.
                var mapped = outer.Select(f => Projection(block, spec, f.Column) is { } direct
                    ? f with { Column = direct.MultiPartIdentifier.Identifiers.Last().Value } : f).ToList();
                if (block.Inputs is [var only] && Access(only, spec, mapped, true) is { } filtered)
                    returned = Math.Min(returned, filtered.Rows);
                result = result with { Cpu = result.Cpu + result.Rows * outer.Count / 2048 };
            }
            if (stage == null) return result with { Rows = returned };
            var keys = stage.IndexKeys.Split(", ");
            var bytes = block.Columns.Where(c => keys.Contains(c.Name, comparer)).Sum(c => c.Bytes ?? 8);
            if (TempStorage.Estimate(BlockEstimates.Ceiling(result.Rows), block.RowBytes, bytes, choice!.Strategy)
                is not { } storage) return null;
            if (!builds.ContainsKey(block.Id))
            {
                var indexed = choice.Strategy != BlockStrategy.Heap;
                writes += storage.Writes;
                tempKb += storage.PeakKb;
                if (indexed) sorting += query.Cpu.Sort(result.Rows);
                builds[block.Id] = result with { Reads = result.Reads + storage.BuildReads,
                    Cpu = result.Cpu + query.Cpu.Insert(result.Rows, false) +
                        (indexed ? query.Cpu.Insert(result.Rows, true) : 0),
                    Memory = Math.Max(result.Memory, indexed ? storage.LeafPages * 8d : 0),
                    Path = $"Load {stage.Table} ({storage.HeapPages} heap, {storage.BranchPages} branch, {storage.AllocationPages} allocation pages) from {result.Path}" };
            }
            var seek = storage.Depth > 0 && outer.Any(f => f.Kind == PredicateKind.Equality &&
                comparer.Equals(f.Column, keys[0])) && storage.Depth < storage.ScanReads;
            var reads = seek ? Math.Min(storage.ScanReads, storage.Depth +
                Math.Ceiling(storage.LeafPages * returned / Math.Max(1, result.Rows))) : storage.ScanReads;
            return new(reads, returned, query.Cpu.Access(seek ? returned : result.Rows, outer.Count, seek),
                $"{stage.Table} {(seek ? "seek" : "scan")}");
        }
    }

    private bool Unique(BlockInput input, string key)
    {
        if (input.BlockId is int child)
            return blocks[child].UniqueKey is [var column] && comparer.Equals(column, key);
        return input.Reference is { } reference && query.ResolvedObjects[reference].Indexes.Any(i =>
            i.Eligible && i.FilterPredicate == null && i.IsUnique && i.OrderedKeys is [var first] &&
            comparer.Equals(first.Column, key));
    }

    private (int Index, string Name)? Bind(QueryBlock block, ColumnReferenceExpression column)
    {
        if (column.MultiPartIdentifier?.Identifiers is not { Count: > 0 } ids) return null;
        var name = ids.Last().Value;
        var matches = block.Inputs.Select((input, i) => (input, i)).Where(pair =>
            ids.Count > 1 ? comparer.Equals(pair.input.Alias, ids[^2].Value) :
            pair.input.BlockId is int child ? blocks[child].Columns.Any(c => comparer.Equals(c.Name, name)) :
            pair.input.Reference is { } id && query.ResolvedObjects[id].Columns.Any(c => comparer.Equals(c.Name, name)))
            .Take(2).ToArray();
        return matches.Length == 1 ? (matches[0].i, name) : null;
    }

    private ColumnReferenceExpression? Projection(QueryBlock block, QuerySpecification spec, string output)
    {
        var i = block.Columns.ToList().FindIndex(c => comparer.Equals(c.Name, output));
        if (i < 0 || spec.SelectElements.Count != block.Columns.Count ||
            spec.SelectElements[i] is not SelectScalarExpression { Expression: ColumnReferenceExpression direct }) return null;
        if (spec.GroupByClause != null && !block.UniqueKey.Contains(output, comparer)) return null;
        return direct;
    }

    private Work? Access(BlockInput input, QuerySpecification spec, List<ColumnPredicate> filters, bool single)
    {
        if (input.Reference is not { } id || query.ResolvedObjects[id] is not { Kind: ObjectKind.Table } table) return null;
        var required = Columns(spec, table, single ? null : input.Alias);
        var estimate = new FilterCostEstimator(new IndexAnalyser()).Estimate(table, new(id, required, []), filters);
        var path = estimate.Paths.FirstOrDefault(p => p.Pages != null);
        var rows = estimate.OutputRows ?? estimate.TableRows;
        if (rows == null) return null;
        var read = path?.RowsRead ?? estimate.TableRows ?? rows.Value;
        double? pages = (double?)path?.Pages;
        if (pages == null)
        {
            var widths = table.Columns.Select(c => new BlockColumn(c.Name, c.SqlType,
                c.AverageBytes is double mean ? (int)Math.Ceiling(mean) :
                IndexSizeEstimator.MaxBytes(c) is > 0 and var width ? width : null, c.IsNullable, [])).ToArray();
            pages = BlockEstimates.Pages(estimate.TableRows, BlockEstimates.Width(widths));
        }
        if (pages == null) return null;
        var ordered = spec.GroupByClause?.GroupingSpecifications is
            [ExpressionGroupingSpecification { Expression: ColumnReferenceExpression key }] &&
            table.Indexes.FirstOrDefault(i => i.Name == path?.Index)?.OrderedKeys.FirstOrDefault() is { } first &&
            comparer.Equals(first.Column, key.MultiPartIdentifier.Identifiers.Last().Value);
        return new Work(pages.Value, rows.Value, query.Cpu.Access(read, filters.Count, path?.Seek == true),
            $"{table.Name.Name} {path?.Access ?? "scan"} {path?.Index} ({pages:N1} pages)") { OrderedGroup = ordered };
    }

    private Work? Probe(BlockInput input, string key, double probes, HashSet<int> boundaries)
    {
        if (input.BlockId is not int id || boundaries.Contains(id) || specs[id] is not { } spec ||
            spec.WhereClause != null || spec.GroupByClause?.GroupingSpecifications.Count > 1 ||
            blocks[id].Inputs is not [var source] || source.Reference is not { } reference ||
            Projection(blocks[id], spec, key)?.MultiPartIdentifier?.Identifiers.Last().Value is not string column)
            return null;
        var table = query.ResolvedObjects[reference];
        var required = Columns(spec, table, null);
        Work? best = null;
        foreach (var index in table.Indexes.Where(i => i.Eligible && i.FilterPredicate == null &&
            i.OrderedKeys.Count > 0 && comparer.Equals(i.OrderedKeys[0].Column, column) && i.Depth > 0 &&
            CoveringIndexes.Missing(table, i, required, comparer).Length == 0))
        {
            var perKey = index.IsUnique && index.OrderedKeys.Count == 1 ? 1 : index.AverageRowsPerLeadingValue;
            if (perKey == null || table.ApproximateTableRows is not > 0 || index.LeafPages == null) continue;
            var visited = probes * perKey.Value;
            var pages = probes * (index.Depth!.Value + perKey.Value * index.LeafPages.Value / table.ApproximateTableRows.Value);
            var grouped = spec.GroupByClause != null;
            var candidate = new Work(pages, grouped ? probes : visited, query.Cpu.Access(visited, 0, true) +
                (grouped ? query.Cpu.Aggregate(visited, true) : 0), $"{index.Name} seek × {probes:N0}");
            if (best == null || candidate.Cost < best.Cost) best = candidate;
        }
        return best;
    }

    private RequiredColumn[] Columns(QuerySpecification spec, ObjectMetadata table, string? alias)
    {
        var visitor = new Usage(alias, comparer);
        spec.Accept(visitor);
        return table.Columns.Where(c => visitor.All || visitor.Names.Contains(c.Name, comparer))
            .Select(c => new RequiredColumn(c.Name, new HashSet<ColumnUse> { ColumnUse.Projection })).ToArray();
    }

    private sealed class Usage(string? alias, StringComparer comparer) : TSqlFragmentVisitor
    {
        public bool All { get; private set; }
        public List<string> Names { get; } = [];
        public override void Visit(SelectStarExpression node) => All = true;
        public override void ExplicitVisit(ScalarSubquery node) { }
        public override void ExplicitVisit(QueryDerivedTable node) { }
        public override void Visit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers is { Count: > 0 } parts &&
                (alias == null || parts.Count == 1 || comparer.Equals(parts[^2].Value, alias)))
                Names.Add(parts.Last().Value);
        }
    }
}
