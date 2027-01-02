namespace SqlQueryOptimiser.Core.Analysis;

public interface IIndexSizeEstimator
{
    IndexSize? Estimate(ObjectMetadata table, IndexMetadata index);
}
