namespace SqlQueryOptimiser.Core.Analysis;

public sealed record OrderAlternative(string Index, string Access, string Aggregation, string Direction,
    string Sort, double Reads, double InputRows, double? OutputRows, double? SortRows, double? MemoryKiB,
    string Explanation)
{
    public string Choice { get; init; } = "";

    public static OrderAlternative[] ForDerivedInput(JoinStep driver, bool ordered, double rows, double groups,
        double reads, double rowBytes, string scope)
    {
        var reason = ordered ? "The driver supplies consecutive groups." :
            "The selected join sequence cannot guarantee consecutive groups.";
        var stream = new OrderAlternative(driver.Index, driver.Access, "Stream", ordered ? "Forward" : "—",
            ordered ? "None" : "Input", reads, rows, groups, ordered ? 0 : rows, ordered ? 0 : rows * rowBytes / 1024,
            $"{scope} · {reason}");
        var hash = new OrderAlternative(driver.Index, driver.Access, "Hash", "—", "None", reads, rows, groups, 0,
            groups * (rowBytes + 16) / 1024, $"{scope} · Hash groups are independent of input order.");
        var choices = ordered ? new[] { stream, hash } : new[] { hash, stream };
        choices[0] = choices[0] with { Choice = "Selected" };
        return choices;
    }
    public bool Stream => Aggregation == "Stream";
    public bool Hash => Aggregation == "Hash";
    public double? Comparisons => SortRows is double n ? n * Math.Log2(Math.Max(1, n)) : null;
}
