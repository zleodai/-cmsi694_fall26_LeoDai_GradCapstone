using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Streaming;
using PlaytestOps.Web.Workloads;

namespace PlaytestOps.Web.Pages;

public abstract class WorkloadPage(string kind) : PageModel
{
    public string Kind => kind;
    public string? Error { get; protected set; }
    public bool CanOperate => StreamingEndpoints.IsLocalRequest(HttpContext);
    [BindProperty] public string BuildId { get; set; } = "";
    [BindProperty] public string? ProfileName { get; set; }
    [BindProperty(SupportsGet = true)] public string? ProfileId { get; set; }
    [TempData] public string? ProfileNotice { get; set; }
    public IReadOnlyList<ProfileOption> Profiles { get; private set; } = [];

    protected abstract Task LoadIndexAsync(CancellationToken ct);
    protected abstract WorkloadProfile? ReadProfile(string name);
    protected abstract void ApplyProfile(WorkloadProfile profile);

    protected async Task LoadProfilesAsync(ApplicationDbContext db, CancellationToken ct)
    {
        Profiles = await WorkloadProfiles.ListAsync(db, kind, ct);
        if (ProfileId is null || !HttpMethods.IsGet(Request.Method)) return;
        var saved = Profiles.FirstOrDefault(p => p.Id == ProfileId);
        if (saved is null) { Error = "This profile no longer exists. Choose another profile."; return; }
        if (saved.Profile.ValidationError(kind) is { } error) { Error = error; return; }
        ApplyProfile(saved.Profile);
    }

    public async Task<IActionResult> OnPostSaveProfileAsync([FromServices] ApplicationDbContext db, CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        ModelState.Remove(nameof(BuildId)); // Profiles are reusable across compatible builds.
        var profile = ReadProfile(ProfileName?.Trim() ?? "");
        if (ModelState.IsValid && profile != null)
        {
            var saved = await WorkloadProfiles.SaveAsync(db, kind, profile, ct);
            if (saved.Error is null)
            {
                ProfileNotice = $"Saved “{profile.Name}”. Choose it from the profile list to reuse these settings.";
                return RedirectToPage(new { profileId = saved.Id, buildId = BuildId });
            }
            Error = saved.Error;
        }
        else Error = "Check the player schedule and numeric limits before saving.";
        Response.StatusCode = 400;
        await LoadIndexAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteProfileAsync([FromServices] ApplicationDbContext db, CancellationToken ct)
    {
        if (!StreamingEndpoints.BrowserRequest(HttpContext)) return StatusCode(403);
        if (!Guid.TryParseExact(ProfileId, "N", out _)) return BadRequest();
        var count = await db.WorkloadProfiles.Where(p => p.Id == ProfileId && p.Kind == kind).ExecuteDeleteAsync(ct);
        ProfileNotice = count == 1 ? "Profile deleted. Saved rules keep their original settings." : "Profile already removed.";
        return RedirectToPage(new { buildId = BuildId });
    }
}
