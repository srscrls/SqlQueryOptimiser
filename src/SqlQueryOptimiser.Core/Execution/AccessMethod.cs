namespace SqlQueryOptimiser.Core.Analysis;

public enum AccessMethod { TableScan, IndexScan, IndexSeek, KeyLookup, RidLookup, Other }
