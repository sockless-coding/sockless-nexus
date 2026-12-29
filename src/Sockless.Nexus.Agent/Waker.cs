using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>Wakes another device over the network. Its network card listens for its own address while the rest is off. Nothing answers.</summary>
internal static class Waker
{
    /// <summary>The packet has no answer, so one that gets lost would go unnoticed.</summary>
    private const int Times = 3;

    /// <param name="own">The networks of this machine. Anything else is refused, whatever Nexus says.</param>
    /// <exception cref="AgentException">Nothing was sent.</exception>
    public static void Wake(WakeTarget target, IEnumerable<string> own)
    {
        if (!PhysicalAddress.TryParse(target.Mac, out var mac) || mac.GetAddressBytes() is not { Length: 6 } address || (address[0] & 1) != 0)
            throw new AgentException("That is not the MAC address of a device.");
        if (!own.Contains(target.Network) || !IPNetwork.TryParse(target.Network, out var network) || network.BaseAddress.AddressFamily != AddressFamily.InterNetwork)
            throw new AgentException($"This machine is not in {target.Network}.");
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            for (var i = 0; i < Times; i++)
                socket.SendTo(Packet(address), new IPEndPoint(Everybody(network), 9)); // the port for things to throw away
        }
        catch (SocketException e)
        {
            throw new AgentException($"The packet could not be sent: {e.Message}", e);
        }
    }

    /// <summary>Six times 255, and then the address sixteen times.</summary>
    public static byte[] Packet(byte[] mac) => [255, 255, 255, 255, 255, 255, .. Enumerable.Repeat(mac, 16).SelectMany(m => m)];

    /// <summary>The address of a network that every device in it hears. The system sends it out where that network is.</summary>
    public static IPAddress Everybody(IPNetwork network)
    {
        var bytes = network.BaseAddress.GetAddressBytes();
        BinaryPrimitives.WriteUInt32BigEndian(bytes, BinaryPrimitives.ReadUInt32BigEndian(bytes) | (uint)((1UL << (32 - network.PrefixLength)) - 1));
        return new(bytes);
    }
}
