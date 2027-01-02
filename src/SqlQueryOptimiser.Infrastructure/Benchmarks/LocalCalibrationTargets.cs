using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class LocalCalibrationTargets(string server, IDbConnectionFactory connections) : ICalibrationTargets
{
    public async Task<CalibrationTarget> ResolveAsync(string? folder, CancellationToken token)
    {
        await using var connection = await connections.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS'));";
        var host = await command.ExecuteScalarAsync(token) as string;
        if (!string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Storage calibration requires the app to run on the SQL Server host.");

        folder ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new(new(server, host!, WindowsVolume.Resolve(folder)), folder);
    }
}
