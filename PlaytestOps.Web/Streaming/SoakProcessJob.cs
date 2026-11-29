using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PlaytestOps.Web.Streaming;

// Each unattended run owns a private Windows job. Assign it during CreateProcess so
// a coordinator crash cannot leave a player in the interval between launch and assignment.
internal sealed class SoakProcessJob : IDisposable
{
    private readonly SafeFileHandle handle;

    public SoakProcessJob()
    {
        handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid) throw new Win32Exception();
        var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 /* KILL_ON_JOB_CLOSE */ } };
        if (!SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
        {
            var error = new Win32Exception();
            handle.Dispose();
            throw error;
        }
    }

    internal StreamingOwnedProcess Start(ProcessStartInfo info)
    {
        nuint bytes = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref bytes);
        if (bytes == 0) throw new Win32Exception();
        var attributes = Marshal.AllocHGlobal(checked((nint)bytes));
        var jobPtr = Marshal.AllocHGlobal(IntPtr.Size);
        var envPtr = IntPtr.Zero;
        var initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes)) throw new Win32Exception();
            initialized = true;
            Marshal.WriteIntPtr(jobPtr, handle.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, 0x2000D /* JOB_LIST */, jobPtr, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            var environmentBlock = string.Join('\0', info.Environment.Where(pair => pair.Value is not null)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";
            envPtr = Marshal.StringToHGlobalUni(environmentBlock);
            var startup = new StartupEx { Info = new StartupInfo { Size = Marshal.SizeOf<StartupEx>() }, Attributes = attributes };
            var arguments = new StringBuilder(string.Join(' ', info.ArgumentList.Prepend(info.FileName).Select(Quote)));
            const uint flags = 0x80000 /* EXTENDED_STARTUPINFO_PRESENT */ | 0x400 /* CREATE_UNICODE_ENVIRONMENT */ | 0x8000000 /* CREATE_NO_WINDOW */;
            if (!CreateProcessW(info.FileName, arguments, IntPtr.Zero, IntPtr.Zero, false, flags, envPtr,
                    info.WorkingDirectory, ref startup, out var child)) throw new Win32Exception();
            using var rootProcess = new SafeFileHandle(child.Process, true);
            using var rootThread = new SafeFileHandle(child.Thread, true);
            var process = Process.GetProcessById(child.ProcessId);
            try { return new StreamingOwnedProcess(process); }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(attributes);
            Marshal.FreeHGlobal(attributes);
            Marshal.FreeHGlobal(jobPtr);
            Marshal.FreeHGlobal(envPtr);
            GC.KeepAlive(handle);
        }
    }

    private static string Quote(string argument)
    {
        // All arguments are engine-owned Windows filenames, switches or integers.
        // A double quote cannot be part of these values, and quoting a trailing
        // backslash requires doubling it for the Windows argument parser.
        if (argument.Contains('"')) throw new ArgumentException("Invalid Windows player argument.");
        var trimmed = argument.TrimEnd('\\');
        return "\"" + trimmed + new string('\\', (argument.Length - trimmed.Length) * 2) + "\"";
    }

    public async Task FinishAsync()
    {
        var count = ActiveProcesses();
        if (count == 0) return;
        // A Unity crash handler or another helper may outlive its root player.
        if (!TerminateJobObject(handle, 1)) throw new Win32Exception();
        while (ActiveProcesses() != 0) await Task.Delay(50);
    }

    private uint ActiveProcesses()
    {
        if (!QueryInformationJobObject(handle, 1, out var info, (uint)Marshal.SizeOf<Accounting>(), IntPtr.Zero))
            throw new Win32Exception();
        return info.Active;
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, Total, Active, Terminated;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedBytes, Stdin, Stdout, Stderr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupEx { public StartupInfo Info; public IntPtr Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int type, out Accounting info, uint size, IntPtr length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr length);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateProcessW(string application, StringBuilder arguments, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string directory, ref StartupEx startup, out ProcessInfo process);
}
