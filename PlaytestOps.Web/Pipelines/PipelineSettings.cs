using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PlaytestOps.Web.Pipelines;

public sealed class PipelineSettings
{
    public IReadOnlyList<PipelineBinding> Bindings { get; }
    public string EvidenceRoot { get; }
    public TimeSpan PollInterval { get; }
    public TimeSpan ActionTimeout { get; }

    public PipelineSettings(IConfiguration config, IHostEnvironment host)
    {
        Bindings = config.GetSection("Pipelines:Bindings").Get<PipelineBinding[]>() ?? [];
        EvidenceRoot = Path.GetFullPath(config["Pipelines:EvidenceRoot"] ?? "App_Data/pipeline-evidence", host.ContentRootPath);
        PollInterval = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Pipelines:PollSeconds", 10), 1, 3600));
        ActionTimeout = TimeSpan.FromMinutes(Math.Clamp(config.GetValue("Pipelines:ActionTimeoutMinutes", 180), 15, 1440));
        if (Bindings.Select(b => b.Id).Distinct().Count() != Bindings.Count)
            throw new InvalidOperationException("Pipeline binding IDs must be unique.");
        foreach (var b in Bindings)
        {
            if (string.IsNullOrWhiteSpace(b.Id) || string.IsNullOrWhiteSpace(b.ProjectId) || string.IsNullOrWhiteSpace(b.Repository)
                || !Path.IsPathFullyQualified(b.Workspace) || !Path.IsPathFullyQualified(b.UnityExe)
                || b.Branches is not { Length: > 0 } || b.Branches.Any(string.IsNullOrWhiteSpace)
                || b.Branches.Distinct(StringComparer.OrdinalIgnoreCase).Count() != b.Branches.Length)
                throw new InvalidOperationException($"Invalid pipeline binding {b.Id}.");
            if (Bindings.Any(other => !ReferenceEquals(b, other) && string.Equals(b.Repository, other.Repository, StringComparison.OrdinalIgnoreCase)
                && !b.Branches.SequenceEqual(other.Branches, StringComparer.Ordinal)))
                throw new InvalidOperationException("Bindings for one repository must agree on branch promotion order.");
        }
    }

    public PipelineBinding? Find(string id) => Bindings.SingleOrDefault(b => b.Id == id);

    public static string Identity(PipelineBinding b) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(b))));

    public string StepDirectory(string runId, string stepId) => Path.Combine(EvidenceRoot, runId, stepId);

    internal static bool ValidTestFilter([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? filter) =>
        !string.IsNullOrWhiteSpace(filter) && filter.Length <= 1024 && !filter.StartsWith('-') &&
        !filter.Contains('"') && !filter.Any(char.IsControl);

    public static string? Validate(PipelineRuleInput input, PipelineBinding? b)
    {
        if (b == null || Array.IndexOf(b.Branches, input.Branch) < 0) return "Select a configured binding and branch.";
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 128) return "Enter a rule name of up to 128 characters.";
        if (input.Steps is not { Length: >= 1 and <= 100 }) return "Choose between 1 and 100 ordered steps.";
        bool built = false;
        for (int i = 0; i < input.Steps.Length; i++)
        {
            var s = input.Steps[i];
            if (s == null || s.Kind is not ("EditMode" or "PlayMode" or "Style" or "Build" or "Load" or "Soak" or "Promote"))
                return "Unknown pipeline step.";
            if (s.Filter?.Length > 1024 || s.Filter?.Any(char.IsControl) == true) return "Invalid test filter.";
            if (s.Kind is "EditMode" or "PlayMode" && !ValidTestFilter(s.Filter))
                return $"Enter a {s.Kind} test filter without a leading hyphen or double quotes.";
            if (s.Kind == "Build") built = true;
            if (s.Kind is "Load" or "Soak" && !built) return "Add a build before a load or soak step.";
            if (s.Profile is { } profile)
            {
                if (profile.ValidationError(s.Kind) is { } error) return error;
                if (s.Players is null || !s.Players.SequenceEqual(profile.Players) ||
                    (profile.Soak is { } soak && soak.DurationMinutes != s.Minutes))
                    return "Player counts and duration must match the selected workload profile.";
            }
            if (s.Kind == "Load" && s.Players != null && (s.Players.Length == 0 || s.Players[0] < 2 || s.Players.Zip(s.Players.Skip(1)).Any(p => p.First >= p.Second)))
                return "Choose increasing load waves starting with at least two players.";
            if (s.Kind == "Soak" && (s.Minutes is < 5 or > 120 || s.Players != null && s.Players is not [>= 2 and <= 4]))
                return "Choose two to four soak players and a duration of 5 to 120 minutes.";
            if (s.Kind == "Promote" && (i == 0 || i != input.Steps.Length - 1 ||
                Array.IndexOf(b.Branches, s.Target) <= Array.IndexOf(b.Branches, input.Branch)))
                return "Promotion must follow passing gates, be last, and target a later configured branch.";
        }
        return null;
    }
}
