using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record StatisticsContext(ObjectMetadata Table, IndexMetadata Index, SeekAssessment? Seek = null,
    IndexCost? Cost = null, FilterEstimate? Filters = null, AccessCondition? Join = null,
    bool Lookup = false, double? OutputPerSource = null, JoinStep? Step = null);

public sealed record HistogramRow(int Number, HistogramStep Step, bool Matched);

public sealed class StatisticsViewModel
{
    public string Title { get; }
    public string Overview { get; }
    public string Sampling { get; }
    public string Density { get; }
    public string RowCalculation { get; }
    public string PageCalculation { get; }
    public IReadOnlyList<HistogramRow> Histogram { get; }
    public string HistogramCaption => Histogram.Count == 0 ? "No histogram available for this index."
        : $"{Histogram.Count} steps   •   Highlighted rows contain predicate boundaries or point values.";

    private static string N(double? value) => value?.ToString("#,0.###") ?? "—";

    public StatisticsViewModel(StatisticsContext context)
    {
        var table = context.Table;
        var index = context.Index;
        var seek = context.Seek;
        var cost = context.Cost;
        var step = context.Step;
        seek = cost?.Assessment ?? seek;
        var stats = index.Statistics;
        Title = string.Join(".", new[] { table.Name.Schema, table.Name.Name }.OfType<string>()) + $"   /   {index.Name}";
        Overview = $"Leading key   {index.OrderedKeys.FirstOrDefault()?.Column ?? "—"}     •     Unique   {(index.IsUnique ? "Yes" : "No")}     •     Table rows   {N(table.ApproximateTableRows)}     •     Index rows   {N(index.ApproximateRows)}     •     Compression   {index.Compression.ToString().ToUpperInvariant()}";
        if (index.CompressionSample is { } sample)
            Overview += $"   •   Sample leaf width   {N(sample.LeafBytes)} B over {sample.Rows:N0} rows";
        else if (index.TypeDescription == "NONCLUSTERED" && index.Compression != IndexCompression.None)
            Overview += "   •   No compression sample. Theoretical widths use the uncompressed model.";
        Sampling = stats == null ? "Statistics properties unavailable." :
            $"Updated   {stats.Updated?.ToString("g") ?? "—"}     •     Sampled   {N(stats.Sampled)} of {N(stats.Rows)} rows ({N(stats.SamplePercent)}%)     •     Modifications   {N(stats.Modifications)}";
        Histogram = index.Histogram.Select((h, i) => new HistogramRow(i + 1, h, seek?.MatchingSteps.Contains(h) == true)).ToArray();
        Density = ExplainDensity(index);
        if (index.IsDisabled || cost == null && (seek == null || seek.Potential == SeekPotential.Unknown))
        {
            RowCalculation = seek?.Reason ?? "No applicable access estimate.";
            PageCalculation = "Estimated logical pages   —";
            return;
        }
        var scan = cost != null ? !cost.Seek : seek?.Potential == SeekPotential.No;
        var rows = cost != null ? cost.RowsRead : context.Join != null
            ? step?.Calculation?.RowsPerProbe ?? JoinEstimator.RowsRead(index, context.Join)
            : scan ? index.ApproximateRows : (double?)seek?.EstimatedRows;
        RowCalculation = ExplainRows(context, seek, scan, rows);
        PageCalculation = ExplainPages(context, seek, scan, rows);
    }

    private static string ExplainDensity(IndexMetadata index)
    {
        var nonNull = index.Histogram.Where(h => h.High != null).ToArray();
        var distinct = nonNull.Sum(h => h.Distinct + (h.Equal > 0 ? 1 : 0));
        var population = nonNull.Sum(h => h.Range + h.Equal);
        return $"""
            Leading-key density derived from non-null histogram steps

            Estimated distinct values = distinct range values + populated boundaries = {N(distinct)}
            Estimated non-null rows = sum of RANGE_ROWS and EQ_ROWS = {N(population)}
            Density = 1 / distinct values = {(distinct > 0 ? (1 / distinct).ToString("G6") : "—")}
            Average rows per value = {N(population)} / {N(distinct)} = {N(index.AverageRowsPerLeadingValue)}

            This estimate covers only the first key. It does not include multi-column density vectors.
            """;
    }

