using System.Transactions;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

// The transaction holds tempdb schema locks while the catalog reads multiple index trees.
[CollectionDefinition("Compression fixtures", DisableParallelization = true)]
public class CompressionFixtures { }

[Collection("Compression fixtures")]
public class CompressionTests
{
    private static readonly IndexMetadata Index = new("IX", "NONCLUSTERED", false, [new("Code")],
        [], null, false, 1000000);
    private static readonly ObjectMetadata Table = new(new("Orders", "dbo"), ObjectKind.Table,
        [new("Code", "bigint", false)], [Index], null, 1000000);
    private readonly IndexSizeEstimator estimator = new();

    [Theory]
    [InlineData(IndexCompression.Row, "ROW")]
    [InlineData(IndexCompression.Page, "PAGE")]
    public void SampleControlsLeafCapacityBranchFanoutAndScript(IndexCompression compression, string mode)
    {
        var index = Index with { Compression = compression, CompressionSample = new(1000, 6.05, 14) };
        var size = estimator.Estimate(Table, index)!;
        Assert.Equal(1005, size.RowsPerPage);
        Assert.Equal(506, size.Fanout);
        Assert.Equal(996, size.Leaves);
        Assert.Equal(3, size.BranchPages);
        Assert.Equal(3, size.Depth);
        var recommendation = new IndexRecommendation(Table.Name, index, size, "test", []);
        var sql = new IndexScriptGenerator().Generate(recommendation);
        Assert.EndsWith($" WITH (DATA_COMPRESSION = {mode});", sql);
        Assert.Contains("Measured", new RecommendationRow(recommendation, sql, () => { }).Calculation);
    }

    [Theory]
    [InlineData(IndexCompression.None, 100, 4)]
    [InlineData(IndexCompression.Mixed, 100, 4)]
    [InlineData(IndexCompression.Row, 0, 4)]
    [InlineData(IndexCompression.Row, 100, double.NaN)]
    [InlineData(IndexCompression.Page, 100, -1)]
    public void InvalidOrInapplicableMeasurementsLeaveBaselineUnchanged(IndexCompression mode, long rows, double width)
    {
        var result = estimator.Estimate(Table, Index with { Compression = mode, CompressionSample = new(rows, width, 9) })!;
        Assert.Null(result.Sample);
        Assert.Equal(estimator.Estimate(Table, Index)!.Leaves, result.Leaves);
    }

    [Fact]
    public void MissingBranchSampleRetainsOrdinaryBranchWidth()
    {
        var result = estimator.Estimate(Table, Index with
        {
            Compression = IndexCompression.Page, CompressionSample = new(20, 5, null)
        })!;
        Assert.Equal(5, result.EffectiveLeafBytes);
        Assert.Equal(result.BranchBytes, result.EffectiveBranchBytes);
    }

    [Fact]
    public void MissingSampleDoesNotInventCompressionSavings()
    {
        var index = Index with { Compression = IndexCompression.Row };
        var size = estimator.Estimate(Table, index)!;
        Assert.Equal(estimator.Estimate(Table, Index)!.Leaves, size.Leaves);
        var row = new RecommendationRow(new(Table.Name, index, size, "test", []), "", () => { });
        Assert.Contains("Sample unavailable", row.Calculation);
    }

    [LocalDbFact]
    public async Task NativeRowAndPageSamplesUseIsolatedTreesAndFeedSimulation()
    {
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB");
        var browser = new SqlDatabaseBrowser();
        var table = "Compress" + Guid.NewGuid().ToString("N");
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await SqlDatabaseBrowser.Factory(server, "tempdb").OpenAsync())
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE dbo.[{table}] (Id bigint IDENTITY PRIMARY KEY, Code bigint NOT NULL,
                    Payload char(100) NOT NULL, Amount bigint NOT NULL);
                WITH digits(n) AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) t(n))
                INSERT dbo.[{table}] (Code, Payload, Amount)
                SELECT TOP (12000) (10*a.n+b.n) % 50, 'abc', 3
                FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d CROSS JOIN digits e;
                CREATE INDEX IX_R ON dbo.[{table}] (Code) INCLUDE (Payload) WITH (DATA_COMPRESSION = ROW);
                CREATE INDEX IX_P ON dbo.[{table}] (Code) INCLUDE (Payload) WITH (DATA_COMPRESSION = PAGE);
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        var metadata = (await browser.GetCatalog(server, "tempdb").FindAsync(new(table, "dbo")))!;
        foreach (var mode in new[] { IndexCompression.Row, IndexCompression.Page })
        {
            var index = Assert.Single(metadata.Indexes, i => i.Compression == mode);
            var sample = Assert.IsType<CompressionSample>(index.CompressionSample);
            Assert.Equal(12000, sample.Rows);
            Assert.True(sample.LeafBytes < 100);
            var size = estimator.Estimate(metadata, index)!;
            Assert.InRange(size.Leaves / (double)index.LeafPages!.Value, 0.7, 1.3);

            var service = new DependencyService(browser, new ScriptDomQueryParser(), new ScriptDomDependencyAnalyser());
            var report = await service.AnalyseAsync(server with { RecommendationCompression = mode }, "tempdb",
                $"SELECT Amount FROM dbo.[{table}] WHERE Code=3", default);
            var candidate = Assert.Single(report.Recommendations!, r => r.Index.FilterPredicate == null && r.Index.IncludedColumns.Contains("Amount"));
            Assert.Equal(mode, candidate.Index.Compression);
            Assert.NotNull(candidate.Size.Sample);
            Assert.Equal(candidate.Size.Leaves, candidate.Index.LeafPages);
            Assert.Equal(candidate.Size.Depth, candidate.Index.Depth);
        }
    }
}
