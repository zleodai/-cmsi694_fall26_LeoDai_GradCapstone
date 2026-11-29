namespace PlaytestOps.Web.Pipelines;

internal static class PipelineEvidence
{
    public static string? LocalReport(string? path)
    {
        if (path == null || path.Any(char.IsControl) || path.Contains('\\')) return null;
        return path.StartsWith("/Builds/", StringComparison.Ordinal) || path.StartsWith("/Soaks?id=", StringComparison.Ordinal)
            || path.StartsWith("/Loads?id=", StringComparison.Ordinal) ? path : null;
    }

    private static bool Allowed(string name) =>
        name.Length is > 0 and <= 128 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
        && Path.GetExtension(name).ToLowerInvariant() is ".log" or ".xml" or ".txt" or ".json";

    public static IReadOnlyList<string> Files(PipelineSettings settings, string runId, string stepId)
    {
        if (!Guid.TryParseExact(runId, "N", out _) || !Guid.TryParseExact(stepId, "N", out _)) return [];
        var folder = new DirectoryInfo(settings.StepDirectory(runId, stepId));
        if (!folder.Exists) return [];
        for (var parent = folder; parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return [];
        return folder.EnumerateFiles().Where(f => Allowed(f.Name) && (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();
    }

    public static string Url(string run, string step, string file) => $"/api/pipelines/runs/{run}/evidence/{step}/{file}";
}
