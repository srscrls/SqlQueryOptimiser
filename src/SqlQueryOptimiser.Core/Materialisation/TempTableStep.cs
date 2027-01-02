namespace SqlQueryOptimiser.Core.Analysis;

public sealed record TempTableStep(string Table, string Source, int Uses, long? Rows, long? Pages,
    string IndexKeys, string Reason);
