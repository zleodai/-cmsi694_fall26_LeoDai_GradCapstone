using System.Security.Cryptography;
using System.Text.Json;

namespace PlaytestOps.Web.Bridge;

internal static class BuildManifestArtifacts
{
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();

    internal static IEnumerable<(string Path, JsonElement Entry)> Read(JsonElement manifest)
    {
        var artifacts = manifest.GetProperty("artifacts");
        if (artifacts.ValueKind != JsonValueKind.Array || artifacts.GetArrayLength() > 10000)
            throw new InvalidDataException("The build manifest has an invalid artifact list.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in artifacts.EnumerateArray())
        {
            var relative = entry.GetProperty("path").GetString() ?? "";
            if (relative.Length is 0 or > 2048 || relative.Contains('\\') || relative.Contains(':') ||
                relative.Split('/').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny(InvalidNameCharacters) >= 0) || !seen.Add(relative))
                throw new InvalidDataException("The build manifest has an unsafe or duplicate artifact path.");
            yield return (relative, entry);
        }
    }

    internal static async Task VerifyContentsAsync(FileStream file, JsonElement entry, bool requireHash, CancellationToken ct)
    {
        var relative = entry.GetProperty("path").GetString();
        if (entry.GetProperty("bytes").GetInt64() != file.Length)
            throw new InvalidDataException($"Build artifact '{relative}' changed in size.");
        var expected = entry.TryGetProperty("sha256", out var digest) ? digest.GetString() : null;
        if (string.IsNullOrEmpty(expected) && !requireHash) return;
        if (expected?.Length != 64 || !expected.All(Uri.IsHexDigit))
            throw new InvalidDataException($"Build artifact '{relative}' has a missing or invalid SHA-256 hash.");
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Build artifact '{relative}' failed SHA-256 validation.");
    }
}
