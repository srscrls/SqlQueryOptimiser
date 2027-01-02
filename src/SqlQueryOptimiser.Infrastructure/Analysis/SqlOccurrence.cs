using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal record SqlOccurrence(TSqlFragment Node, ObjectName Name, string? Alias);
