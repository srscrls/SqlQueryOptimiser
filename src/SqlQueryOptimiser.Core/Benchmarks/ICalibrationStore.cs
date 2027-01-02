namespace SqlQueryOptimiser.Core;

public interface ICalibrationStore
{
    Task<CalibrationProfile?> LoadAsync(CalibrationKey key, CancellationToken token);
    Task SaveAsync(CalibrationProfile profile, CancellationToken token);
}
