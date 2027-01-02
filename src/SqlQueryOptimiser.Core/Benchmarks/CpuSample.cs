namespace SqlQueryOptimiser.Core.Analysis;

public sealed record CpuSample(string Operation, double MillisecondsPerK, double Weight, bool Fallback);
