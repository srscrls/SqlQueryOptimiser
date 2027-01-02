namespace SqlQueryOptimiser.Core.Analysis;

public interface ICpuCalibration
{
    Task<CpuProfile> CalibrateAsync(ServerConnection server, CancellationToken token);
}

public sealed record CpuSample(string Operation, double MillisecondsPerK, double Weight, bool Fallback);

/// <summary>One cost unit is the CPU time for scanning 1024 fixture rows.
/// Other costs are incremental over the reads already charged to the plan.</summary>
public sealed record CpuProfile(string Server, IReadOnlyList<CpuSample> Samples)
{
    public static CpuProfile Default { get; } = new("", []);
    public double? MillisecondsPerUnit => Samples.FirstOrDefault(s => s.Operation == "Scan")?.MillisecondsPerK;
    private double Weight(string name, double fallback) => Samples.FirstOrDefault(s => s.Operation == name)?.Weight ?? fallback;

    public double Access(double rows, int predicates, bool seek) =>
        rows * (Weight(seek ? "Seek" : "Scan", seek ? 1.5 : 1) + predicates * 0.5) / 1024;
    public double Aggregate(double rows, bool ordered) => rows * Weight(ordered ? "Stream" : "Group", ordered ? 1 : 2.5) / 1024;
    public double Hash(double build, double probe) => (build * 2 + probe) * Weight("Hash", 3) / 2048;
    public double Loop(double probes, double matches) => (probes * Weight("Loop", 4) + matches) / 1024;
    public double Insert(double rows, bool index) => rows * Weight(index ? "Build" : "Insert", index ? 5 : 3) / 1024;
    public double Sort(double rows) => rows * Math.Log2(Math.Max(1, rows)) * Weight("Sort", 8) / 16384;

    public static CpuProfile FromMeasurements(string server, IReadOnlyDictionary<string, double> times)
    {
        if (!times.TryGetValue("Scan", out var scan) || !double.IsFinite(scan) || scan <= 0)
            throw new InvalidOperationException("SQL Server returned no measurable scan CPU time.");
        var samples = new List<CpuSample>();
        void Add(string name, double baseline, double fallback)
        {
            var net = times.GetValueOrDefault(name) - baseline;
            var missing = !double.IsFinite(net) || net <= 0;
            samples.Add(new(name, missing ? fallback * scan : net, missing ? fallback : net / scan, missing));
        }
        Add("Scan", 0, 1);
        Add("Seek", scan, 1.5);
        Add("Stream", times.GetValueOrDefault("OrderedScan", scan), 1);
        Add("Group", scan, 2.5);
        Add("Hash", 2 * scan, 3);
        Add("Loop", scan + samples.Single(s => s.Operation == "Seek").MillisecondsPerK, 4);
        Add("Insert", scan, 3);
        Add("Sort", scan, 8);
        Add("Build", times.GetValueOrDefault("Insert", scan) + samples.Single(s => s.Operation == "Sort").MillisecondsPerK, 5);
        return new(server, samples);
    }
}
