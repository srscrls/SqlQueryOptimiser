namespace SqlQueryOptimiser.Core.Analysis;

// Compatibility helpers for callers without a measured profile.
public static class OperatorCost
{
    public static double Access(double rows, int predicates, bool seek) => CpuProfile.Default.Access(rows, predicates, seek);
    public static double Aggregate(double rows, bool ordered) => CpuProfile.Default.Aggregate(rows, ordered);
    public static double Hash(double build, double probe) => CpuProfile.Default.Hash(build, probe);
    public static double Loop(double probes, double matches) => CpuProfile.Default.Loop(probes, matches);
    public static double Insert(double rows, bool index) => CpuProfile.Default.Insert(rows, index);
    public static double Sort(double rows) => CpuProfile.Default.Sort(rows);
}
