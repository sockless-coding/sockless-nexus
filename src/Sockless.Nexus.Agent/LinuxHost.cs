using System.Text.Json;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>Reads what the kernel shows in files. No command is run, and nothing needs root except the serial number.</summary>
/// <param name="root">Another folder in tests.</param>
internal sealed class LinuxHost(string root)
{
    private const string IdentityFile = "identity.json";

    /// <summary>
    /// Containers see the serial number and disks of the machine below them. Those are not theirs: Nexus would take a container for its host.
    /// </summary>
    public bool IsContainer => File.Exists(At("run/systemd/container")) || IsApplicationContainer;
    private bool IsApplicationContainer => File.Exists(At(".dockerenv")) || File.Exists(At("run/.containerenv")) || (root == "/" && Environment.GetEnvironmentVariable("NEXUS_AGENT_DATA") is not null);

    /// <summary>Null in a container for one application. One with a whole system in it, such as LXC, is a device.</summary>
    public HostReport? Read(List<string> notes)
    {
        if (IsApplicationContainer)
        {
            notes.Add("It runs in a container, so it can't see the hardware.");
            return null;
        }
        var software = Lines("etc/os-release").FirstOrDefault(l => l.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))?[12..].Trim('"');
        if (IsContainer)
            return new() { Software = software };

        var identity = ReadIdentity();
        var isBoard = !Directory.Exists(At("sys/class/dmi/id")); // such as a Raspberry Pi
        if (!isBoard && identity.SystemId is null)
            notes.Add("The serial number could not be read, because that needs root.");
        var (maker, model) = isBoard ? (null, Text("proc/device-tree/model")) : (Dmi("sys_vendor"), Dmi("product_name"));
        var memory = Lines("proc/meminfo").FirstOrDefault(l => l.StartsWith("MemTotal:", StringComparison.Ordinal))?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cpu = Lines("proc/cpuinfo").Where(l => l.Contains(':')).Select(l => l.Split(':', 2, StringSplitOptions.TrimEntries)).ToList();
        return new()
        {
            Form = FormOf(maker, model, Dmi("chassis_type")), Manufacturer = maker, Model = model, Software = software,
            SerialNumber = isBoard ? Text("proc/device-tree/serial-number") : identity.SerialNumber, SystemId = Guid.TryParse(identity.SystemId, out var id) ? id : null,
            Processor = cpu.Find(p => p[0] == "model name")?[1], Cores = cpu.Count(p => p[0] == "processor") is var cores and > 0 ? cores : null,
            MemoryBytes = memory is [_, var kilobytes, ..] && long.TryParse(kilobytes, out var size) ? size * 1024 : null, Disks = Disks(),
        };
    }

    public static HostForm FormOf(string? maker, string? model, string? chassis) =>
        (maker is not null && (maker.StartsWith("QEMU", StringComparison.Ordinal) || maker.StartsWith("VMware", StringComparison.Ordinal) || maker is "innotek GmbH" or "Xen" or "Bochs")) || model is "Virtual Machine" or "KVM" ? HostForm.VirtualMachine
            : chassis switch
            {
                "17" or "23" or "25" or "28" or "29" => HostForm.Server, // rack and blade
                "8" or "9" or "10" or "11" or "14" or "30" or "31" or "32" => HostForm.Computer, // everything with a battery
                _ => HostForm.Unknown, // a tower can be either
            };

    /// <summary>See <see cref="AgentConfig.HandOver"/>.</summary>
    public void HandOverIdentity(string folder)
    {
        if (IsContainer)
            return;
        using var file = new FileStream(Path.Combine(folder, IdentityFile), FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(file, new Identity(Dmi("product_serial"), Dmi("product_uuid")), AgentJson.Default.Identity);
    }

    private Identity ReadIdentity()
    {
        if (AgentConfig.RuntimeFolder is { } folder && root == "/" && Path.Combine(folder, IdentityFile) is var path && File.Exists(path))
            return JsonSerializer.Deserialize(File.ReadAllText(path), AgentJson.Default.Identity) ?? new(null, null);
        return new(Dmi("product_serial"), Dmi("product_uuid"));
    }

    private List<DiskReport> Disks()
    {
        List<DiskReport> disks = [];
        foreach (var folder in Folders("sys/block"))
        {
            var name = Path.GetFileName(folder);
            // Without a device behind it, it is a part of another one: LVM, RAID, ZFS, loop.
            if (!Path.Exists(Path.Combine(folder, "device")) || name.StartsWith("sr", StringComparison.Ordinal) || name.StartsWith("fd", StringComparison.Ordinal)
                || !long.TryParse(Text($"sys/block/{name}/size"), out var sectors) || sectors == 0)
                continue;
            var udev = Text($"sys/block/{name}/dev") is { } number ? Lines($"run/udev/data/b{number}") : [];
            var serial = Text($"sys/block/{name}/device/serial") ?? udev.FirstOrDefault(l => l.StartsWith("E:ID_SERIAL_SHORT=", StringComparison.Ordinal))?[18..];
            disks.Add(new(name, Text($"sys/block/{name}/device/model"), serial, sectors * 512, Text($"sys/block/{name}/queue/rotational") switch { "0" => true, "1" => false, _ => null }));
        }
        return [.. disks.OrderBy(d => d.Name, StringComparer.Ordinal)];
    }

    private string At(string path) => Path.Combine(root, path);
    private string? Dmi(string name) => Text("sys/class/dmi/id/" + name);

    private string? Text(string path) => string.Join('\n', Lines(path)).Trim('\0', ' ', '\n') is { Length: > 0 } text ? text : null;

    private string[] Lines(string path)
    {
        try
        {
            return File.ReadAllLines(At(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private string[] Folders(string path)
    {
        try
        {
            return Directory.GetDirectories(At(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
