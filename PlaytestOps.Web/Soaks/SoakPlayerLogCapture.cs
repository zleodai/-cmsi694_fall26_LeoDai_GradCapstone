using System.Text.RegularExpressions;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Soaks;

// Only called by the single owner of a run. The same bounded supervisor queue is visible
// on each snapshot, including the final snapshot taken after the player pipes drain.
internal sealed partial class SoakPlayerLogCapture
{
    private readonly Dictionary<int, PlayerCursor> cursors = new();
    private int sequence;

    public void Read(ApplicationDbContext db, SoakRun run, SoakGroupSnapshot group)
    {
        foreach (var player in group.Participants)
        {
            if (player.Logs is not { Count: > 0 } entries) continue;
            if (!cursors.TryGetValue(player.Index, out var cursor))
                cursors.Add(player.Index, cursor = new PlayerCursor());

            foreach (var entry in entries)
            {
                if (entry.Sequence <= cursor.LastSequence) continue;
                var missing = entry.Sequence - cursor.LastSequence - 1;
                if (missing > 0)
                    Add(db, run.Id, player.Index, entry.Utc, false, "Warning",
                        $"Log capture missed {missing} earlier entries in the player buffer.");
                cursor.LastSequence = entry.Sequence;

                // Keep space for later spikes and warnings, even if one player floods the
                // dashboard with informational output. Limits apply to receipt time.
                var minute = entry.Utc.UtcTicks / TimeSpan.TicksPerMinute;
                if (minute != cursor.Minute)
                {
                    cursor.Minute = minute;
                    cursor.Ordinary = new Budget();
                    cursor.Important = new Budget();
                }
                var level = NormalizeLevel(entry.Level);
                var budget = level == "Info" ? cursor.Ordinary : cursor.Important;
                var maxCount = level == "Info" ? 400 : 200;
                var maxCharacters = level == "Info" ? 160_000 : 96_000;
                if (budget.Exhausted) continue;
                if (budget.Entries >= maxCount || budget.Characters + entry.Message.Length > maxCharacters)
                {
                    var label = level == "Info" ? "informational" : "warning and error";
                    Add(db, run.Id, player.Index, entry.Utc, false, "Warning",
                        $"Player {label} log capture limit reached. Further {label} messages in this UTC minute were omitted.");
                    budget.Exhausted = true;
                    continue;
                }

                budget.Entries++;
                budget.Characters += entry.Message.Length;
                Add(db, run.Id, player.Index, entry.PlayerUtc ?? entry.Utc, entry.PlayerUtc.HasValue, level,
                    Sanitize(entry.Message));
            }
        }
    }

    private void Add(ApplicationDbContext db, string runId, int index, DateTimeOffset utc, bool playerTimestamp,
        string level, string message)
    {
        db.SoakPlayerLogs.Add(new SoakPlayerLog { RunId = runId, PlayerIndex = index, Sequence = ++sequence,
            Utc = utc.UtcDateTime, PlayerTimestamp = playerTimestamp, Level = level, Message = message });
    }

    private static string NormalizeLevel(string level) => level.ToLowerInvariant() switch
    {
        "warning" => "Warning",
        "error" or "assert" or "exception" => "Error",
        _ => "Info"
    };

    // StreamingSupervisor already strips session and control credentials. Do not persist
    // config dumps, common authorization fields, or workstation account names in shared reports.
    internal static string Sanitize(string text)
    {
        if (Credential().IsMatch(text))
            return "[Log omitted because it contains credentials or connection configuration.]";
        return HomePath().Replace(text, "[user-home]");
    }

    [GeneratedRegex("""PLAYTESTOPS_(?:STREAM|ARENA|STEAM)_CONFIG|\b(?:Authorization|Cookie|Set-Cookie|connection\s?string|Data\s+Source|password|passwd|secret|(?:access[_-]?|refresh[_-]?|lease[_-]?)?token|api[_-]?key|client[_-]?secret)["']?\s*[:=]|\bBearer\s+\S+|://[^/\s@]+:[^/\s@]+@""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Credential();

    [GeneratedRegex("""(?:[A-Z]:[/\\]Users|/Users|/home)[/\\][^/\\\s:"'<>]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HomePath();

    private sealed class PlayerCursor
    {
        public long LastSequence;
        public long Minute = -1;
        public Budget Ordinary = new(), Important = new();
    }

    private sealed class Budget
    {
        public int Entries;
        public int Characters;
        public bool Exhausted;
    }
}
