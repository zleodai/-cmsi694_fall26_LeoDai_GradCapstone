using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace PlaytestOps.Web.Streaming;

// Bounded, secret-free sidecar history. It is informational and never authorizes
// reconnecting to or terminating a process after the dashboard has restarted.
internal sealed class StreamingAudit : IDisposable
{
    private readonly Channel<StreamingLog> queue = Channel.CreateBounded<StreamingLog>(
        new BoundedChannelOptions(256) { SingleReader = true, AllowSynchronousContinuations = false });
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal Task Completion { get; }
    private const int MaximumBytes = 1024 * 1024;
    public StreamingAudit(string contentRoot, string sessionId, string instanceId, string buildId, int width, int height)
    {
        var root = Path.Combine(contentRoot, "App_Data", "Streaming", sessionId);
        for (var path = root; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Streaming history must use ordinary local directories.");
        Directory.CreateDirectory(root);
        using (var metadata = new FileStream(Path.Combine(root, "session.json"), FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            JsonSerializer.Serialize(metadata, new { sessionId, instanceId, buildId, width, height, startedUtc = DateTimeOffset.UtcNow, protocolVersion = StreamingProtocol.Version });
        var file = new FileStream(Path.Combine(root, "events.jsonl"), FileMode.CreateNew, FileAccess.Write,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        Completion = WriteAsync(file);
    }

    // Called while the supervisor also handles heartbeats. Sidecar I/O must never
    // stall that lock. At saturation keep the bounded, ordered prefix of the audit.
    public void Append(StreamingLog entry)
    {
        if (!queue.Writer.TryWrite(entry)) queue.Writer.TryComplete();
    }

    private async Task WriteAsync(FileStream file)
    {
        try
        {
            await using var writer = new StreamWriter(file, new UTF8Encoding(false));
            var bytes = 0;
            await foreach (var entry in queue.Reader.ReadAllAsync())
            {
                var line = JsonSerializer.Serialize(entry, Json);
                bytes += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
                if (bytes > MaximumBytes) break;
                await writer.WriteLineAsync(line);
                await writer.FlushAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException) { }
        finally { queue.Writer.TryComplete(); }
    }
    public void Dispose() => queue.Writer.TryComplete();
}
