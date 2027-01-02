using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlQueryOptimiser.Infrastructure;

// Source offsets always belong to the original fragment. This preview is for inspection only.
internal sealed record SqlEdit(int Start, int Length, string Replacement)
{
    public static string Apply(string source, IEnumerable<SqlEdit> edits, TSqlFragment? fragment = null)
    {
        var start = fragment?.StartOffset ?? 0;
        var end = start + (fragment?.FragmentLength ?? source.Length);
        var output = new StringBuilder();
        foreach (var edit in edits.OrderBy(e => e.Start))
        {
            if (edit.Start < start || edit.Start + edit.Length > end) continue;
            output.Append(source, start, edit.Start - start).Append(edit.Replacement);
            start = edit.Start + edit.Length;
        }
        return output.Append(source, start, end - start).ToString();
    }

    public static void BindArguments(TSqlStatement module, SqlOccurrence? site, string caller,
        List<SqlEdit> callerEdits, List<SqlEdit> nested, StringComparer comparer)
    {
        if (module is FunctionStatementBody { ReturnType: SelectFunctionReturnType result } function &&
            site?.Node is SchemaObjectFunctionTableReference call &&
            function.Parameters.Count == call.Parameters.Count && !call.Parameters.Any(p => p is DefaultLiteral))
        {
            var select = result.SelectStatement;
            for (var i = 0; i < call.Parameters.Count; i++)
            {
                var argument = call.Parameters[i];
                var value = Apply(caller, callerEdits, argument);
                var parameter = function.Parameters[i].VariableName.Value;
                foreach (var t in select.ScriptTokenStream)
                    if (t.TokenType == TSqlTokenType.Variable && comparer.Equals(t.Text, parameter))
                        nested.Add(new(t.Offset, t.Text.Length, $"({value})"));
            }
        }
    }

    public static SqlEdit? Inline(TSqlStatement module, string definition, List<SqlEdit> nested,
        SqlOccurrence? site)
    {
        if (site is null) return null;
        SelectStatement select;
        var suffix = "";
        if (module is ViewStatementBody view && site.Node is NamedTableReference { TableHints.Count: 0 })
        {
            select = view.SelectStatement;
            if (view.Columns.Count > 0)
                suffix = " (" + string.Join(", ", view.Columns.Select(c => Quote(c.Value))) + ")";
        }
        else if (module is FunctionStatementBody { ReturnType: SelectFunctionReturnType result } function &&
                 site.Node is SchemaObjectFunctionTableReference call &&
                 function.Parameters.Count == call.Parameters.Count)
        {
            select = result.SelectStatement;
            if (call.Parameters.Any(p => p is DefaultLiteral)) return null;
        }
        else return null;

        if (select.WithCtesAndXmlNamespaces is not null || select.OptimizerHints.Count > 0) return null;
        var body = Apply(definition, nested, select.QueryExpression);
        var alias = Quote(site.Alias ?? site.Name.Name);
        return new(site.Node.StartOffset, site.Node.FragmentLength, $"({body}) AS {alias}{suffix}");
    }

    private static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
}
