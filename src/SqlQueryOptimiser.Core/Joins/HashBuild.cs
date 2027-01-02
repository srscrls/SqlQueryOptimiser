namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Comparative in-memory hash footprint for a serial left-deep plan.</summary>
public sealed record HashBuild(double Rows, int PayloadBytes)
{
    public const int EntryOverhead = 16;
    public const int BucketBytes = 8;
    public const int FixedBytes = 8192;
    public double Bytes => Rows <= 0 ? 0 : FixedBytes + Math.Ceiling(Rows) * (PayloadBytes + EntryOverhead + BucketBytes);
    public double KiB => Bytes / 1024;

    // Retain projected columns and the keys needed for this and later joins.
    internal static int Width(DependencyAnalysis analysis, IReadOnlySet<ReferenceId> joined)
    {
        var keys = new HashSet<(ReferenceId, string)>();
        foreach (var join in analysis.Conditions)
        {
            if (join.Source is not { } source || joined.Contains(source) == joined.Contains(join.Target)) continue;
            foreach (var name in join.SourceColumns ?? []) keys.Add((source, name));
            foreach (var predicate in join.Predicates) keys.Add((join.Target, predicate.Column));
        }
        var width = 0;
        foreach (var dependency in analysis.Dependencies.Where(d => joined.Contains(d.Reference)))
        {
            var table = analysis.Query.ResolvedObjects[dependency.Reference];
            foreach (var column in dependency.Columns)
            {
                if (!keys.Contains((dependency.Reference, column.Name)) &&
                    !column.Uses.Any(u => u is not (ColumnUse.Filter or ColumnUse.Join))) continue;
                var metadata = table.Columns.FirstOrDefault(c => c.Name == column.Name);
                width += metadata?.MaxBytes switch
                {
                    > 0 and var bytes => bytes,
                    -1 => 24,
                    _ => metadata?.SqlType.ToLowerInvariant() switch
                    {
                        "int" or "real" or "smalldatetime" => 4,
                        "tinyint" or "bit" => 1,
                        "smallint" => 2,
                        "uniqueidentifier" => 16,
                        _ => 8
                    }
                };
            }
        }
        return width;
    }
}
