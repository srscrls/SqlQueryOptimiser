using System.Globalization;

namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>One direct conjunct, captured from literal SQL syntax before parameter values are applied.</summary>
public sealed record LiteralFilter(string Column, string Operator, string? SqlValue = null)
{
    public string Sql => $"[{Column.Replace("]", "]]")}] {Operator}" + (SqlValue == null ? "" : " " + SqlValue);

    public bool Implies(LiteralFilter required)
    {
        if (Column != required.Column) return false;
        if (this == required) return true;
        if (required.Operator == "IS NOT NULL") return Operator != "IS NULL";
        if (SqlValue == null || required.SqlValue == null) return false;
        const NumberStyles style = NumberStyles.AllowLeadingSign;
        if (required.Operator == "IN" && Operator is "=" or "IN")
        {
            var list = required.SqlValue.Trim('(', ')').Split(", ");
            var terms = SqlValue.Trim('(', ')').Split(", ");
            return terms.Concat(list).All(v => long.TryParse(v, style, CultureInfo.InvariantCulture, out _))
                && terms.All(list.Contains);
        }
        if (!long.TryParse(SqlValue, style, CultureInfo.InvariantCulture, out var a) ||
            !long.TryParse(required.SqlValue, style, CultureInfo.InvariantCulture, out var b)) return false;
        return required.Operator switch
        {
            "=" => Operator == "=" && a == b,
            "<>" => Operator == "=" && a != b,
            ">" => Operator is "=" or ">" or ">=" && (a > b || a == b && Operator == ">"),
            ">=" => Operator is "=" or ">" or ">=" && a >= b,
            "<" => Operator is "=" or "<" or "<=" && (a < b || a == b && Operator == "<"),
            "<=" => Operator is "=" or "<" or "<=" && a <= b,
            _ => false
        };
    }
}
