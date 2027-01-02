using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class IndexScriptGenerator : IIndexScriptGenerator
{
    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    public string Generate(IndexRecommendation recommendation)
    {
        var table = recommendation.Table;
        var index = recommendation.Index;
        var target = string.Join(".", new[] { table.Database, table.Schema, table.Name }.OfType<string>().Select(Quote));
        var keys = string.Join(", ", index.OrderedKeys.Select(k => Quote(k.Column) + (k.Descending ? " DESC" : "")));
        var include = index.IncludedColumns.Count == 0 ? "" :
            Environment.NewLine + "    INCLUDE (" + string.Join(", ", index.IncludedColumns.Select(Quote)) + ")";
        var filter = index.FilterPredicate == null ? "" : Environment.NewLine + "    WHERE " + index.FilterPredicate;
        var compression = index.Compression switch
        {
            IndexCompression.Row => " WITH (DATA_COMPRESSION = ROW)",
            IndexCompression.Page => " WITH (DATA_COMPRESSION = PAGE)",
            _ => ""
        };
        return $"CREATE NONCLUSTERED INDEX {Quote(index.Name)}{Environment.NewLine}    ON {target} ({keys}){include}{filter}{compression};";
    }
}
