using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PlaytestOps.Web.Soaks;

// One PDH query per graphics-enabled run; all players are measured over the same interval.
internal sealed class WindowsGpuSampler : IDisposable
{
    private const uint FormatDouble = 0x200;
    private const uint MoreData = 0x800007D2;
    private readonly QueryHandle query;
    private readonly Dictionary<int, nint> counters;
    private readonly Dictionary<int, double> readings = [];
    private nint buffer;
    private uint capacity;
    private bool hasBaseline;

    private WindowsGpuSampler(QueryHandle query, Dictionary<int, nint> counters)
    {
        this.query = query;
        this.counters = counters;
    }

    public static WindowsGpuSampler? TryOpen(IEnumerable<SoakParticipant> participants)
    {
        if (!OperatingSystem.IsWindows()) return null;
        QueryHandle? query = null;
        try
        {
            if (PdhOpenQueryW(null, 0, out query) == 0)
            {
                var counters = new Dictionary<int, nint>();
                foreach (var player in participants)
                {
                    if (player.ProcessId is not int pid) continue;
                    var path = $@"\GPU Engine(pid_{pid}_*)\Utilization Percentage";
                    if (PdhAddEnglishCounterW(query, path, 0, out var counter) == 0) counters.Add(pid, counter);
                }
                if (counters.Count > 0) return new(query, counters);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Minimal Windows images may have no performance counter provider.
        }
        query?.Dispose();
        return null;
    }

    public void Collect()
    {
        readings.Clear();
        if (PdhCollectQueryData(query) != 0)
        {
            hasBaseline = false;
            return;
        }
        if (!hasBaseline)
        {
            hasBaseline = true;
            return;
        }
        foreach (var (pid, counter) in counters)
            if (BusiestEngine(counter) is double value) readings.Add(pid, value);
    }

    private double? BusiestEngine(nint counter)
    {
        // PDH returns just the current driver instances. An absent PID, invalid counter
        // or unavailable device has no measurement; real idle engines can report zero.
        uint size = 0;
        if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out _, 0) != MoreData ||
            size == 0 || size > 16 * 1024 * 1024) return null;
        if (capacity < size)
        {
            buffer = buffer == 0 ? Marshal.AllocHGlobal((nint)size) : Marshal.ReAllocHGlobal(buffer, (nint)size);
            capacity = size;
        }
        size = capacity;
        if (PdhGetFormattedCounterArrayW(counter, FormatDouble, ref size, out uint count, buffer) != 0) return null;
        int stride = Marshal.SizeOf<CounterItem>();
        if (count > capacity / stride) return null;
        double? busiest = null;
        for (var i = 0; i < count; i++)
        {
            var entry = Marshal.PtrToStructure<CounterItem>(buffer + i * stride);
            var value = entry.CounterValue.Value;
            // PDH_CSTATUS_VALID_DATA and PDH_CSTATUS_NEW_DATA.
            if (entry.CounterValue.Status > 1 || !double.IsFinite(value) || value < 0) continue;
            // Distinct GPU engines may run simultaneously, so take the busiest engine.
            busiest = Math.Max(busiest ?? 0, Math.Min(value, 100));
        }
        return busiest;
    }

    public double? Utilization(int? pid) => pid.HasValue && readings.TryGetValue(pid.Value, out var value) ? value : null;

    public void Dispose()
    {
        Marshal.FreeHGlobal(buffer);
        buffer = 0;
        query.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue
    {
        public uint Status;
        public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public nint Name;
        public CounterValue CounterValue;
    }

    private sealed class QueryHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public QueryHandle() : base(true) { }
        protected override bool ReleaseHandle() => PdhCloseQuery(handle) == 0;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string? source, nuint userData, out QueryHandle query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(QueryHandle query, string path, nuint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(QueryHandle query);

    [DllImport("pdh.dll", ExactSpelling = true)]
    private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint items);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
}
