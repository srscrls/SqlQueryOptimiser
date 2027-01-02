namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ParameterTarget(string Name, ReferenceId Reference, string Column, string Table, BoundKind Kind)
{
    public string Label => $"{Name} · {Table}.{Column}";

    public static ParameterTarget[] Find(DependencyAnalysis analysis) =>
        analysis.Conditions.Where(c => c.Join == null && c.Alternatives.Count == 0)
            .SelectMany(c => c.Predicates.Where(p => p.Bound?.ParameterName != null)
                .Select(p => new ParameterTarget(p.Bound!.ParameterName!, c.Target, p.Column,
                    analysis.Query.ResolvedObjects[c.Target].Name.Name, p.Bound.Kind)))
            .DistinctBy(t => (t.Name, t.Reference, t.Column, t.Kind)).ToArray();
}
