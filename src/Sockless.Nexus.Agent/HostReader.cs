using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>Reads what this machine is. Whatever can't be read is left out and said, and nothing is changed.</summary>
internal static class HostReader
{
    public static string Version { get; } = typeof(HostReader).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    public static string System { get; } = RuntimeInformation.RuntimeIdentifier;

    public static AgentReport Read()
    {
        List<string> problems = [], notes = [];
        List<InterfaceReport> interfaces = [];
        try
        {
            interfaces = ReadInterfaces();
        }
        catch (Exception e) when (e is NetworkInformationException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"The network interfaces could not be read: {e.Message}");
        }

        HostReport? host = OperatingSystem.IsWindows() ? WindowsHost.Read(notes) : new LinuxHost("/").Read(notes);
        if (host is null && interfaces.Exists(i => i.Form != InterfaceForm.Virtual))
            host = new(); // a container on the network of its host: the interfaces are real
        if (host is not null)
        {
            if (!OperatingSystem.IsWindows())
                Lldp.AddNeighbours(interfaces, notes);
            host = host with { Name = Dns.GetHostName(), Interfaces = interfaces };
        }
        return new() { Version = Version, System = System, Host = host, Networks = [.. OwnNetworks()], Problems = problems, Notes = notes };
    }

    /// <summary>The IPv4 networks of this machine that are small enough to scan, without those that only exist inside it.</summary>
    public static IEnumerable<string> OwnNetworks()
    {
        try
        {
            return [.. Usable().SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && a.PrefixLength is >= AgentProtocol.MinScanPrefix and < 31 && !IsLinkLocal(a.Address))
                .Select(a => Containing(a.Address, a.PrefixLength).ToString()).Distinct()];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    public static IPNetwork Containing(IPAddress address, int prefix)
    {
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(0xFF00 >> Math.Clamp(prefix - i * 8, 0, 8));
        return new(new IPAddress(bytes), prefix);
    }

    private static List<InterfaceReport> ReadInterfaces() => [.. Usable().Select(i =>
    {
        var mac = i.GetPhysicalAddress().GetAddressBytes();
        return new InterfaceReport(i.Name)
        {
            Mac = mac.Length == 6 && mac.Any(b => b != 0) ? string.Join(':', mac.Select(b => b.ToString("x2"))) : null,
            Form = FormOf(i), IsUp = i.OperationalStatus == OperationalStatus.Up,
            SpeedMbps = i.Speed is > 0 and < 1_000_000_000_000 && i.OperationalStatus == OperationalStatus.Up && FormOf(i) == InterfaceForm.Physical ? (int)(i.Speed / 1_000_000) : null,
            Addresses = [.. i.GetIPProperties().UnicastAddresses.Where(a => !IsLinkLocal(a.Address)).Select(a => new IPAddress(a.Address.GetAddressBytes()).ToString())],
        };
        // The real ones first: a bridge has the address of the interface below it.
    }).OrderBy(i => i.Form == InterfaceForm.Virtual).ThenBy(i => i.Name, StringComparer.Ordinal)];

    private static IEnumerable<NetworkInterface> Usable() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(i => i.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) && !IsInside(i.Name)
            && (FormOf(i) != InterfaceForm.Virtual || i.OperationalStatus == OperationalStatus.Up)); // Windows lists dozens that do nothing

    private static bool IsLinkLocal(IPAddress ip) => ip.IsIPv6LinkLocal || IPAddress.IsLoopback(ip) || ip.GetAddressBytes() is [169, 254, _, _];

    /// <summary>Between a machine and its own containers or virtual machines. The same addresses are used inside many machines.</summary>
    internal static bool IsInside(string name) =>
        name.StartsWith("veth", StringComparison.Ordinal) || name.StartsWith("docker", StringComparison.Ordinal) || name.StartsWith("virbr", StringComparison.Ordinal) || name.StartsWith("cni", StringComparison.Ordinal)
        || name.StartsWith("flannel", StringComparison.Ordinal) || name.StartsWith("cali", StringComparison.Ordinal) || name.StartsWith("podman", StringComparison.Ordinal) || name.StartsWith("tap", StringComparison.Ordinal) || name.StartsWith("fwbr", StringComparison.Ordinal) || name.StartsWith("fwpr", StringComparison.Ordinal) || name.StartsWith("fwln", StringComparison.Ordinal)
        || (name.StartsWith("br-", StringComparison.Ordinal) && name.Length == 15 && name[3..].All(char.IsAsciiHexDigitLower))
        || name.Contains("Default Switch") || name.Contains("WSL");

    private static InterfaceForm FormOf(NetworkInterface item)
    {
        if (OperatingSystem.IsWindows())
            return ((string[])["Virtual", "Hyper-V", "VPN", "TAP", "Tunnel", "WAN Miniport", "Bluetooth", "Loopback", "Filter"]).Any(w => item.Description.Contains(w, StringComparison.OrdinalIgnoreCase)) ? InterfaceForm.Virtual
                : item.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? InterfaceForm.Wireless : InterfaceForm.Physical;
        var folder = $"/sys/class/net/{item.Name}";
        return Directory.Exists(folder + "/wireless") ? InterfaceForm.Wireless : Path.Exists(folder + "/device") ? InterfaceForm.Physical : InterfaceForm.Virtual;
    }
}
