namespace PlaytestOps.Web.Soaks;

public sealed class SoakPlayerLog
{
    public string RunId { get; set; } = "";
    public int Sequence { get; set; }
    public int PlayerIndex { get; set; }
    public DateTime Utc { get; set; }
    public bool PlayerTimestamp { get; set; }
    public string Level { get; set; } = "";
    public string Message { get; set; } = "";
}
