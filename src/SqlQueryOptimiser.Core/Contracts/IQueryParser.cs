namespace SqlQueryOptimiser.Core.Analysis;

public interface IQueryParser
{
    ParseResult Parse(string sql);
}
