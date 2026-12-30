using Microsoft.Data.SqlClient;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class SqlDatabaseBrowser : IDatabaseBrowser
{
    internal static SqlConnectionFactory Factory(ServerConnection server, string database)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        var settings = new SqlConnectionStringBuilder
        {
            DataSource = server.Name,
            TrustServerCertificate = server.TrustServerCertificate,
            InitialCatalog = database,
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

    public IObjectCatalog GetCatalog(ServerConnection server, string database) =>
        new SqlObjectCatalog(Factory(server, database));
}
