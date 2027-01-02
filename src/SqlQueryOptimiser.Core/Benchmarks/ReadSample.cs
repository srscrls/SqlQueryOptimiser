namespace SqlQueryOptimiser.Core;

public sealed record ReadSample(int BlockKiB, int Depth, int Round, bool Random, double Milliseconds);
