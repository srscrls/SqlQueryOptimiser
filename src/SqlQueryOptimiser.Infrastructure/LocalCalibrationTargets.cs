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

internal static class WindowsVolume
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, nint total, nint free);

    public static Guid Resolve(string folder)
    {
        // Open the directory itself so mounted folders resolve to their actual volume.
        using var handle = CreateFileW(folder, 0, 7, 0, 3, 0x02000000, 0);
        if (handle.IsInvalid) throw new Win32Exception();
        return Identify(handle);
    }

    public static Guid Identify(SafeFileHandle handle)
    {
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 1);
        if (length == 0) throw new Win32Exception();
        const string prefix = @"\\?\Volume";
        if (length >= path.Capacity || !path.ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(path.ToString(prefix.Length, 38), out var id))
            throw new IOException("Choose a folder on a local Windows volume.");
        return id;
    }

    public static void RequireSpace(string folder, int bytes)
    {
        if (!GetDiskFreeSpaceExW(folder, out var available, 0, 0)) throw new Win32Exception();
        if (available < (ulong)bytes) throw new IOException("Insufficient free space for the calibration file.");
    }
}
