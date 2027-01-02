using Microsoft.Data.SqlClient;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class SqlDatabaseBrowser : IDatabaseBrowser, ICpuCalibration, IRelationshipValidator, ICardinalitySource
{
    internal static SqlConnectionFactory Factory(ServerConnection server, string database, bool pooling = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        var settings = new SqlConnectionStringBuilder
        {
            DataSource = server.Name,
            TrustServerCertificate = server.TrustServerCertificate,
            InitialCatalog = database,
            Pooling = pooling,
            IntegratedSecurity = true,
            ApplicationName = "SqlQueryOptimiser",
            ConnectTimeout = 10,
            Encrypt = server.Name.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase)
                ? SqlConnectionEncryptOption.Optional : SqlConnectionEncryptOption.Mandatory
        };
        return new(settings.ConnectionString);
    }

    public async Task<IReadOnlyList<string>> ListAsync(ServerConnection server, CancellationToken token)
    {
        await using var connection = await Factory(server, "master").OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name FROM sys.databases
            WHERE state = 0 AND HAS_DBACCESS(name) = 1
            ORDER BY CASE WHEN database_id > 4 THEN 0 ELSE 1 END, name;
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        var databases = new List<string>();
        while (await reader.ReadAsync(token)) databases.Add(reader.GetString(0));
        return databases;
    }

    public ICardinalityProfiler GetProfiler(ServerConnection server, string database) =>
        new SqlCardinalityProfiler(Factory(server, database));

    public Task<RelationshipReport> ValidateAsync(ServerConnection server, string database, ExpandedQuery query,
        CancellationToken token) => RelationshipAnalysis.InspectAsync(query, Factory(server, database), token);

    public Task<CpuProfile> CalibrateAsync(ServerConnection server, CancellationToken token) =>
        new SqlCpuCalibration(Factory(server, "tempdb", pooling: false)).MeasureAsync(server.Name, token);

    public static ICalibrationTargets CalibrationTargets(ServerConnection server) =>
        new LocalCalibrationTargets(server.Name, Factory(server, "master"));

    public static IIoBenchmark CreateBenchmark(ServerConnection server) =>
        new SqlIoBenchmark(Factory(server, "tempdb", pooling: false));

    public IObjectCatalog GetCatalog(ServerConnection server, string database)
    {
        var factory = Factory(server, database);
        var catalog = new SqlObjectCatalog(factory);
        return server.SampleIndexSizes ? new SamplingObjectCatalog(catalog, factory) : catalog;
    }
}
