namespace SqlQueryOptimiser.Core.Analysis;

public enum ColumnUse { Projection, Filter, Join, Grouping, Ordering, FunctionArgument }
