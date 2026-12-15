using System.Collections.Concurrent;
using System.Text.Json;
using PlaytestOps.RuntimeStreaming;
using PlaytestOps.Web.Loads;
using PlaytestOps.Web.Streaming;
using Xunit;

namespace ReadinessVerification;

public sealed class TelemetryTests
{
    [Theory]
    [InlineData(0.0, 0.12, 0.88)]
    [InlineData(0.0, 1.057, 0)]
    [InlineData(1.057, 2.12, 0)]
    [InlineData(2.12, 2.25, 0.75)]
    [InlineData(3.0, 6.4, 0)]
    [InlineData(19.05, 20.04, 0)]
    public void SamplingDoesNotWaitAnExtraSecondAfterAnOverrun(double started, double finished, double expected)
    {
        Assert.Equal(expected, LoadMeasurement.SampleDelaySeconds(started, finished, 20), 6);
    }

    [Fact]
    public async Task RuntimeCoalescesWhileDiskIsBlockedAndRetriesAfterFailure()
    {
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new ConcurrentQueue<string>();
        var writer = new ArenaSampleWriter(json =>
        {
            writes.Enqueue(json);
            if (json == "first")
            {
                blocked.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(10));
                throw new IOException("Simulated write failure");
            }
            if (json == "latest") finished.TrySetResult();
        });
        writer.Publish("first");
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 1000; i++) writer.Publish(i.ToString());
            writer.Publish("latest");
            Assert.Equal(["first"], writes.ToArray());
        }
        finally { release.Set(); }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["first", "latest"], writes.ToArray());
    }

    [Fact]
    public async Task SupervisorFlushesABoundedOrderedSidecarOnRelease()
    {
        var temp = Directory.CreateTempSubdirectory("PlaytestOps-Audit-");
        try
        {
            var session = Guid.NewGuid().ToString("N");
            var audit = new StreamingAudit(temp.FullName, session, "player", "build", 1280, 720);
            for (var i = 0; i < 1000; i++)
                audit.Append(new StreamingLog(i, DateTimeOffset.UtcNow, "Info", new string('A', 8192)));
            audit.Dispose();
            await audit.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            var path = Path.Combine(temp.FullName, "App_Data", "Streaming", session, "events.jsonl");
            Assert.InRange(new FileInfo(path).Length, 1L, 1024L * 1024);
            var expected = 0;
            foreach (var line in File.ReadLines(path))
            {
                using var doc = JsonDocument.Parse(line);
                Assert.Equal(expected++, doc.RootElement.GetProperty("sequence").GetInt32());
            }
            Assert.True(expected > 0);
        }
        finally { temp.Delete(true); }
    }
}
