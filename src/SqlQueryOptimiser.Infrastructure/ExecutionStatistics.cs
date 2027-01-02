using System.Text.RegularExpressions;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed partial class ExecutionStatistics
{
    private readonly Dictionary<string, long> reads = new(StringComparer.Ordinal);
    private long? cpu;
    private long elapsed;
    private bool invalid;

    // Parse the two logical counters only. Physical, read-ahead and page-server reads overlap other metrics.
    [GeneratedRegex(@"^Table '(?<table>.*)'\. Scan count \d+, logical reads (?<reads>\d+), .*?lob logical reads (?<lob>\d+),", RegexOptions.Singleline)]
    private static partial Regex Io();

    [GeneratedRegex(@"CPU time\s*=\s*(?<cpu>\d+) ms,\s*elapsed time\s*=\s*(?<elapsed>\d+) ms")]
    private static partial Regex Timing();

    public void Record(int number, string message)
    {
        // Avoid throwing from a SqlClient event handler. Report incomplete measurements after draining.
        if (number == 3615)
        {
            var match = Io().Match(message.Trim());
            var name = match.Groups["table"].Value;
            if (match.Success && long.TryParse(match.Groups["reads"].Value, out var pages) &&
                long.TryParse(match.Groups["lob"].Value, out var lob))
                reads[name] = reads.GetValueOrDefault(name) + pages + lob;
            else invalid = true;
        }
        else if (number == 3612)
        {
            var match = Timing().Match(message);
            if (match.Success && long.TryParse(match.Groups["cpu"].Value, out var cpuMs) &&
                long.TryParse(match.Groups["elapsed"].Value, out var elapsedMs))
            {
                cpu = (cpu ?? 0) + cpuMs;
                elapsed += elapsedMs;
            }
            else invalid = true;
        }
        // 3613 is parse/compile time and is deliberately excluded.
    }

    public QueryMeasurement Finish(long rows)
    {
        if (invalid || cpu == null)
            throw new InvalidOperationException("SQL Server did not return recognised English STATISTICS IO/TIME messages.");
        return new(rows, cpu.Value, elapsed, reads);
    }
}
