using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lextm.SharpSnmpLib;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Snmp;

/// <summary>
/// Ports, VLANs, forwarding table and LLDP neighbours of any switch with SNMPv3. Only from standard tables (IF-MIB, BRIDGE-MIB,
/// Q-BRIDGE-MIB, LLDP-MIB, ENTITY-MIB, IP-MIB), so it knows nothing about vendors.
/// </summary>
public sealed class SnmpCollector : ICollector
{
    private const string System = "1.3.6.1.2.1.1.", Interfaces = "1.3.6.1.2.1.2.2.1.", More = "1.3.6.1.2.1.31.1.1.1.", Bridge = "1.3.6.1.2.1.17.", Entity = "1.3.6.1.2.1.47.1.1.1.1.", LldpPorts = "1.0.8802.1.1.2.1.3.7.1.";
    private const string Sha256 = "sha256", Encryption = "encryption";
    private const int Ethernet = 6, Gigabit = 117, Bundle = 161, Chassis = 3; // types of interfaces and parts

    public SourceKind Kind => SourceKind.Snmp;
    public string Label => "Switch over SNMP";
    public string AddressHint => "switch.example.com. UDP port 161 is used when there is none.";
    public string[] Steps =>
    [
        "Only for switches that have no source of their own here. UniFi switches are read through UniFi Network, and Juniper EX over NETCONF.",
        "Turn on SNMPv3 on the switch, with a user for Nexus that may only read. Choose signed and encrypted messages (authPriv), with SHA and AES-128.",
        "Turn versions 1 and 2c off. They send their password in the clear, so Nexus doesn't use them.",
        "Let only Nexus reach the switch on UDP port 161.",
    ];
    public SourceField[] Fields =>
    [
        new("user", "User", "The one made for Nexus"),
        new("password", "Password", "Signs the messages. Some switches call it the authentication password. It is never sent itself.", Secret: true),
        new(Encryption, "Password for encryption", "Some switches call it the privacy password. When the switch has one for both, enter the same.", Secret: true),
        new(Sha256, "Sign with SHA-256", "Choose this when the switch is set to SHA-256. Otherwise Nexus uses SHA-1, which every switch with SNMPv3 knows.", IsFlag: true),
    ];

    public string? ParseAddress(string text)
    {
        text = text.Trim();
        if (!text.Contains("://"))
            text = "snmp://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri is { Scheme: "snmp", UserInfo: "" } && uri.Host != "" ? $"snmp://{uri.Host}:{(uri.Port > 0 ? uri.Port : 161)}/" : null;
    }

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        var snmp = await SnmpSession.OpenAsync(await ResolveAsync(new(connection.Address), ct), new(connection["user"], connection["password"], connection[Encryption], connection[Sha256] == "true"), ct);

        async Task<Dictionary<int, ISnmpData>> ColumnAsync(string column) => (await snmp.ReadAsync(column, ct)).Where(x => x.Row.Length == 1).ToDictionary(x => (int)x.Row[0], x => x.Value);
        async Task<string?> OneAsync(string column) => SwitchTables.Named((await snmp.ReadAsync(column, ct)).FirstOrDefault().Value, false);

        // Its own address says which switch this is. Without it there is nothing to store the rest under.
        if (Mac((await snmp.ReadAsync(Bridge + "1.1", ct)).FirstOrDefault().Value) is not { } own || MacAddress.IsShared(own))
            throw new SourceException("It didn't say which switch it is. It may be no switch, or the user may not read everything.");

        var snapshot = new Snapshot();
        var (type, mac, admin, state) = (await ColumnAsync(Interfaces + 3), await ColumnAsync(Interfaces + 6), await ColumnAsync(Interfaces + 7), await ColumnAsync(Interfaces + 8));
        var (description, name, speed, alias) = (await ColumnAsync(Interfaces + 2), await ColumnAsync(More + 1), await ColumnAsync(More + 15), await ColumnAsync(More + 18));
        if (type.Count == 0)
            throw new SourceException("It listed no ports. May the user read everything?");
        var addresses = (await snmp.ReadAsync("1.3.6.1.2.1.4.20.1.2", ct)).Where(x => x.Row.Length == 4)
            .Select(x => (At: SwitchTables.Number(x.Value), Ip: new IPAddress(x.Row.Select(part => (byte)part).ToArray()))).Where(x => !IPAddress.IsLoopback(x.Ip)).ToLookup(x => x.At, x => new AddressFact(x.Ip, Assignment.Static));

        // The other tables have numbers of their own for the ports.
        var numbers = (await ColumnAsync(Bridge + "1.4.1.2")).GroupBy(x => SwitchTables.Number(x.Value)).ToDictionary(g => g.Key, g => g.First().Key);
        var vlans = (await ColumnAsync(Bridge + "7.1.4.3.1.1")).Where(v => v.Key is > 0 and < 4095).OrderBy(v => v.Key).Select(v => new VlanFact(v.Key, SwitchTables.Named(v.Value, false) ?? $"VLAN {v.Key}")).ToList();
        var tables = await SwitchTables.ReadAsync(snmp, ct);
        // It has at least seen the address that Nexus asks from, or that of the router in between.
        if (!tables.HasForwarding)
            snapshot.Problems.Add("Its forwarding table is empty, so what is behind its ports is not known. May the user read everything?");
        var (lldpKind, lldpName, lldpDescription) = (await ColumnAsync(LldpPorts + 2), await ColumnAsync(LldpPorts + 3), await ColumnAsync(LldpPorts + 4));

