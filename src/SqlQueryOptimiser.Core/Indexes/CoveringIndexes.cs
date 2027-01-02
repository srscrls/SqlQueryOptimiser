namespace SqlQueryOptimiser.Core.Analysis;

public static class CoveringIndexes
{
    public static string[] Find(ObjectMetadata table, IReadOnlyList<RequiredColumn> columns, StringComparer comparer)
    {
        if (columns.Count == 0) return [];
        return table.Indexes.Where(i => i.Eligible &&
                i.TypeDescription is "CLUSTERED" or "NONCLUSTERED" &&
                Missing(table, i, columns, comparer).Length == 0)
            .Select(i => i.Name).ToArray();
    }

    public static string[] Missing(ObjectMetadata table, IndexMetadata index,
        IReadOnlyList<RequiredColumn> columns, StringComparer comparer)
    {
        if (index.TypeDescription == "CLUSTERED") return [];
        var available = index.OrderedKeys.Select(k => k.Column).ToHashSet(comparer);
        available.UnionWith(index.IncludedColumns);
        var clustered = table.Indexes.FirstOrDefault(i => !i.IsDisabled && i.TypeDescription == "CLUSTERED");
        if (clustered != null) available.UnionWith(clustered.OrderedKeys.Select(k => k.Column));
        return columns.Where(c => !available.Contains(c.Name) &&
            !(c.Uses.SetEquals([ColumnUse.Filter]) && index.MatchedFilter.Any(f => f.Column == c.Name && f.Operator == "="))).Select(c => c.Name).ToArray();
    }
}
