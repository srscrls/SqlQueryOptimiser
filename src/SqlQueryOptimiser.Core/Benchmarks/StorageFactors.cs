namespace SqlQueryOptimiser.Core;

public sealed record StorageFactors(int Depth, double Sequential8Ms, double Random8Ms,
    double Sequential64Ms, double Random64Ms)
{
    public double Factor8 => Random8Ms / Sequential8Ms;
    public double Factor64 => Random64Ms / Sequential64Ms;
    public double Random8ToSequential64 => Random8Ms / Sequential64Ms;
}
