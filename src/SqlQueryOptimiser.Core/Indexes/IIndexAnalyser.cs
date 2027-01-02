namespace SqlQueryOptimiser.Core.Analysis;

public interface IIndexAnalyser
{
    SeekAssessment Assess(IndexMetadata index, IReadOnlyList<RequiredColumn> columns,
        IReadOnlyList<ColumnPredicate> predicates, bool complete);
}
