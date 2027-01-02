using System.Globalization;
using System.Text.RegularExpressions;

namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Values for estimation and SqlClient binding. Never interpolated into query text.</summary>
public sealed class QueryParameters
{
    private readonly Dictionary<string, object> values = new(StringComparer.OrdinalIgnoreCase);
    public static QueryParameters Empty { get; } = new();
    public IEnumerable<KeyValuePair<string, object>> Values => values;
    public string? Estimate(string name) => values.TryGetValue(name, out var value) && value != DBNull.Value
        ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;

    internal QueryParameters WithValue(string name, object value)
    {
        var copy = new QueryParameters();
        foreach (var pair in values) copy.values.Add(pair.Key, pair.Value);
        copy.values[name] = value;
        return copy;
    }

    public QueryParameters WithIntegerDefaults(IEnumerable<KeyValuePair<string, int?>> declarations)
    {
        var merged = new QueryParameters();
        foreach (var (name, number) in declarations)
        {
            object value = number.HasValue ? number.Value : DBNull.Value;
            if (values.TryGetValue(name, out var supplied))
            {
                if (supplied is not (int or DBNull))
                    throw new FormatException($"{name} requires an integer or NULL.");
                value = supplied;
            }
            if (!merged.values.TryAdd(name, value)) throw new FormatException($"Duplicate declaration for {name}.");
        }
        foreach (var (name, value) in values) merged.values.TryAdd(name, value);
        return merged;
    }

    public static QueryParameters Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Empty;
        var result = new QueryParameters();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair[0].Length > 128 || !Regex.IsMatch(pair[0], @"^@[A-Za-z_][A-Za-z0-9_]*$") ||
                !result.values.TryAdd(pair[0], ParseValue(pair[1], i + 1)))
                throw new FormatException($"Parameters line {i + 1} requires a unique @name = value.");
        }
        return result;
    }

    private static object ParseValue(string value, int line)
    {
        if (value.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return DBNull.Value;
        if (Regex.IsMatch(value, @"^[Nn]?'(?:[^']|'')*'$"))
            return value[(value.IndexOf('\'') + 1)..^1].Replace("''", "'");
        var culture = CultureInfo.InvariantCulture;
        if (int.TryParse(value, NumberStyles.Integer, culture, out var n)) return n;
        if (long.TryParse(value, NumberStyles.Integer, culture, out var big)) return big;
        if (decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, culture, out var d))
            return d;
        throw new FormatException($"Parameters line {line} requires a number, NULL or single-quoted text.");
    }
}
