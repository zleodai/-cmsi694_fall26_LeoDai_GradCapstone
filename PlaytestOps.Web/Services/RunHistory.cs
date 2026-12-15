using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Formatting;
using PlaytestOps.Web.Pipelines;

namespace PlaytestOps.Web.Services;

public sealed class HistoryItem
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = "";
    public DateTime Created { get; init; }
    public DateTime? Finished { get; init; }
    public string Title { get; init; } = "";
    public string Project { get; init; } = "";
    public string State { get; init; } = "";
    public string Description { get; init; } = "";
    public string Reference { get; init; } = "";
}

public static class RunHistory
{
    public static readonly string[] Active = ["Queued", "Starting", "Running", "Pending", "Waiting", "CleaningUp", "Building"];
    public static readonly string[] Passed = ["Passed", "Succeeded"];
    public static readonly string[] Failed = ["Failed", "Rejected", "Interrupted", "Error", "TimedOut", "Blocked"];
    public static string Tone(string state) => Active.Contains(state) ? "running" : Passed.Contains(state) ? "success" :
        Failed.Contains(state) ? "error" : "warning";

    // Project only the searchable metadata and page at the database. Do not materialize Unity
    // logs, per-second telemetry, credentials or whole report documents in the history feed.
    public static IQueryable<HistoryItem> Query(ApplicationDbContext db, bool local, string? kind = null,
        string? search = null, DateOnly? day = null)
    {
        var tests = db.PlaytestRuns.Select(r => new HistoryItem
        {
            Id = r.Id, Kind = "test", Created = r.RequestedAt, Finished = r.FinishedAt,
            Title = r.Playtest.FullName ?? r.Playtest.Name,
            Project = r.Playtest.Project == null ? "" : r.Playtest.Project.Name,
            State = r.State, Description = r.Message.Substring(0, 240), Reference = r.Playtest.Mode ?? "Unity"
        });
        var builds = db.UnityBuilds.Select(b => new HistoryItem
        {
            Id = b.Id, Kind = "build", Created = b.RequestedAt, Finished = b.FinishedAt,
            Title = b.ActiveTarget, Project = b.ProjectName, State = b.State,
            Description = b.Message.Substring(0, 240), Reference = b.Revision
        });
        var loads = from r in db.LoadRuns
                    join b in db.UnityBuilds on r.BuildId equals b.Id into saved
                    from build in saved.DefaultIfEmpty()
                    select new HistoryItem
                    {
                        Id = r.Id, Kind = "load", Created = r.CreatedUtc, Finished = r.FinishedUtc,
                        Title = "Multiplayer load", Project = build == null ? r.ProjectId : build.ProjectName,
                        State = r.State == "Finished" ? r.Verdict : r.State,
                        Description = r.StopReason.Substring(0, 240), Reference = r.BuildId
                    };
        var soaks = from r in db.SoakRuns
                    join b in db.UnityBuilds on r.BuildId equals b.Id into saved
                    from build in saved.DefaultIfEmpty()
                    select new HistoryItem
                    {
                        Id = r.Id, Kind = "soak", Created = r.CreatedUtc, Finished = r.FinishedUtc,
                        Title = r.PlayerCount.ToString() + " players · " + r.DurationMinutes.ToString() + " min",
                        Project = build == null ? r.ProjectId : build.ProjectName,
                        State = r.State == "Finished" ? r.Verdict : r.State,
                        Description = r.StopReason.Substring(0, 240), Reference = r.BuildId
                    };
        var rows = tests.Concat(builds).Concat(loads).Concat(soaks);
        if (local)
        {
            rows = rows.Concat(db.Set<PipelineRunRecord>().Select(r => new HistoryItem
            {
                Id = r.Id, Kind = "automation", Created = r.CreatedUtc, Finished = r.FinishedUtc,
                Title = r.RuleName, Project = r.BindingId, State = r.Status,
                Description = (r.Message ?? "").Substring(0, 240), Reference = r.Branch + " · " + r.Revision.ToString()
            }));
        }
        if (!string.IsNullOrEmpty(kind)) rows = rows.Where(r => r.Kind == kind);
        if (day is { } date)
        {
            var start = PacificTime.DayStartUtc(date);
            var end = PacificTime.DayStartUtc(date.AddDays(1));
            rows = rows.Where(r => r.Created >= start && r.Created < end);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
            rows = rows.Where(r => EF.Functions.Like(r.Title, pattern, "!") || EF.Functions.Like(r.Reference, pattern, "!") ||
                EF.Functions.Like(r.Project, pattern, "!") || EF.Functions.Like(r.Id, pattern, "!") ||
                EF.Functions.Like(r.Description, pattern, "!"));
        }
        return rows.AsNoTracking();
    }

    public static IQueryable<HistoryItem> WithStatus(this IQueryable<HistoryItem> rows, string? status) => status switch
    {
        "active" => rows.Where(r => Active.Contains(r.State)),
        "passed" => rows.Where(r => Passed.Contains(r.State)),
        "failed" => rows.Where(r => Failed.Contains(r.State)),
        "other" => rows.Where(r => !Active.Contains(r.State) && !Passed.Contains(r.State) && !Failed.Contains(r.State)),
        _ => rows
    };
}
