namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexSize(long Rows, int LeafBytes, int BranchBytes, long Leaves, long BranchPages,
    int Depth, bool VariableWidth, IReadOnlyList<string> ImplicitColumns)
{
    public CompressionSample? Sample { get; init; }
    public double EffectiveLeafBytes => Sample?.LeafBytes ?? LeafBytes;
    public double EffectiveBranchBytes => Sample?.BranchBytes ?? BranchBytes;
    public double LeafUtilisation { get; init; } = 1;
    public int PeerCount { get; init; }
    public IReadOnlyList<string> WidthDetails { get; init; } = [];
    public int RowsPerPage => Capacity(EffectiveLeafBytes, LeafUtilisation);
    internal static int Capacity(double bytes, double utilisation) =>
        Math.Max(1, (int)(8096 * utilisation / (bytes + 2)));
    public int Fanout => (int)(8096 / (EffectiveBranchBytes + 2));
    public decimal Bytes => ((decimal)Leaves + BranchPages) * 8192;
}
