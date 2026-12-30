using System.Net;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Snmp;

namespace Sockless.Nexus.Integrations.Qnap;

/// <summary>
/// A QNAP NAS over SNMPv3: what it is, its ports and its disks. From its own tables (NAS-MIB) and the standard ones (IF-MIB,
/// IP-MIB, ENTITY-MIB). Whether its disks and volumes are healthy is not read yet.
/// </summary>
public sealed partial class QnapCollector : ICollector
{
    private const string System = "1.3.6.1.2.1.1.", Interfaces = "1.3.6.1.2.1.2.2.1.", More = "1.3.6.1.2.1.31.1.1.1.", Entity = "1.3.6.1.2.1.47.1.1.1.1.";
    private const string Memory = "1.3.6.1.4.1.24681.1.3.2", Enclosures = "1.3.6.1.4.1.24681.1.4.1.1.1.1.1.2.1.", Disks = "1.3.6.1.4.1.24681.1.4.1.1.1.1.5.2.1.";
    private const string Encryption = "encryption", Des = "des", Maker = "QNAP";

    public SourceKind Kind => SourceKind.Qnap;
    public string Label => "QNAP NAS";
    public string AddressHint => "nas.example.com. UDP port 161 is used when there is none.";
    public string[] Steps =>
    [
        "On the NAS, open Control Panel > Network & File Services > SNMP. Enable the service and choose only SNMP V3. Versions 1 and 2 send their password in the clear, so Nexus doesn't use them.",
        "Enter a user made for Nexus. Use authentication with HMAC-SHA, and use privacy. Choose passwords that you use nowhere else.",
        "When the NAS offers AES for privacy, choose that. When it only has DES, tick the box for it below.",
        "Let only Nexus reach the NAS on UDP port 161.",
    ];
    public SourceField[] Fields =>
    [
        new("user", "User", "The one made for Nexus"),
        new("password", "Password for authentication", "Signs the messages. It is never sent itself.", Secret: true),
        new(Encryption, "Password for privacy", "Encrypts the messages. It is never sent itself. When you gave the NAS the same one for both, enter it here too.", Secret: true),
        new(Des, "Encrypt with DES", "Only when the NAS has nothing better. DES can be broken by someone who records the traffic, who then sees what Nexus reads: names, addresses, serial numbers and disks.", IsFlag: true),
    ];

    public string? ParseAddress(string text) => SnmpAddress.Parse(text);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        var snmp = await SnmpSession.OpenAsync(await SnmpAddress.ResolveAsync(connection.Address, ct), new(connection["user"], connection["password"], connection[Encryption], UsesDes: connection[Des] == "true"), ct);

        async Task<Dictionary<int, ISnmpData>> ColumnAsync(string column) => (await snmp.ReadAsync(column, ct)).Where(x => x.Row.Length == 1).ToDictionary(x => (int)x.Row[0], x => x.Value);

        // The NAS itself is enclosure 0. Units connected to it to hold more disks come after it.
        var enclosures = await ColumnAsync(Enclosures + 2);
        if (enclosures.Count == 0)
            throw new SourceException("It doesn't answer like a QNAP NAS. It may be something else, or its software may be too old.");
        var own = enclosures.MinBy(e => (Number(e.Value), e.Key));
        async Task<string?> OwnAsync(int column) => Text((await ColumnAsync(Enclosures + column)).GetValueOrDefault(own.Key));
        async Task<string?> PartAsync(int column) => Text((await ColumnAsync(Entity + column)).GetValueOrDefault(1));

        // The serial number says which NAS this is. An address can be given to another one.
        if (Serial.From(Maker, await OwnAsync(4) ?? await PartAsync(11)) is not { } serial)
            throw new SourceException("It didn't say its serial number, so Nexus can't tell which NAS it is.");

        var snapshot = new Snapshot();
        var ports = await ReadPortsAsync(snmp, ColumnAsync, ct);
        if (ports.Count == 0)
            snapshot.Problems.Add("It listed no network ports.");
        var disks = await ReadDisksAsync(ColumnAsync, Number(own.Value));
        if (disks is null)
            snapshot.Problems.Add("It listed no places for disks.");

