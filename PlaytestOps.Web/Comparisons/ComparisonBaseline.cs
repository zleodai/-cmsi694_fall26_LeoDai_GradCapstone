namespace PlaytestOps.Web.Comparisons;

public sealed class ComparisonBaseline
{
    public string ProjectId { get; set; } = "";
    public string Workload { get; set; } = "Soak";
    public string Scenario { get; set; } = "";
    public string RunId { get; set; } = "";
    public DateTime SavedUtc { get; set; }
}