    private static string ExplainRows(StatisticsContext context, SeekAssessment? seek, bool scan, double? rows)
    {
        var (_, index, _, _, filters, join, _, output, step) = context;
        var calculation = step?.Calculation;
        var source = scan ? "Scan visits all index rows before residual predicates."
            : calculation?.ParameterName is string parameter ? $"Source parameter {parameter} uses the target histogram frequency."
            : calculation?.Literal is string literal ? $"Source literal {literal} uses the target histogram frequency."
            : join != null ? JoinSource(index, seek)
            : seek?.UniquePoint == true ? "Equality on the complete unique key matches at most one row."
            : seek?.EstimateDetail ?? "No leading-key row estimate available.";
        var points = seek?.PointRows == null ? "" : $"\nPoint frequencies   {string.Join(" + ", seek.PointRows.Select(x => N(x)))}";
        var explanation = $"{join?.Sql ?? seek?.Reason ?? index.Name}\n\n{source}{points}\nEstimated rows read{(join == null ? "" : " per probe")}   {N(rows)}";
        if (join != null && calculation == null)
            explanation += $"\n\nEstimated output per source row   {N(output)}\nFor known frequencies, divide target rows by the larger distinct key count. Outer joins preserve at least one row.";
        if (filters?.PredicateRows.Count > 0)
        {
            var terms = filters.PredicateRows.Select(p => $"{p.Key}   {N(p.Value)} / {N(filters.TableRows)}");
            explanation += $"\n\nColumn estimates\n{string.Join("\n", terms)}\n\nIndependent AND selectivities multiply. OR branches use one minus the product of non-match probabilities. Unique equality caps output at one.\nEstimated table output   {N(filters.OutputRows)}";
        }
        if (calculation != null)
        {
            explanation += $"\n\nJoin output   {N(calculation.SourceRows)} source rows × {N(calculation.TargetRows)} target rows × {calculation.Selectivity:G6} selectivity";
            if (calculation.Outer) explanation += "\nPreserve at least the source row count.";
            if (calculation.RowsPerProbe != null)
                explanation += $"\nRows read   {N(calculation.SourceRows)} probes × {N(calculation.RowsPerProbe)} rows";
        }
        if (step != null)
        {
            explanation += $"\n\nPlan step {step.Number}   {step.Algorithm}\nTotal rows read   {N(step.RowsRead)}     Output   {N(step.OutputRows)}";
            if (step.Build is { } build)
                explanation += $"\nHash build   {N(build.Rows)} rows × ({build.PayloadBytes} payload + {HashBuild.EntryOverhead} entry + {HashBuild.BucketBytes} bucket bytes) + {HashBuild.FixedBytes} fixed bytes ≈ {N(build.KiB)} KiB";
        }
        return explanation;
    }

    private static string ExplainPages(StatisticsContext context, SeekAssessment? seek, bool scan, double? rows)
    {
        var (table, index, _, cost, _, join, lookup, _, step) = context;
        var calculation = step?.Calculation;
        var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && !i.IsDisabled);
        var depth = clustered == null ? 1 : clustered.Depth;
        var total = index.FilterPredicate != null ? index.ApproximateRows : table.ApproximateTableRows ?? index.ApproximateRows;
        var probes = cost?.Probes ?? seek?.ProbeCount ?? 1;
        var descents = scan ? 0 : (index.Depth - 1d) * probes;
        var lookupRows = cost != null ? cost.LookupRows : lookup ? rows : 0;
        var lookupPages = cost != null ? (double?)cost.LookupPages : lookupRows == 0 ? 0 : lookupRows * depth;
        var indexPages = cost != null ? cost.IndexPages : scan ? index.LeafPages :
            probes == 1 ? JoinEstimator.SeekPages(index, total, rows, false, clustered) :
            seek?.PointRows != null && rows != null && total > 0 && index.LeafPages > 0
                ? descents + LookupCost.RangePages(Math.Clamp((long)rows, 1, total.Value), total.Value, index.LeafPages.Value, seek.PointRows)
                : null;
        var leaves = scan ? $"Full scan   {N(index.LeafPages)} leaf pages"
            : $"Descent   {probes} × (depth {N(index.Depth)} − 1) = {N(descents)}\nLeaf visits   ceiling({(probes > 1 ? "rows per point" : N(rows))} × {N(index.LeafPages)} / {N(total)}) per probe, minimum one = {N(indexPages - descents)}";
        var explanation = $"{leaves}\nIndex pages   {N(indexPages)}\nLookup pages   {N(lookupRows)} × {N(depth)} = {N(lookupPages)}\n\nEstimated logical pages{(join == null ? "" : " per probe")}   {N(indexPages + lookupPages)}";
        if (calculation?.RowsPerProbe != null)
            explanation += $"\nRepeated access   {N(calculation.SourceRows)} probes × {N(indexPages + lookupPages)} pages";
        if (step != null) explanation += $"\nTotal step pages   {N(step.Pages)}";
        return explanation;
    }

    private static string JoinSource(IndexMetadata index, SeekAssessment? seek) =>
        index.IsUnique && index.OrderedKeys.All(k => seek?.ForColumn(k.Column) == SeekPotential.Conditional)
            ? "Complete unique join key. At most one row per probe."
            : "Average non-null rows per distinct leading value. See Density for the calculation.";
}
