#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading;

namespace PlaytestOps.RuntimeStreaming
{
    /// <summary>
    /// Publishes the latest complete load or soak reading without waiting for disk on the game thread.
    /// Each participant has one writer, one in-flight write and at most one pending observation.
    /// </summary>
    public sealed class ArenaSampleWriter
    {
        private readonly object gate = new object();
        private readonly Action<string> write;
        private string? pending;
        private bool writing;

        public ArenaSampleWriter(string instanceDirectory)
        {
            var published = Path.Combine(instanceDirectory, "soak-state.json");
            var temporary = Path.Combine(instanceDirectory, "soak-state.pending");
            var utf8 = new UTF8Encoding(false);
            write = json =>
            {
                File.WriteAllText(temporary, json, utf8);
                if (File.Exists(published)) File.Replace(temporary, published, null);
                else File.Move(temporary, published);
            };
        }

        internal ArenaSampleWriter(Action<string> write) { this.write = write; }

        // Serialize and timestamp on the Unity thread. A delayed write retains its original time,
        // so the dashboard can reject stale data even if the filesystem recovers later.
        public void Publish(string serializedObservation)
        {
            lock (gate)
            {
                pending = serializedObservation;
                if (writing) return;
                writing = ThreadPool.QueueUserWorkItem(Drain);
            }
        }

        private void Drain(object? state)
        {
            while (true)
            {
                string? next;
                lock (gate)
                {
                    next = pending;
                    if (next == null) { writing = false; return; }
                    pending = null;
                }
                try { write(next); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Preserve the previous complete file. A later reading retries, while a
                    // persistent failure leaves an evidence gap and blocks qualification.
                }
            }
        }
    }
}
