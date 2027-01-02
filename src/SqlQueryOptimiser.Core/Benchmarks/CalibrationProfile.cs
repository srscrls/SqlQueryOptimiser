namespace SqlQueryOptimiser.Core;

public sealed record CalibrationProfile(CalibrationKey Key, DateTimeOffset MeasuredAt, IReadOnlyList<StorageFactors> Rows)
{
    public static IReadOnlyList<int> Depths { get; } = Array.AsReadOnly<int>([1, 2, 4, 8, 16, 32]);
    public const int Rounds = 4;
    public const int FileBytes = 100_000 * 8192;
    public static int PassCount => Depths.Count * Rounds * 4;

    public static CalibrationProfile FromSamples(CalibrationKey key, IReadOnlyList<ReadSample> samples)
    {
        if (samples.Count != PassCount) throw new InvalidDataException("Incomplete storage calibration.");
        double Median(int depth, int block, bool random)
        {
            var group = samples.Where(s => s.Depth == depth && s.BlockKiB == block && s.Random == random).ToArray();
            if (!group.Select(s => s.Round).Order().SequenceEqual(Enumerable.Range(1, Rounds)) ||
                group.Any(s => !ValidTime(s.Milliseconds)))
                throw new InvalidDataException("Missing, duplicate or invalid timing.");
            var times = group.Select(s => s.Milliseconds).Order().ToArray();
            return (times[1] + times[2]) / 2;
        }

        var rows = Depths.Select(d => new StorageFactors(d, Median(d, 8, false), Median(d, 8, true),
            Median(d, 64, false), Median(d, 64, true))).ToArray();
        return new(key.Normalized(), DateTimeOffset.UtcNow, rows);
    }

    private static bool ValidTime(double ms) => double.IsFinite(ms) && ms > 0;

    public void Validate(CalibrationKey expected)
    {
        if (Key == null || Key.Normalized() != expected.Normalized() || MeasuredAt == default || Rows == null ||
            Rows.Any(r => r == null || !ValidTime(r.Sequential8Ms) || !ValidTime(r.Random8Ms) ||
                !ValidTime(r.Sequential64Ms) || !ValidTime(r.Random64Ms)) ||
            !Rows.Select(r => r.Depth).SequenceEqual(Depths))
            throw new InvalidDataException("Invalid or mismatched storage calibration.");
    }
}
