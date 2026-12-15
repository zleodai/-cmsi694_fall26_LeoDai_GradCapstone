using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PlaytestOps.Web.Data;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Soaks;

namespace PlaytestOps.Web.Workloads;

public sealed record LoadOptions(int HoldSeconds, int SettleSeconds, int JoinBatchSize, int JoinIntervalSeconds,
    LoadThresholds Thresholds);
public sealed record SoakOptions(int DurationMinutes, SoakThresholds Thresholds);

// A saved rule snapshots this entire definition. Build, execution machine and request identity
// are intentionally supplied at execution time, never copied from the manual run.
public sealed record WorkloadProfile(string Name, int[] Players, int Seed, bool GraphicsEnabled,
    LoadOptions? Load = null, SoakOptions? Soak = null)
{
    public string? ValidationError(string kind)
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 64 || Name.Any(char.IsControl))
            return "Use a profile name of 1 to 64 characters on one line.";
        if (Players is not { Length: > 0 } || string.Join(",", Players).Length > 1024)
            return "Enter a player schedule of up to 1,024 characters.";
        if (kind == "Load" && Load is { Thresholds: not null } load && Soak == null)
            return new LoadConfiguration(Players, load.HoldSeconds, load.SettleSeconds, load.JoinBatchSize,
                load.JoinIntervalSeconds, Seed, load.Thresholds, GraphicsEnabled).ValidationError();
        if (kind == "Soak" && Soak is { Thresholds: not null } soak && Load == null)
        {
            if (Players is not [>= 2 and <= 4] || soak.DurationMinutes is < 5 or > 120)
                return "Use 2 to 4 players and a duration of 5 to 120 minutes.";
            return soak.Thresholds.ValidationError();
        }
        return "Choose a profile matching this test type.";
    }

    public LoadRequest CreateLoad(string key, string build) =>
        new(key, build, Players, Load!.HoldSeconds, Load.SettleSeconds, Load.JoinBatchSize,
            Load.JoinIntervalSeconds, Seed, Load.Thresholds, GraphicsEnabled);

    public SoakRequest CreateSoak(string key, string build) =>
        new(key, build, Players.Single(), Soak!.DurationMinutes, Seed, Soak.Thresholds, GraphicsEnabled);
}

public sealed class SavedWorkload
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Kind { get; init; } = "";
    public string Name { get; init; } = "";
    public string Definition { get; init; } = "";
}

public sealed record ProfileOption(string Id, string Kind, WorkloadProfile Profile);

public static class WorkloadProfiles
{
    public static async Task<IReadOnlyList<ProfileOption>> ListAsync(ApplicationDbContext db,
        string? kind, CancellationToken ct)
    {
        var rows = await db.WorkloadProfiles.AsNoTracking().Where(x => kind == null || x.Kind == kind)
            .OrderBy(x => x.Name).ToListAsync(ct);
        return rows.Select(row => new ProfileOption(row.Id, row.Kind,
            JsonSerializer.Deserialize<WorkloadProfile>(row.Definition) ??
                throw new JsonException("A workload profile is missing its settings."))).ToArray();
    }

    public static async Task<(string? Id, string? Error)> SaveAsync(ApplicationDbContext db, string kind,
        WorkloadProfile profile, CancellationToken ct)
    {
        if (profile.ValidationError(kind) is { } error) return (null, error);
        profile = profile with { Name = profile.Name.Trim() };
        var item = new SavedWorkload { Kind = kind, Name = profile.Name, Definition = JsonSerializer.Serialize(profile) };
        db.WorkloadProfiles.Add(item);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 })
        {
            db.Entry(item).State = EntityState.Detached;
            return (null, "A profile with that name already exists. Save a new name or delete the old profile first.");
        }
        return (item.Id, null);
    }
}
