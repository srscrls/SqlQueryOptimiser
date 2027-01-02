namespace SqlQueryOptimiser.Core.Analysis;

public sealed record QueryComparison(QueryMeasurement Original, QueryMeasurement Optimised);
