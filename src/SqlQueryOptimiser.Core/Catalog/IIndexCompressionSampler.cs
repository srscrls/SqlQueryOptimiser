namespace SqlQueryOptimiser.Core.Analysis;

public interface IIndexCompressionSampler
{
    Task<CompressionSample?> MeasureAsync(ObjectMetadata table, IndexMetadata index, CancellationToken token);
}
