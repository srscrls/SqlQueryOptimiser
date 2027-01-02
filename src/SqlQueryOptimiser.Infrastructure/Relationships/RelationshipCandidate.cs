using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed record RelationshipCandidate(RelationshipFinding Finding, ObjectName Table,
    ForeignKeyMetadata? Key = null, IndexMetadata? Index = null)
{
    public ObjectMetadata Apply(ObjectMetadata table)
    {
        if (Table != table.Name) return table;
        if (Index != null) return table with { Indexes = [.. table.Indexes, Index] };
        return table with { ForeignKeys = [.. table.ForeignKeys.Where(k => k.Name != Key!.Name), Key!] };
    }
}
