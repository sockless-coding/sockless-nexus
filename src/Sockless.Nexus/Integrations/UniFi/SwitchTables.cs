using System.Net;
using System.Net.NetworkInformation;
using Lextm.SharpSnmpLib;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.UniFi;

/// <summary>
/// What a UniFi switch says over SNMP and its controller doesn't: LLDP neighbours, the forwarding table and the VLANs of ports.
/// Recordings of three families of these switches at the LibreNMS project name their ports in three ways, but all number them
/// like UniFi does. So only the number is used here. Not every model has every table.
/// </summary>
public sealed class SwitchTables
{
    private const string Lldp = "1.0.8802.1.1.2.1.4.1.1.", Bridge = "1.3.6.1.2.1.17.";
    private const int ByMac = 4, PortByMac = 3; // how a neighbour names itself, and its port

    private readonly ILookup<int, NeighbourFact> _neighbours;
    private readonly ILookup<int, (PhysicalAddress Mac, int Table)> _behind;
    private readonly Dictionary<int, int> _native;
    private readonly List<(int Vlan, byte[] Ports)> _members, _untagged;

    public bool IsEmpty => _neighbours.Count + _behind.Count + _native.Count + _members.Count == 0;

    private SwitchTables(ILookup<int, NeighbourFact> neighbours, ILookup<int, (PhysicalAddress, int)> behind, Dictionary<int, int> native, List<(int, byte[])> members, List<(int, byte[])> untagged) =>
        (_neighbours, _behind, _native, _members, _untagged) = (neighbours, behind, native, members, untagged);

    public static async Task<SwitchTables> ReadAsync(IPEndPoint address, string user, string password, CancellationToken ct)
    {
        var snmp = await SnmpSession.OpenAsync(address, user, password, ct);

        // By time, port and a number of the neighbour. The first two of the last three are the same for one that is on for long.
        async Task<Dictionary<(uint, uint, uint), ISnmpData>> NeighbourAsync(int column) =>
            (await snmp.ReadAsync(Lldp + column, ct)).Where(x => x.Row.Length == 3).ToDictionary(x => (x.Row[0], x.Row[1], x.Row[2]), x => x.Value);
        var chassis = await NeighbourAsync(5);
        var (chassisKind, portKind, port, description, name) = chassis.Count == 0 ? ([], [], [], [], []) : (await NeighbourAsync(4), await NeighbourAsync(6), await NeighbourAsync(7), await NeighbourAsync(8), await NeighbourAsync(9));
        var neighbours = chassis.ToLookup(x => (int)x.Key.Item2, x => new NeighbourFact(Named(x.Value, Number(chassisKind.GetValueOrDefault(x.Key)) == ByMac),
            Named(port.GetValueOrDefault(x.Key), Number(portKind.GetValueOrDefault(x.Key)) == PortByMac), Named(description.GetValueOrDefault(x.Key), false), Named(name.GetValueOrDefault(x.Key), false)));

        // By table, which is the VLAN on these, and address. The older kind of table has the address only.
        var forwarding = (await snmp.ReadAsync(Bridge + "7.1.2.2.1.2", ct)).Where(x => x.Row.Length == 7).Select(x => (Port: Number(x.Value), Mac: Mac(x.Row.AsSpan(1)), Table: (int)x.Row[0])).ToList();
        if (forwarding.Count == 0)
            forwarding = [.. (await snmp.ReadAsync(Bridge + "4.3.1.2", ct)).Where(x => x.Row.Length == 6).Select(x => (Number(x.Value), Mac(x.Row), 0))];

        var native = (await snmp.ReadAsync(Bridge + "7.1.4.5.1.1", ct)).Where(x => x.Row.Length == 1 && Number(x.Value) is > 0 and < 4095).ToDictionary(x => (int)x.Row[0], x => Number(x.Value));
        return new(neighbours, forwarding.Where(x => x.Port > 0).ToLookup(x => x.Port, x => (x.Mac, x.Table)), native, await PortsAsync(4), await PortsAsync(5)); // port 0 is the switch itself

        async Task<List<(int, byte[])>> PortsAsync(int column) => // by time and VLAN
            [.. from x in await snmp.ReadAsync($"{Bridge}7.1.4.2.1.{column}", ct) where x.Row.Length == 2 && x.Row[1] is > 0 and < 4095 && x.Value is OctetString select ((int)x.Row[1], ((OctetString)x.Value).GetRaw())];
    }

    /// <summary>Adds what is known about a port to what the controller says about it.</summary>
    public InterfaceFact AddTo(InterfaceFact port, int number, List<VlanFact> vlans)
    {
        var tagged = _members.Where(v => Has(v.Ports, number) && !_untagged.Exists(u => u.Vlan == v.Vlan && Has(u.Ports, number))).Select(v => v.Vlan).Distinct().Order().ToList();
        return port with
        {
            Neighbours = [.. _neighbours[number]], UntaggedVlan = _native.TryGetValue(number, out var native) ? native : null, TaggedVlans = [.. tagged.Where(v => v != native)],
            Behind = [.. _behind[number].Select(x => new SeenFact(x.Mac, vlans.Exists(v => v.Id == x.Table) ? x.Table : null)).Distinct()],
        };
    }

    /// <summary>One bit for each port, the first port in the highest bit.</summary>
    private static bool Has(byte[] ports, int number) => number > 0 && (number - 1) / 8 is var at && at < ports.Length && (ports[at] & (0x80 >> ((number - 1) % 8))) != 0;

    private static int Number(ISnmpData? value) => value switch { Integer32 number => number.ToInt32(), Gauge32 number => (int)Math.Min(number.ToUInt32(), int.MaxValue), _ => 0 };

    private static PhysicalAddress Mac(ReadOnlySpan<uint> parts)
    {
        var bytes = new byte[6];
        for (var i = 0; i < 6; i++)
            bytes[i] = (byte)parts[i];
        return new(bytes);
    }

    /// <summary>An address comes as six bytes, or as text on some models. What a neighbour says is input from a stranger.</summary>
    private static string? Named(ISnmpData? value, bool isMac)
    {
        if (value is not OctetString text)
            return null;
        if (isMac && text.GetRaw() is { Length: 6 } bytes)
            return MacAddress.Format(new(bytes));
        var clean = string.Concat(text.ToString(System.Text.Encoding.UTF8).Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim();
        return clean.Length switch { 0 => null, > 200 => clean[..200], _ => clean };
    }
}
