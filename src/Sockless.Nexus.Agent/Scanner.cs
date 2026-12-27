using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>
/// Finds what is in a network this machine is in itself, by asking the system for the MAC address of every address. No port is
/// tried, and no rights are needed. What sleeps doesn't answer.
/// </summary>
internal static partial class Scanner
{
    private const int Batch = 256;

    /// <param name="wanted">From Nexus. Anything this machine isn't in is refused, whatever Nexus says.</param>
    public static async Task ScanAsync(IReadOnlyCollection<string> wanted, AgentReport report, CancellationToken ct)
    {
        foreach (var text in wanted)
        {
            if (!report.Networks.Contains(text) || !IPNetwork.TryParse(text, out var network) || network.PrefixLength < AgentProtocol.MinScanPrefix)
            {
                report.Problems.Add($"{text} was not scanned: this agent is not in it.");
                continue;
            }
            try
            {
                foreach (var part in Hosts(network).Chunk(Batch))
                    report.Seen.AddRange(OperatingSystem.IsWindows() ? await AskWindowsAsync(part, ct) : await AskLinuxAsync(part, ct));
            }
            catch (Exception e) when (e is SocketException or IOException or UnauthorizedAccessException)
            {
                report.Problems.Add($"{text} could not be scanned: {e.Message}");
            }
        }
    }

    /// <summary>Without the address of the network itself and the one for everybody.</summary>
    public static IEnumerable<IPAddress> Hosts(IPNetwork network)
    {
        var first = BinaryPrimitives.ReadUInt32BigEndian(network.BaseAddress.GetAddressBytes());
        for (uint i = 1; i < (1u << (32 - network.PrefixLength)) - 1; i++)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, first + i);
            yield return new(bytes);
        }
    }

    /// <summary>An empty packet to the port for things to throw away makes the kernel look for the address.</summary>
    private static async Task<List<SeenAddress>> AskLinuxAsync(IPAddress[] addresses, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        foreach (var address in addresses)
        {
            try
            {
                socket.SendTo([], new IPEndPoint(address, 9));
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.HostUnreachable or SocketError.ConnectionRefused)
            {
                // An answer to an earlier one. This socket hears them all.
            }
            await Task.Delay(5, ct); // no flood
        }
        await Task.Delay(TimeSpan.FromSeconds(10), ct); // until what was known before and is gone now is forgotten
        var asked = addresses.Select(a => a.ToString()).ToHashSet();
        return [.. ParseArp(await File.ReadAllLinesAsync("/proc/net/arp", ct)).Where(s => asked.Contains(s.Ip))];
    }

    public static IEnumerable<SeenAddress> ParseArp(IEnumerable<string> lines) =>
        from line in lines.Skip(1)
        let part = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        where part.Length >= 4 && part[2].StartsWith("0x", StringComparison.Ordinal) && (Convert.ToInt32(part[2], 16) & 2) != 0 && part[3] != "00:00:00:00:00:00"
        select new SeenAddress(part[3], part[0]);

    [SupportedOSPlatform("windows")]
    private static async Task<List<SeenAddress>> AskWindowsAsync(IPAddress[] addresses, CancellationToken ct)
    {
        List<SeenAddress> seen = [];
        await Parallel.ForEachAsync(addresses, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct }, async (address, _) =>
        {
            await Task.Yield();
            var mac = new byte[8];
            var length = mac.Length;
            if (SendARP(BitConverter.ToUInt32(address.GetAddressBytes()), 0, mac, ref length) == 0 && length == 6)
                lock (seen)
                    seen.Add(new(string.Join(':', mac.Take(6).Select(b => b.ToString("x2"))), address.ToString()));
        });
        return seen;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int SendARP(uint destination, uint source, [Out] byte[] mac, ref int length);
}