        snapshot.Devices.Add(new("serial/" + serial.Number)
        {
            IsWhole = true, Kind = DeviceKind.Storage, Manufacturer = Maker, SerialNumber = serial.Number, Name = await OwnAsync(6) ?? Text((await ColumnAsync(System + 5)).GetValueOrDefault(0)),
            Model = await OwnAsync(3) ?? await PartAsync(13), Software = await PartAsync(10), Interfaces = ports,
            Hardware = new(null, null, Bytes((await ColumnAsync(Memory)).GetValueOrDefault(0)), disks ?? []),
        });
        return snapshot;
    }

    private static async Task<List<InterfaceFact>> ReadPortsAsync(SnmpSession snmp, Func<string, Task<Dictionary<int, ISnmpData>>> columnAsync, CancellationToken ct)
    {
        var (description, mac, admin, state) = (await columnAsync(Interfaces + 2), await columnAsync(Interfaces + 6), await columnAsync(Interfaces + 7), await columnAsync(Interfaces + 8));
        var (names, speed) = (await columnAsync(More + 1), await columnAsync(More + 15));
        var addresses = (await snmp.ReadAsync("1.3.6.1.2.1.4.20.1.2", ct)).Where(x => x.Row.Length == 4)
            .Select(x => (At: Number(x.Value), Ip: new IPAddress(x.Row.Select(part => (byte)part).ToArray()))).Where(x => !IPAddress.IsLoopback(x.Ip)).ToLookup(x => x.At, x => new AddressFact(x.Ip));

        List<InterfaceFact> ports = [];
        foreach (var (at, value) in description.OrderBy(d => d.Key))
        {
            // It says that bridges and bundles are Ethernet too, so only the name tells them apart.
            var name = Text(names.GetValueOrDefault(at)) ?? Text(value) ?? $"Port {at}";
            var isPort = PortName().IsMatch(name);
            if (!isPort && (!addresses.Contains(at) || InsideName().IsMatch(name)))
                continue;
            ports.Add(new(name)
            {
                Mac = SnmpCollector.Mac(mac.GetValueOrDefault(at)) is { } address && !MacAddress.IsShared(address) ? address : null, Kind = isPort ? InterfaceKind.Physical : InterfaceKind.Virtual,
                Addresses = [.. addresses[at]], SpeedMbps = isPort && Number(speed.GetValueOrDefault(at)) is > 0 and var mbps ? mbps : null,
                IsEnabled = SnmpCollector.OnOrOff(admin.GetValueOrDefault(at)), IsUp = SnmpCollector.OnOrOff(state.GetValueOrDefault(at)),
            });
        }
        // The real ones first: a bridge has the address of the port below it.
        return [.. ports.OrderBy(p => p.Kind == InterfaceKind.Virtual)];
    }

    /// <summary>Null when it has no such table, which is not the same as having no disks.</summary>
    private static async Task<List<DiskFact>?> ReadDisksAsync(Func<string, Task<Dictionary<int, ISnmpData>>> columnAsync, int own)
    {
        var (place, enclosure, model, capacity) = (await columnAsync(Disks + 2), await columnAsync(Disks + 3), await columnAsync(Disks + 8), await columnAsync(Disks + 9));
        return place.Count == 0 ? null : [.. from row in place.OrderBy(p => p.Key)
            let unit = enclosure.TryGetValue(row.Key, out var value) ? Number(value) : own
            let size = Bytes(capacity.GetValueOrDefault(row.Key))
            where size is not null // an empty place
            select new DiskFact(unit == own ? $"Disk {Number(row.Value)}" : $"Expansion unit {unit}, disk {Number(row.Value)}", Text(model.GetValueOrDefault(row.Key)), null, size.Value, null)];
    }

    private static int Number(ISnmpData? value) => SwitchTables.Number(value);

    /// <summary>Some versions leave a quote in front of the version of their software. Two dashes mean that there is nothing.</summary>
    private static string? Text(ISnmpData? value) => SwitchTables.Named(value, false)?.Trim('"', '\\', ' ') is { Length: > 0 } text && text != "--" ? text : null;

    private static long? Bytes(ISnmpData? value) => value is Counter64 number && number.ToUInt64() is > 0 and <= long.MaxValue and var bytes ? (long)bytes : null;

    [GeneratedRegex(@"^eth\d+\z")]
    private static partial Regex PortName();

    /// <summary>Between the NAS and its own containers. The same addresses are used inside many machines.</summary>
    [GeneratedRegex(@"^(docker|lxcbr|lxdbr|virbr|veth|tap|br-[0-9a-f]{12}\z)")]
    private static partial Regex InsideName();
}
