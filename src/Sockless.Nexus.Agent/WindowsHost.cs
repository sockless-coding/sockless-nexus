using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>Reads what Windows shows to every user. No rights are needed, not even for the serial number.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsHost
{
    private const string CurrentVersion = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public static HostReport Read(List<string> notes)
    {
        var board = Smbios.Parse(FirmwareTable());
        if (board.SystemId is null)
            notes.Add("The serial number could not be read from the firmware.");
        var isServer = Registry.GetValue(CurrentVersion, "InstallationType", null) is string type && type.StartsWith("Server", StringComparison.Ordinal);
        var form = LinuxHost.FormOf(board.Manufacturer, board.Model, board.Chassis.ToString());
        return new()
        {
            Form = form != HostForm.Unknown ? form : isServer ? HostForm.Server : HostForm.Computer,
            Manufacturer = board.Manufacturer, Model = board.Model, SerialNumber = board.SerialNumber, SystemId = board.SystemId, Software = Software(),
            Processor = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string)?.Trim(),
            Cores = Environment.ProcessorCount, MemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes, Disks = Disks(),
        };
    }

    private static string Software()
    {
        var build = Environment.OSVersion.Version.Build;
        var name = Registry.GetValue(CurrentVersion, "ProductName", null) as string ?? "Windows";
        if (build >= 22000)
            name = name.Replace("Windows 10", "Windows 11"); // Windows 11 still calls itself 10 here
        return Registry.GetValue(CurrentVersion, "DisplayVersion", null) is string display ? $"{name} {display} (build {build})" : $"{name} (build {build})";
    }

    private static byte[] FirmwareTable()
    {
        const uint Rsmb = 0x52534D42;
        var size = GetSystemFirmwareTable(Rsmb, 0, null, 0);
        var table = new byte[size];
        return size > 0 && GetSystemFirmwareTable(Rsmb, 0, table, size) == size ? table : [];
    }

    private static List<DiskReport> Disks()
    {
        const uint QueryProperty = 0x2D1400, GetGeometry = 0x700A0;
        List<DiskReport> disks = [];
        for (var i = 0; i < 32; i++)
        {
            // Opened without the right to read or write: this only asks what the disk is.
            using var disk = CreateFile($@"\\.\PhysicalDrive{i}", 0, 3, 0, 3, 0, 0);
            if (disk.IsInvalid)
                continue;
            byte[] geometry = new byte[256], device = new byte[1024], seek = new byte[12];
            if (!DeviceIoControl(disk, GetGeometry, null, 0, geometry, geometry.Length, out _, 0) || !DeviceIoControl(disk, QueryProperty, new byte[12], 12, device, device.Length, out _, 0))
                continue;
            string? Text(int at) => BinaryPrimitives.ReadInt32LittleEndian(device.AsSpan(at)) is var start and > 0 && start < device.Length
                ? Encoding.ASCII.GetString(device.AsSpan(start)[..Math.Max(0, device.AsSpan(start).IndexOf((byte)0))]).Trim() is { Length: > 0 } text ? text : null : null;
            var query = new byte[12];
            query[0] = 7; // whether seeking takes time
            var hasSeek = DeviceIoControl(disk, QueryProperty, query, 12, seek, seek.Length, out _, 0);
            disks.Add(new($"Disk {i}", Text(16), Text(24), BinaryPrimitives.ReadInt64LittleEndian(geometry.AsSpan(24)), hasSeek ? seek[8] == 0 : null));
        }
        return disks;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetSystemFirmwareTable(uint provider, uint table, [Out] byte[]? buffer, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, [Out] byte[] output, int outputSize, out int returned, nint overlapped);
}

/// <summary>What the firmware says about the machine, from the raw table that Windows gives.</summary>
internal sealed record Smbios(string? Manufacturer, string? Model, string? SerialNumber, Guid? SystemId, int Chassis)
{
    public static Smbios Parse(ReadOnlySpan<byte> table)
    {
        var result = new Smbios(null, null, null, null, 0);
        var at = 8; // the header that Windows puts in front
        while (at + 4 <= table.Length && table[at + 1] >= 4 && at + table[at + 1] <= table.Length)
        {
            var (type, length) = (table[at], table[at + 1]);
            var fixedPart = table.Slice(at, length);
            List<string> strings = [];
            var end = at + length;
            while (end < table.Length && table[end] != 0)
            {
                var size = table[end..].IndexOf((byte)0);
                if (size < 0)
                    return result;
                strings.Add(Encoding.UTF8.GetString(table.Slice(end, size)).Trim());
                end += size + 1;
            }
            string? Text(byte number) => number > 0 && number <= strings.Count && strings[number - 1] != "" ? strings[number - 1] : null;
            if (type == 1 && length >= 0x18)
                result = result with { Manufacturer = Text(fixedPart[4]), Model = Text(fixedPart[5]), SerialNumber = Text(fixedPart[7]), SystemId = new Guid(fixedPart.Slice(8, 16)) };
            else if (type == 3 && length >= 6)
                result = result with { Chassis = fixedPart[5] & 0x7F };
            else if (type == 127)
                break;
            at = end + (strings.Count == 0 ? 2 : 1);
        }
        return result;
    }
}
