namespace SqlQueryOptimiser.Core.Analysis;

public interface IParameterSensitivity
{
    Task<SensitivityReport> CompareValuesAsync(DependencyAnalysis analysis, ParameterTarget target,
        string extraValues, CancellationToken token);
}
