namespace SqlQueryOptimiser.Core.Analysis;

public interface ICpuCalibration
{
    Task<CpuProfile> CalibrateAsync(ServerConnection server, CancellationToken token);
}
