using System.Security.Cryptography;
using System.Text.Json;
using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class JsonCalibrationStore(string directory) : ICalibrationStore
{
    public JsonCalibrationStore() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "SqlQueryOptimiser", "Calibrations")) { }

    private string ProfilePath(CalibrationKey key)
    {
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(key.Normalized()));
        return Path.Combine(directory, $"v1-{Convert.ToHexString(hash)}.json");
    }

    public async Task<CalibrationProfile?> LoadAsync(CalibrationKey key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await using var file = File.Open(ProfilePath(key), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var profile = await JsonSerializer.DeserializeAsync<CalibrationProfile>(file, cancellationToken: token)
                ?? throw new InvalidDataException("Empty storage profile.");
            profile.Validate(key);
            return profile;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public async Task SaveAsync(CalibrationProfile profile, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        profile.Validate(profile.Key);
        Directory.CreateDirectory(directory);
        var path = ProfilePath(profile.Key);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(file, profile, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
