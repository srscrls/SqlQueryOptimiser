using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record ScenarioStep(string Table, string Method, string Index, double? Pages);
