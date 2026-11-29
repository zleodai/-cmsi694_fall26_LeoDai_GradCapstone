using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace PlaytestOps.Web.Comparisons;

public sealed record MachineSetup
{
    public string? MachineId { get; init; }
    public string OperatingSystem { get; init; } = "";
    public string? CpuModel { get; init; }
    public int LogicalProcessors { get; init; }
    public long? PhysicalMemoryBytes { get; init; }
    public string? GpuModels { get; init; }

    public static MachineSetup? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<MachineSetup>(json); }
        catch (JsonException) { return null; }
    }

    public static MachineSetup Capture()
    {
        var setup = new MachineSetup
        {
            OperatingSystem = $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
            LogicalProcessors = Environment.ProcessorCount
        };
        if (!System.OperatingSystem.IsWindows()) return setup;

        var machineGuid = ReadRegistryString(@"SOFTWARE\Microsoft\Cryptography", "MachineGuid");
        return setup with
        {
            MachineId = Guid.TryParse(machineGuid, out var id) && id != Guid.Empty
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"PlaytestOps:machine:v1:{id:N}")))[..32]
                : null,
            CpuModel = ReadRegistryString(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString"),
            PhysicalMemoryBytes = InstalledMemoryBytes(),
            GpuModels = DisplayAdapterModels()
        };
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadRegistryString(string path, string name)
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(path);
            return key?.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static long? InstalledMemoryBytes()
    {
        return GetPhysicallyInstalledSystemMemory(out var kib) && kib is > 0 and <= (long.MaxValue / 1024)
            ? (long)kib * 1024 : null;
    }

    private static string? DisplayAdapterModels()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (uint index = 0; ; index++)
            {
                var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(null, index, ref device, 0)) break;
                const uint mirroringDriver = 0x8;
                if ((device.Flags & mirroringDriver) == 0 && !string.IsNullOrWhiteSpace(device.Description))
                    names.Add(device.Description.Trim());
            }
        }
        // Minimal Windows installations can omit desktop display APIs.
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? DeviceKey;
    }
}
