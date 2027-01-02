namespace SqlQueryOptimiser.Core.Analysis;

public sealed record Diagnostic(
    DiagnosticSeverity Severity, string Message, ReferenceId? Reference = null);
