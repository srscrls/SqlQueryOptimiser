namespace SqlQueryOptimiser.Core.Analysis;

public sealed class IndexRecommender(IIndexSizeEstimator sizing, IndexCompression compression = IndexCompression.None) : IIndexRecommender
{
    public IReadOnlyList<IndexRecommendation> Suggest(DependencyAnalysis analysis)
    {
        var result = new List<IndexRecommendation>();
        var tables = analysis.Query.ResolvedObjects;
        foreach (var dependency in analysis.Dependencies)
        {
            var table = tables[dependency.Reference];
            if (table.Kind != ObjectKind.Table || table.ApproximateTableRows is not > 0 ||
                table.Indexes.Any(i => i.TypeDescription.Contains("COLUMNSTORE") ||
                    i.TypeDescription == "CLUSTERED" && i.IsDisabled)) continue;
            var columns = table.Columns.ToDictionary(c => c.Name);
            var required = dependency.Columns.Select(c => c.Name).Distinct().ToArray();
            if (required.Length == 0 || required.Any(k => !columns.ContainsKey(k))) continue;
            var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED");
            var implicitKeys = clustered?.OrderedKeys.Select(k => k.Column).ToArray() ?? [];
            var conditions = analysis.Conditions.Where(c => c.Target == dependency.Reference).ToArray();
            var predicates = conditions.SelectMany(c => c.Predicates).ToArray();
            string[] Keys(params PredicateKind[] kinds) => predicates.Where(p => kinds.Contains(p.Kind))
                .Select(p => p.Column).Distinct().Where(CanKey).ToArray();
            bool CanKey(string name) => columns.TryGetValue(name, out var col) &&
                IndexSizeEstimator.MaxBytes(col) is > 0 and <= 1700 && col.SqlType is not ("text" or "ntext" or "image" or "xml");
            var equalities = Keys(PredicateKind.Equality, PredicateKind.InList);
            var ranges = Keys(PredicateKind.Range);
            var joins = Keys(PredicateKind.Join);
            var group = dependency.Columns.Where(c => c.Uses.Contains(ColumnUse.Grouping) ||
                c.Uses.Contains(ColumnUse.Ordering)).Select(c => c.Name).Where(CanKey);
            var search = equalities.Concat(ranges.Take(1)).ToArray();
            var order = analysis.Ordering?.Reference == dependency.Reference ? analysis.Ordering : null;
            var orderedKeys = order?.SuggestedKeys() ?? [];
            // A nonunique index can already satisfy the suffix through its clustered row locator.
            bool CoversSequence(IndexMetadata index) => order != null && index.Eligible &&
                index.TypeDescription is "CLUSTERED" or "NONCLUSTERED" &&
                index.OrderedKeys.Take(order.Fixed.Length).Select(k => k.Column).ToHashSet().SetEquals(order.Fixed) &&
                (!order.Grouped || order.Match(index, table).GroupedInput) &&
                (!order.Sorted || order.ExpressionSort || order.Match(index, table).Direction != null) &&
                CoveringIndexes.Missing(table, index, dependency.Columns, StringComparer.Ordinal).Length == 0;
            if (order != null && orderedKeys.Length > order.Fixed.Length && orderedKeys.All(k => CanKey(k.Column)) &&
                !table.Indexes.Any(CoversSequence))
                Offer(orderedKeys.Select(k => k.Column), order.Purpose, sequence: orderedKeys);
            if (search.Length > 0) Offer(search, "Filter");
            foreach (var condition in conditions.Where(c => c.Join != null))
                Offer(condition.Predicates.Select(p => p.Column).Where(CanKey), "Join");
            foreach (var alternative in conditions.SelectMany(c => c.Alternatives))
                Offer(alternative.Select(p => p.Column).Where(CanKey), "OR branch");
            if (joins.Length > 0 && search.Length > 0)
                Offer(equalities.Concat(joins).Concat(ranges.Take(1)), "Filter and join");
            if (joins.Length == 0 && search.Length == 0 && orderedKeys.Length == 0)
                Offer(group.Concat(required.Where(CanKey).OrderBy(k => IndexSizeEstimator.MaxBytes(columns[k]))).Take(1), "Scan");

            // The binding stage proves each conjunct for this occurrence. Parameters stay outside WHERE.
            var literalConditions = conditions.Where(c => c.LiteralFilter is { } f &&
                CanKey(f.Column) && !columns[f.Column].IsComputed && f.Operator != "<>").ToArray();
            var filters = literalConditions.Select(c => c.LiteralFilter!).Distinct().ToArray();
            if (filters.Length > 0)
            {
                var remaining = equalities.Concat(joins).Concat(ranges.Take(1))
                    .Except(filters.Select(f => f.Column)).ToArray();
                var rows = new FilterCostEstimator(new IndexAnalyser()).Estimate(table, dependency,
                    literalConditions.SelectMany(c => c.Predicates).ToArray()).OutputRows;
                if (rows == null || rows > 0 && rows < table.ApproximateTableRows)
                    Offer(remaining.Length == 0 ? [filters[0].Column] : remaining, "Filtered", filters, rows);
            }

            void Offer(IEnumerable<string> names, string purpose, LiteralFilter[]? terms = null, long? subset = null, IndexKey[]? sequence = null)
            {
                var constraints = terms ?? [];
                var filterSql = terms == null ? null : string.Join(" AND ", terms.Select(f => f.Sql));
                var keys = names.Distinct().ToArray();
                if (keys.Length is 0 or > 32 || keys.Sum(k => IndexSizeEstimator.MaxBytes(columns[k])) > 1700) return;
                var includes = required.Except(keys).Except(implicitKeys).Where(k =>
                    !constraints.Any(f => f.Operator == "=" && f.Column == k) ||
                    !dependency.Columns.Single(c => c.Name == k).Uses.SetEquals([ColumnUse.Filter])).ToArray();
                if (includes.Length + keys.Length <= 1023 &&
                    !includes.Any(k => columns[k].SqlType is "text" or "ntext" or "image"))
                    Add(includes, purpose + " · covering");
                if (terms == null && sequence == null && includes.Length > 0 && purpose != "Scan") Add([], purpose + " · narrow");

                void Add(string[] included, string reason)
                {
                    var existing = table.Indexes.Where(i => i.Eligible &&
                        i.TypeDescription is "CLUSTERED" or "NONCLUSTERED").ToArray();
                    var proposed = result.Where(r => r.Table == table.Name).Select(r => r.Index);
                    bool Compatible(IndexMetadata i)
                    {
                        if (sequence == null || order == null) return true;
                        var match = order.Match(i, table);
                        return (!order.Grouped || match.GroupedInput) &&
                            (!order.Sorted || order.ExpressionSort || match.Direction != null);
                    }
                    bool SameKeys(IndexMetadata i) => Compatible(i) && (i.OrderedKeys.Select(k => k.Column).SequenceEqual(keys)
                        || sequence != null && i.OrderedKeys.Select(k => k.Column).SequenceEqual(keys.Except(implicitKeys))
                            && i.OrderedKeys.Select(k => k.Column).Take(order!.Fixed.Length).SequenceEqual(order.Fixed));
                    bool SameFilter(IndexMetadata i) => terms == null ? i.FilterPredicate == null :
                        i.MatchedFilter.ToHashSet().SetEquals(constraints);
                    if (existing.Concat(proposed).Any(i => SameFilter(i) && i.TypeDescription == "NONCLUSTERED" && SameKeys(i) &&
                        i.IncludedColumns.Except(implicitKeys).ToHashSet().SetEquals(included))) return;

                    var name = "IX_Suggested_" + table.Name.Name + "_" + string.Join("_", keys) + (terms == null ? "" : "_Filtered");
                    name = name[..Math.Min(116, name.Length)];
                    var taken = table.Indexes.Concat(proposed).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var stem = name;
                    for (var n = 2; taken.Contains(name); n++) name = stem + "_" + n;
                    var related = existing.Where(i => i.OrderedKeys.FirstOrDefault()?.Column == keys[0]).ToArray();
                    var stats = related.Where(i => i.FilterPredicate == null).OrderByDescending(i => i.Histogram.Count).ThenByDescending(i => i.AverageRowsPerLeadingValue != null).FirstOrDefault();
                    var index = new IndexMetadata(name, "NONCLUSTERED", false,
                        sequence ?? keys.Select(k => new IndexKey(k)).ToArray(), included, filterSql, false, subset ?? table.ApproximateTableRows,
                        AverageRowsPerLeadingValue: stats?.AverageRowsPerLeadingValue)
                    {
                        MatchedFilter = constraints,
                        FilterRowsUnknown = terms != null && subset == null,
                        Compression = compression,
                        Histogram = stats?.Histogram ?? []
                    };
                    if (sizing.Estimate(table, index) is not { } size) return;
                    // A wider key with the same usable prefix may already provide a cheaper covering path.
                    if (compression == IndexCompression.None && related.Any(i => SameFilter(i) && Compatible(i) && i.OrderedKeys.Take(keys.Length).Select(k => k.Column).SequenceEqual(keys)
                        && i.LeafPages <= size.Leaves && i.Depth <= size.Depth &&
                        (included.Length == 0 || CoveringIndexes.Missing(table, i, dependency.Columns, StringComparer.Ordinal).Length == 0)))
                        return;
                    result.Add(new(table.Name, index with { LeafPages = size.Leaves, Depth = size.Depth },
                        size, reason, related.Select(i => i.Name).ToArray()));
                }
            }
        }
        return result;
    }
}
