namespace SqlQueryOptimiser.Core;

public sealed record CalibrationKey(string Server, string Host, Guid VolumeId)
{
    public CalibrationKey Normalized()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Server);
        ArgumentException.ThrowIfNullOrWhiteSpace(Host);
        if (VolumeId == Guid.Empty) throw new ArgumentException("Missing volume ID.");
        return new(Server.Trim().ToUpperInvariant(), Host.Trim().ToUpperInvariant(), VolumeId);
    }
}
