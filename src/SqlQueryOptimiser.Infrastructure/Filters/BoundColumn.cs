using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed record BoundColumn(ReferenceId Reference, string Name);
