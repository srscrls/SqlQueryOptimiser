using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record StatisticsContext(ObjectMetadata Table, IndexMetadata Index, SeekAssessment? Seek = null,
    IndexCost? Cost = null, FilterEstimate? Filters = null, AccessCondition? Join = null,
    bool Lookup = false, double? OutputPerSource = null, JoinStep? Step = null);
