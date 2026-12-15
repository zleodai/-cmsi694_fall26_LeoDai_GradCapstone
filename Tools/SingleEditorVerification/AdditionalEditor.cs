using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

// Pair credentials while idle. A second Editor must be rejected before the
// WebSocket upgrade, even when the first has a pending correlated request.
internal sealed class AdditionalEditor(string projectId, string token)
{
    public string ProjectId { get; } = projectId;

    public static async Task<AdditionalEditor> PrepareAsync(HttpClient client)
    {
        var page = await client.GetStringAsync("/Editors");
        var anti = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        using var generated = await client.PostAsync("/Editors?handler=PairingCode",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = anti }));
        generated.EnsureSuccessStatusCode();
        var code = Regex.Match(await generated.Content.ReadAsStringAsync(), "id=\"pairing-code\">([^<]+)").Groups[1].Value;
        var projectId = Guid.NewGuid().ToString("N");
        using var paired = await client.PostAsJsonAsync("/api/editor/pair",
            new { code, projectId, projectName = "Other Editor fixture", unityVersion = "6000.6.0f1" });
        paired.EnsureSuccessStatusCode();
        using var receipt = JsonDocument.Parse(await paired.Content.ReadAsStringAsync());
        return new(projectId, receipt.RootElement.GetProperty("token").GetString()!);
    }

    public async Task<bool> IsBlockedAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/editor/connect");
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.TryAddWithoutValidation("Connection", "Upgrade");
        request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        request.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
        request.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", Convert.ToBase64String(Guid.NewGuid().ToByteArray()));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        return response.StatusCode == HttpStatusCode.Conflict;
    }
}
