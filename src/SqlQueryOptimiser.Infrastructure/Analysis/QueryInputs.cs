using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Extract integer defaults without executing any declaration or expression.</summary>
internal sealed record QueryInputs(string Sql, QueryParameters Parameters)
{
    public static QueryInputs Read(string sql, QueryParameters parameters)
    {
        if (!sql.Contains("declare", StringComparison.OrdinalIgnoreCase)) return new(sql, parameters);
        using var input = new StringReader(sql);
        var script = new TSql170Parser(true).Parse(input, out var errors);
        if (errors.Count != 0 || script is not TSqlScript { Batches: [var batch] } ||
            batch.Statements.Count < 2 || batch.Statements.Last() is not SelectStatement { Into: null } select ||
            script.ScriptTokenStream.Any(t => t.TokenType == TSqlTokenType.Go))
            return new(sql, parameters);

        var defaults = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var statement in batch.Statements.SkipLast(1))
        {
            if (statement is not DeclareVariableStatement declaration) return new(sql, parameters);
            foreach (var variable in declaration.Declarations)
            {
                if (variable.DataType is not SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.Int })
                    return new(sql, parameters);
                var name = variable.VariableName.Value;
                var value = variable.Value switch
                {
                    null or NullLiteral => null,
                    IntegerLiteral number => number.Value,
                    UnaryExpression { UnaryExpressionType: UnaryExpressionType.Negative, Expression: IntegerLiteral n } => "-" + n.Value,
                    _ => throw new FormatException($"{name} must be initialised with an integer or NULL.")
                };
                if (!defaults.TryAdd(name, value == null ? null : int.Parse(value, CultureInfo.InvariantCulture)))
                    throw new FormatException($"Duplicate declaration for {name}.");
            }
        }
        return new(sql[select.StartOffset..], parameters.WithIntegerDefaults(defaults));
    }
}
