using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Services;
using PlaytestOps.Web.Streaming;

namespace PlaytestOps.Web.Pages;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HistoryModel(ApplicationDbContext db) : PageModel
{
    public const int PageSize = 25;
    public static readonly Dictionary<string, string> Labels = new()
    {
        ["test"] = "Unity test", ["build"] = "Build", ["load"] = "Load test", ["soak"] = "Soak test", ["automation"] = "Automation"
    };
    public static readonly Dictionary<string, string> Outcomes = new()
    {
        [""] = "All", ["failed"] = "Failed", ["active"] = "Active", ["passed"] = "Passed", ["other"] = "Other"
    };

    [BindProperty(SupportsGet = true)] public string? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? Day { get; set; }
    [BindProperty(SupportsGet = true)] public int Number { get; set; } = 1;
    public bool Local => StreamingEndpoints.IsLocalRequest(HttpContext);
    public bool Filtering => Kind != null || Day != null || !string.IsNullOrWhiteSpace(Q) || !string.IsNullOrEmpty(Status);
    public IReadOnlyList<HistoryItem> Items { get; private set; } = [];
    public int Total { get; private set; }
    public int PageCount => Math.Max(1, (int)Math.Ceiling(Total / (double)PageSize));
    public string? Error { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid || Q?.Length > 128 || Day is { Year: < 1900 or > 9998 } ||
            Kind != null && (!Labels.ContainsKey(Kind) || (Kind == "automation" && !Local)) || !Outcomes.ContainsKey(Status ?? ""))
        {
            Error = "Check your filters or clear them to see all available runs.";
            return;
        }
        var rows = RunHistory.Query(db, Local, Kind, Q, Day).WithStatus(Status);
        Total = await rows.CountAsync(ct);
        Number = Math.Clamp(Number, 1, PageCount);
        Items = await rows.OrderByDescending(r => r.Created).ThenBy(r => r.Kind).ThenBy(r => r.Id)
            .Skip((Number - 1) * PageSize).Take(PageSize).ToListAsync(ct);
    }

    public string? FilterUrl(string? status, int number = 1) => Url.Page("/History",
        new { kind = Kind, q = Q, day = Day?.ToString("yyyy-MM-dd"), status, number = number > 1 ? number : (int?)null });

    public string? Details(HistoryItem row) => row.Kind switch
    {
        "test" => Url.Page("/Runs", new { id = row.Id }),
        "build" => Url.Page("/BuildDetails", new { id = row.Id }),
        "load" => Url.Page("/Loads", new { id = row.Id }),
        "soak" => Url.Page("/Soaks", new { id = row.Id }),
        "automation" => Url.Page("/Automations", new { run = row.Id }),
        _ => null
    };
}
