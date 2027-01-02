namespace SqlQueryOptimiser.Core;

public interface ICalibrationTargets
{
    Task<CalibrationTarget> ResolveAsync(string? folder, CancellationToken token);
}
