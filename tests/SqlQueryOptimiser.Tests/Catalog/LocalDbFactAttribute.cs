using System.Transactions;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class LocalDbFactAttribute : FactAttribute
{
    public LocalDbFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RUN_LOCALDB_TESTS") != "1")
            Skip = "Set RUN_LOCALDB_TESTS=1 to run against MSSQLLocalDB.";
    }
}
