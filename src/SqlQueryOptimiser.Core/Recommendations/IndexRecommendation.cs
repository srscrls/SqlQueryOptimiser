namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexRecommendation(ObjectName Table, IndexMetadata Index, IndexSize Size,
    string Purpose, IReadOnlyList<string> Overlaps);
