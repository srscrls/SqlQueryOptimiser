namespace SqlQueryOptimiser.Core.Analysis;

public interface IFilteredIndexSampler
{
    Task<long?> CountAsync(ObjectMetadata table, IReadOnlyList<LiteralFilter> terms, CancellationToken token);
}
