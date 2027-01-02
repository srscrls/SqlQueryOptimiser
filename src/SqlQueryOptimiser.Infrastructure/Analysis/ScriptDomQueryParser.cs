using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class ScriptDomQueryParser(StringComparer? identifierComparer = null) : IQueryParser
{
    public ParseResult Parse(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        using var reader = new StringReader(sql);
        var script = (TSqlScript)new TSql170Parser(initialQuotedIdentifiers: true).Parse(reader, out var errors);
        if (errors.Count > 0)
            return new(null, errors.Select(e => Error($"SQL{e.Number} at line {e.Line}, column {e.Column}: {e.Message}")).ToArray());

        var references = new List<ObjectReference>();
        var hasStatement = false;
        foreach (var statement in script.Batches.SelectMany(batch => batch.Statements))
        {
            if (statement is not SelectStatement { Into: null } select)
                return new(null, [Error($"Only SELECT queries without INTO are supported (line {statement.StartLine}).")]);

            hasStatement = true;
            foreach (var occurrence in ReferenceVisitor.Collect(select, identifierComparer ?? StringComparer.OrdinalIgnoreCase))
                references.Add(new(new ReferenceId(references.Count + 1), occurrence.Name, occurrence.Alias));
        }

        if (!hasStatement)
            return new(null, [Error("Expected a SELECT query.")]);

        return new(new ParsedQuery(sql, references.ToArray()), []);
    }

    private static Diagnostic Error(string message) => new(DiagnosticSeverity.Error, message);
}
