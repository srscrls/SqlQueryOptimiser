namespace SqlQueryOptimiser.Core.Analysis;

public sealed record SeekAssessment(SeekPotential Potential, string Reason)
{
    public IReadOnlyList<HistogramStep> MatchingSteps { get; init; } = [];
    public string? EstimateDetail { get; init; }
    public bool UniquePoint { get; init; }
    public long? EstimatedRows { get; init; }
    public IReadOnlyList<double>? PointRows { get; init; }
    public int ProbeCount { get; init; } = 1;
    public IReadOnlyDictionary<string, SeekPotential> KeyPotential { get; init; }
        = new Dictionary<string, SeekPotential>();

    public SeekPotential ForColumn(string column) =>
        KeyPotential.GetValueOrDefault(column, Potential == SeekPotential.Unknown
            ? SeekPotential.Unknown : SeekPotential.No);
}
