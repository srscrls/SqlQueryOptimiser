namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Bound keys from one SELECT scope. An expression may require a final sort even with ordered input.</summary>
public sealed record OrderRequirement(ReferenceId Reference, string[] Fixed, string[] Groups,
    IndexKey[] Order, bool ExpressionSort)
{
    public bool Grouped => Groups.Length > 0;
    public bool Sorted => Order.Length > 0 || ExpressionSort;
    public string Purpose => Grouped && Sorted ? "GROUP BY + ORDER BY" : Grouped ? "GROUP BY" : "ORDER BY";

    public IndexKey[] SuggestedKeys()
    {
        var keys = Fixed.Select(k => new IndexKey(k)).ToList();
        if (!ExpressionSort)
            keys.AddRange(Order.Where(k => !Fixed.Contains(k.Column) && (!Grouped || Groups.Contains(k.Column))));
        foreach (var column in Groups)
            if (keys.All(k => k.Column != column)) keys.Add(new(column));
        return keys.ToArray();
    }

    public (bool GroupedInput, string? Direction) Match(IndexMetadata index, ObjectMetadata? table = null)
    {
        IEnumerable<IndexKey> physical = index.OrderedKeys;
        // Nonunique nonclustered indexes use missing clustered key columns as tie breakers.
        if (!index.IsUnique && index.TypeDescription == "NONCLUSTERED" &&
            table?.Indexes.FirstOrDefault(i => !i.IsDisabled && i.TypeDescription == "CLUSTERED") is { } clustered)
            physical = physical.Concat(clustered.OrderedKeys.Where(k => index.OrderedKeys.All(c => c.Column != k.Column)));
        var keys = physical.Where(k => !Fixed.Contains(k.Column)).ToArray();
        var groups = Groups.Except(Fixed).ToHashSet();
        var grouped = Grouped && groups.SetEquals(keys.Take(groups.Count).Select(k => k.Column));
        var order = Order.Where(k => !Fixed.Contains(k.Column)).ToArray();
        if (!Sorted || ExpressionSort || Grouped && !grouped || order.Length > keys.Length)
            return (grouped, null);
        if (order.Length == 0) return (grouped, "Constant");
        var reverse = keys[0].Descending != order[0].Descending;
        for (int i = 0; i < order.Length; i++)
            if (keys[i].Column != order[i].Column || (keys[i].Descending != order[i].Descending) != reverse)
                return (grouped, null);
        return (grouped, reverse ? "Backward" : "Forward");
    }
}
