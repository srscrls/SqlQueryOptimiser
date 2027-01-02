namespace SqlQueryOptimiser.Core.Analysis;

public interface ICardinalitySource
{
    ICardinalityProfiler GetProfiler(ServerConnection server, string database);
}
