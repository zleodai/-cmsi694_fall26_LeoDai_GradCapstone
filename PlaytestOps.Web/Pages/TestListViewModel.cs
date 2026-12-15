using PlaytestOps.Web.Models;

namespace PlaytestOps.Web.Pages;

public sealed record SavedWorkSummary(int Attempts, int Failures, int Builds, int Loads, int Soaks, bool HasSuccessfulBuild);

public sealed record TestListViewModel(IReadOnlyList<Playtest> Tests, bool LoadFailed = false,
    IReadOnlySet<string>? ConnectedProjects = null, string? Notice = null, bool CanRun = false,
    bool HasActiveWork = false, SavedWorkSummary? SavedWork = null);