        List<InterfaceFact> interfaces = [];
        foreach (var (at, value) in type.OrderBy(t => t.Key))
        {
            var kind = SwitchTables.Number(value);
            var isPort = kind is Ethernet or Gigabit;
            if (!isPort && kind != Bundle && !addresses.Contains(at))
                continue;
            var (label, longLabel) = (SwitchTables.Named(name.GetValueOrDefault(at), false), SwitchTables.Named(description.GetValueOrDefault(at), false));
            var shown = label ?? longLabel ?? $"Port {at}";
            var number = numbers.GetValueOrDefault(at);
            interfaces.Add(tables.AddTo(new(interfaces.Exists(i => i.Name!.Equals(shown, StringComparison.OrdinalIgnoreCase)) ? $"{shown} ({at})" : shown)
            {
                Mac = Mac(mac.GetValueOrDefault(at)) is { } address && !MacAddress.IsShared(address) ? address : null, Kind = isPort ? InterfaceKind.Physical : InterfaceKind.Virtual,
                Description = SwitchTables.Named(alias.GetValueOrDefault(at), false), Addresses = [.. addresses[at]], SpeedMbps = SwitchTables.Number(speed.GetValueOrDefault(at)) is > 0 and var mbps ? mbps : null,
                IsEnabled = OnOrOff(admin.GetValueOrDefault(at)), IsUp = OnOrOff(state.GetValueOrDefault(at)),
            }, number, vlans, LldpNumber(at, number, label, longLabel)));
        }
        if (!interfaces.Exists(i => own.Equals(i.Mac)))
            interfaces.Insert(0, new("Management") { Mac = own, Kind = InterfaceKind.Management });

        var chassis = (await ColumnAsync(Entity + 5)).Where(p => SwitchTables.Number(p.Value) == Chassis).Select(p => p.Key).Order().ToList();
        async Task<string?> PartAsync(int column) => chassis is [var first, ..] ? SwitchTables.Named((await ColumnAsync(Entity + column)).GetValueOrDefault(first), false) : null;
        snapshot.Devices.Add(new("bridge/" + MacAddress.Format(own))
        {
            IsWhole = true, Kind = DeviceKind.Switch, Name = await OneAsync(System + 5), Manufacturer = await PartAsync(12), Model = await PartAsync(13) ?? await OneAsync(System + 1),
            // A stack has several.
            SerialNumber = chassis.Count == 1 ? await PartAsync(11) : null,
            Software = await PartAsync(10), Vlans = vlans, Interfaces = interfaces,
        });
        // Only sightings, as with Juniper: another source that knows one of them better takes it over.
        var known = interfaces.Select(i => i.Mac).ToHashSet();
        snapshot.Devices.AddRange(interfaces.SelectMany(i => i.Behind).Select(b => b.Mac).Distinct().Where(m => !known.Contains(m) && !MacAddress.IsShared(m))
            .Select(m => new DeviceFact("mac/" + MacAddress.Format(m)) { Interfaces = [new(null) { Mac = m }] }));
        return snapshot;

        // The switch says which port it means by its name, its address or a text of its own. Without a match, the number is the usual one.
        int LldpNumber(int at, int number, string? label, string? longLabel)
        {
            var found = lldpName.Where(p => SwitchTables.Named(p.Value, false) is { } text && (text == label || text == longLabel)).Select(p => p.Key).ToList();
            if (found.Count == 0 && Mac(mac.GetValueOrDefault(at)) is { } address)
                found = [.. lldpName.Where(p => SwitchTables.Number(lldpKind.GetValueOrDefault(p.Key)) == 3 && address.Equals(Mac(p.Value))).Select(p => p.Key)];
            if (found.Count != 1)
                found = [.. lldpDescription.Where(p => SwitchTables.Named(p.Value, false) is { } text && (text == label || text == longLabel)).Select(p => p.Key)];
            return found.Count == 1 ? found[0] : number;
        }
    }

    private static bool? OnOrOff(ISnmpData? value) => SwitchTables.Number(value) switch { 1 => true, 2 => false, _ => null };

    private static PhysicalAddress? Mac(ISnmpData? value) => value is OctetString text && text.GetRaw() is { Length: 6 } bytes ? new(bytes) : null;

    private static async Task<IPEndPoint> ResolveAsync(Uri address, CancellationToken ct)
    {
        try
        {
            if (await Dns.GetHostAddressesAsync(address.IdnHost, ct) is [var first, ..])
                return new(first, address.Port);
        }
        catch (SocketException e)
        {
            throw new SourceException($"Its name can't be resolved: {e.Message}", e);
        }
        throw new SourceException("Its name has no address.");
    }
}
