namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Candidate indexes are existing indexes on the resolved object, not guaranteed plan choices.</summary>
public sealed record ObjectDependency(
    ReferenceId Reference,
    IReadOnlyList<RequiredColumn> Columns,
    IReadOnlyList<string> CandidateIndexes)
{
    public IReadOnlyDictionary<string, SeekAssessment> Seeks { get; init; } =
        new Dictionary<string, SeekAssessment>();
}
