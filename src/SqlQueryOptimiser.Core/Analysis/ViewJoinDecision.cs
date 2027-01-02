namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ViewJoinDecision(string View, string Alias, string Join, string Decision, string Reason);
