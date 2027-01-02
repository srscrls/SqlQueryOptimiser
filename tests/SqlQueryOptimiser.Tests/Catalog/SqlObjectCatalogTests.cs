using System.Data;
using Microsoft.Data.SqlClient;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class SqlObjectCatalogTests
{
    [Theory]
    [InlineData("V ", ObjectKind.View)]
    [InlineData("FN", ObjectKind.ScalarFunction)]
    [InlineData("IF", ObjectKind.InlineTableValuedFunction)]
    [InlineData("TF", ObjectKind.MultiStatementTableValuedFunction)]
    public async Task MapsModulesWithUnknownSize(string type, ObjectKind kind)
    {
        using var reader = Results(type, "definition", null);
        var result = await SqlObjectCatalog.ReadAsync(reader, default);
        Assert.NotNull(result);
        Assert.Equal(kind, result.Kind);
        Assert.Equal(new ObjectName("Orders", "sales", "Shop"), result.Name);
        Assert.Equal("definition", result.DefinitionSql);
        Assert.Null(result.ApproximateTableRows);
        Assert.Empty(result.Indexes);
    }

    [Fact]
    public async Task MapsLargeTablesAndGroupsCompositeIndexes()
    {
        var indexes = Table(typeof(int), typeof(string), typeof(string), typeof(bool), typeof(string),
            typeof(bool), typeof(string), typeof(bool), typeof(byte), typeof(bool), typeof(long), typeof(long), typeof(long), typeof(int),
            typeof(DateTime), typeof(long), typeof(long), typeof(long));
        indexes.Rows.Add(1, "PK", "CLUSTERED", true, null, false, "Id", false, 1, false, 5_000_000_000, 3_000_000_000, 2_900_000_000, 4,
            new DateTime(2025, 3, 2), 5_000_000_000, 500_000_000, 37);
        indexes.Rows.Add(2, "IX", "NONCLUSTERED", false, "Id > 0", true, "Notes", true, 0, false);
        indexes.Rows.Add(2, "IX", "NONCLUSTERED", false, "Id > 0", true, "Price", false, 1, true);
        indexes.Rows.Add(2, "IX", "NONCLUSTERED", false, "Id > 0", true, "Id", false, 2, false);
        var histogram = Table(typeof(int), typeof(object), typeof(float), typeof(float), typeof(long), typeof(float));
        histogram.Rows.Add(1, 42, 1f, 2f, 2L, 1f);
        using var reader = Results("U ", null, 5_000_000_000, indexes, histogram);
        var result = await SqlObjectCatalog.ReadAsync(reader, default);
        Assert.NotNull(result);
        Assert.Equal(ObjectKind.Table, result.Kind);
        Assert.Null(result.DefinitionSql);
        Assert.Equal(5_000_000_000, result.ApproximateTableRows);
        Assert.Equal(new ColumnMetadata("Notes", "nvarchar(max)", true), Assert.Single(result.Columns));
        Assert.Equal(2, result.Indexes.Count);
        Assert.True(result.Indexes[0].IsUnique);
        Assert.Equal(1d, result.Indexes[0].AverageRowsPerLeadingValue);
        Assert.Equal(new StatisticsSnapshot(new(2025, 3, 2), 5_000_000_000, 500_000_000, 37), result.Indexes[0].Statistics);
        Assert.Null(result.Indexes[1].Statistics);
        Assert.Equal(5_000_000_000, result.Indexes[0].ApproximateRows);
        Assert.Equal(3_000_000_000L * 8192, result.Indexes[0].UsedBytes);
        Assert.Equal(2_900_000_000, result.Indexes[0].LeafPages);
        Assert.Equal(2, result.Indexes[0].IntermediateLevels);
        Assert.Null(result.Indexes[1].IntermediateLevels);
        Assert.Null(result.Indexes[1].ApproximateRows);
        Assert.Null(result.Indexes[1].UsedBytes);
        var index = result.Indexes[1];
        Assert.True(index.IsDisabled);
        Assert.Equal("Id > 0", index.FilterPredicate);
        Assert.Equal(["Notes"], index.IncludedColumns);
        Assert.Equal([new IndexKey("Price", true), new IndexKey("Id")], index.OrderedKeys);
    }

    [Fact]
    public async Task MissingObjectReturnsNull()
    {
        using var reader = new DataTableReader(Table(typeof(string)));
        Assert.Null(await SqlObjectCatalog.ReadAsync(reader, default));
    }

    [Fact]
    public void NamesAreBoundAsParameters()
    {
        using var command = new SqlCommand();
        const string name = "Odd]'Name";
        SqlObjectCatalog.Configure(command, new(name, "sales"));
        Assert.DoesNotContain(name, command.CommandText);
        Assert.Equal(name, command.Parameters["@name"].Value);
        Assert.Equal("sales", command.Parameters["@schema"].Value);
        Assert.Equal(DBNull.Value, command.Parameters["@database"].Value);
        Assert.Equal(DBNull.Value, command.Parameters["@server"].Value);
    }

    [Fact]
    public async Task CancelledLookupDoesNotOpenConnection()
    {
        var catalog = new SqlObjectCatalog(new SqlConnectionFactory(""));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            catalog.FindAsync(new("Orders"), new CancellationToken(true)));
    }

    private static DataTableReader Results(string type, string? definition, long? rows, DataTable? indexes = null, DataTable? histogram = null)
    {
        var objects = Table(typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(long));
        objects.Rows.Add("Orders", "sales", "Shop", type, definition, rows);
        var columns = Table(typeof(string), typeof(string), typeof(bool));
        columns.Rows.Add("Notes", "nvarchar(max)", true);
        return new DataTableReader([objects, columns, indexes ?? Table(typeof(int)), histogram ?? Table(typeof(int))]);
    }

    private static DataTable Table(params Type[] types)
    {
        var table = new DataTable();
        foreach (var type in types) table.Columns.Add(null, type);
        return table;
    }
}
