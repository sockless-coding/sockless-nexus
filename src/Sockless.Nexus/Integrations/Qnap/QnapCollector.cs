using System.Net;
using System.Text.RegularExpressions;
using Lextm.SharpSnmpLib;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Snmp;

namespace Sockless.Nexus.Integrations.Qnap;

/// <summary>
/// A QNAP NAS over SNMPv3: what it is, its ports and its disks. From its own tables (NAS-MIB) and the standard ones (IF-MIB,
/// IP-MIB, ENTITY-MIB). Also whether its disks, RAID groups and volumes are healthy, in its own words.
/// </summary>
public sealed partial class QnapCollector : ICollector
{
    private const string System = "1.3.6.1.2.1.1.", Interfaces = "1.3.6.1.2.1.2.2.1.", More = "1.3.6.1.2.1.31.1.1.1.", Entity = "1.3.6.1.2.1.47.1.1.1.1.";
    private const string Info = "1.3.6.1.4.1.24681.1.3.", Slots = "1.3.6.1.4.1.24681.1.2.11.1.", Enclosures = "1.3.6.1.4.1.24681.1.4.1.1.1.1.1.2.1.", Disks = "1.3.6.1.4.1.24681.1.4.1.1.1.1.5.2.1.";
    private const string Fans = "1.3.6.1.4.1.24681.1.4.1.1.1.1.2.2.1.", Supplies = "1.3.6.1.4.1.24681.1.4.1.1.1.1.3.2.1.";
    private const string Raids = "1.3.6.1.4.1.24681.1.4.1.1.1.2.1.2.1.", Pools = "1.3.6.1.4.1.24681.1.4.1.1.1.2.2.2.1.", Volumes = "1.3.6.1.4.1.24681.1.4.1.1.1.2.3.2.1.";
    private const int ReadOrWriteError = -9; // of a place for a disk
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
        var storage = await ReadStorageAsync(ColumnAsync);
        if (storage.Count == 0)
            snapshot.Notes.Add("It says nothing about RAID groups and volumes, so Nexus can't tell whether they are healthy.");
        async Task<ISnmpData?> InfoAsync(int number) => (await ColumnAsync(Info + number)).GetValueOrDefault(0);
        var uptime = await InfoAsync(4) is TimeTicks ticks ? ticks.ToUInt32() : 0; // in hundredths of a second

        snapshot.Devices.Add(new("serial/" + serial.Number)
        {
            IsWhole = true, Kind = DeviceKind.Storage, Manufacturer = Maker, SerialNumber = serial.Number, Name = await OwnAsync(6) ?? Text((await ColumnAsync(System + 5)).GetValueOrDefault(0)),
            Model = await OwnAsync(3) ?? await PartAsync(13), Software = await PartAsync(10), Interfaces = ports,
            Hardware = new(null, null, Bytes(await InfoAsync(2)), disks ?? [])
            {
                Storage = storage, Fans = await ReadPartsAsync(ColumnAsync, Fans, "Fan", Number(own.Value)), PowerSupplies = await ReadPartsAsync(ColumnAsync, Supplies, "Power supply", Number(own.Value)),
                Temperature = Celsius(await InfoAsync(6)), ProcessorTemperature = Celsius(await InfoAsync(5)), StartedAt = uptime == 0 ? null : DateTimeOffset.UtcNow.AddSeconds(-(uptime / 100d)),
            },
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
        var (smart, temperature, spare) = (await columnAsync(Disks + 5), await columnAsync(Disks + 6), await columnAsync(Disks + 7));
        // An older table of only its own places, with errors that SMART doesn't know. The model has to be the same, so that it is the same place.
        var (slot, slotModel) = (await columnAsync(Slots + 4), await columnAsync(Slots + 5));
        bool HasErrors(int unit, int at, string? name) => unit == own && Code(slot.GetValueOrDefault(at)) == ReadOrWriteError && Text(slotModel.GetValueOrDefault(at)) is { } other && name?.Contains(other, StringComparison.Ordinal) == true;
        return place.Count == 0 ? null : [.. from row in place.OrderBy(p => p.Key)
            let unit = enclosure.TryGetValue(row.Key, out var value) ? Number(value) : own
            let size = Bytes(capacity.GetValueOrDefault(row.Key))
            where size is not null // an empty place
            let name = Text(model.GetValueOrDefault(row.Key))
            select new DiskFact(unit == own ? $"Disk {Number(row.Value)}" : $"Expansion unit {unit}, disk {Number(row.Value)}", name, null, size.Value, null)
            {
                State = HasErrors(unit, Number(row.Value), name) ? new("Read or write errors", Health.Failed) : SmartState(Code(smart.GetValueOrDefault(row.Key)), name),
                Temperature = Celsius(temperature.GetValueOrDefault(row.Key)), IsSpare = Number(spare.GetValueOrDefault(row.Key)) == 1,
            }];
    }

    private static async Task<List<StorageFact>> ReadStorageAsync(Func<string, Task<Dictionary<int, ISnmpData>>> columnAsync)
    {
        List<StorageFact> found = [];
        var (id, size, state, level) = (await columnAsync(Raids + 2), await columnAsync(Raids + 3), await columnAsync(Raids + 5), await columnAsync(Raids + 7));
        found.AddRange(id.OrderBy(r => r.Key).Select(r => new StorageFact($"RAID group {Number(r.Value)}", Text(level.GetValueOrDefault(r.Key)) is { } text ? text.All(char.IsAsciiDigit) ? $"RAID {text}" : text : null, Said(Text(state.GetValueOrDefault(r.Key)))) { SizeBytes = Bytes(size.GetValueOrDefault(r.Key)) }));

        (id, size, state, var free) = (await columnAsync(Pools + 2), await columnAsync(Pools + 3), await columnAsync(Pools + 5), await columnAsync(Pools + 4));
        found.AddRange(id.OrderBy(p => p.Key).Select(p => new StorageFact($"Storage pool {Number(p.Value)}", null, PoolState(Code(state.GetValueOrDefault(p.Key)))) { SizeBytes = Bytes(size.GetValueOrDefault(p.Key)), FreeBytes = Free(free.GetValueOrDefault(p.Key)) }));

        (id, size, state, free) = (await columnAsync(Volumes + 2), await columnAsync(Volumes + 3), await columnAsync(Volumes + 5), await columnAsync(Volumes + 4));
        var alias = await columnAsync(Volumes + 8);
        found.AddRange(id.OrderBy(v => v.Key).Select(v => new StorageFact($"Volume {Number(v.Value)}", Text(alias.GetValueOrDefault(v.Key)), Said(Text(state.GetValueOrDefault(v.Key)))) { SizeBytes = Bytes(size.GetValueOrDefault(v.Key)), FreeBytes = Free(free.GetValueOrDefault(v.Key)), IsVolume = true }));
        return found;
    }

    /// <summary>Fans or power supplies, whose tables begin the same.</summary>
    private static async Task<List<PartFact>> ReadPartsAsync(Func<string, Task<Dictionary<int, ISnmpData>>> columnAsync, string table, string label, int own)
    {
        var (id, enclosure, state, speed) = (await columnAsync(table + 2), await columnAsync(table + 3), await columnAsync(table + 4), await columnAsync(table + 5));
        var temperature = table == Supplies ? await columnAsync(table + 6) : [];
        return [.. from row in id.OrderBy(r => r.Key)
            let unit = enclosure.TryGetValue(row.Key, out var value) ? Number(value) : own
            let rpm = Code(speed.GetValueOrDefault(row.Key)) is >= 0 and var turns ? turns : (int?)null
            // A fan that turns has not failed. And a NAS whose only power supply failed wouldn't answer.
            let isMistaken = table == Supplies ? id.Keys.Count(k => Number(enclosure.GetValueOrDefault(k)) == Number(enclosure.GetValueOrDefault(row.Key))) == 1 : rpm > 0
            select new PartFact(unit == own ? $"{label} {Number(row.Value)}" : $"Expansion unit {unit}, {label.ToLowerInvariant()} {Number(row.Value)}",
                Code(state.GetValueOrDefault(row.Key)) switch { 0 => new("OK", Health.Good), -1 when !isMistaken => new("Failed", Health.Failed), _ => null }, rpm, Celsius(temperature.GetValueOrDefault(row.Key)))];
    }

    /// <summary>A disk on USB often passes nothing on about its health, and is then called abnormal.</summary>
    private static StateFact? SmartState(int? code, string? model) => code switch
    {
        0 => new("Good", Health.Good),
        1 => new("Warning", Health.Warning),
        2 when model?.Contains("USB", StringComparison.OrdinalIgnoreCase) == true => new("Not known", Health.Unknown),
        2 => new("Abnormal", Health.Failed),
        -1 => new("Can't be read", Health.Unknown),
        _ => null,
    };

    private static StateFact? PoolState(int? code) => code switch
    {
        0 => new("Ready", Health.Good),
        -1 => new("Warning", Health.Warning),
        -2 => new("Not ready", Health.Failed),
        -3 => new("Error", Health.Failed),
        _ => null,
    };

    /// <summary>RAID groups and volumes say it in words, which QNAP lists nowhere. What isn't recognised gives no alert.</summary>
    private static StateFact? Said(string? text) => text is null ? null : new(text,
        FailedWords().IsMatch(text) ? Health.Failed : WarningWords().IsMatch(text) ? Health.Warning : BusyWords().IsMatch(text) ? Health.Busy : GoodWords().IsMatch(text) ? Health.Good : Health.Unknown);

    private static int? Code(ISnmpData? value) => value is Integer32 number ? number.ToInt32() : null;

    /// <summary>It says 0 or -1 where it has no sensor.</summary>
    private static int? Celsius(ISnmpData? value) => Code(value) is > 0 and < 150 and var degrees ? degrees : null;

    private static long? Free(ISnmpData? value) => value is Counter64 number && number.ToUInt64() is <= long.MaxValue and var bytes ? (long)bytes : null;

    private static int Number(ISnmpData? value) => SwitchTables.Number(value);

    /// <summary>Some versions leave a quote in front of the version of their software. Two dashes mean that there is nothing.</summary>
    private static string? Text(ISnmpData? value) => SwitchTables.Named(value, false)?.Trim('"', '\\', ' ') is { Length: > 0 } text && text != "--" ? text : null;

    private static long? Bytes(ISnmpData? value) => value is Counter64 number && number.ToUInt64() is > 0 and <= long.MaxValue and var bytes ? (long)bytes : null;

    [GeneratedRegex("fail|offline|error|not active|inactive|not ready|abnormal", RegexOptions.IgnoreCase)]
    private static partial Regex FailedWords();

    /// <summary>While it rebuilds, another disk that fails can still take everything with it.</summary>
    [GeneratedRegex("degrad|rebu|warning|unmount|read[- ]only", RegexOptions.IgnoreCase)]
    private static partial Regex WarningWords();

    [GeneratedRegex("sync|migrat|scrub|check|creat|format|expan|optimi", RegexOptions.IgnoreCase)]
    private static partial Regex BusyWords();

    [GeneratedRegex("^(ready|good|normal|online|ok)\\b", RegexOptions.IgnoreCase)]
    private static partial Regex GoodWords();

    [GeneratedRegex(@"^eth\d+\z")]
    private static partial Regex PortName();

    /// <summary>Between the NAS and its own containers. The same addresses are used inside many machines.</summary>
    [GeneratedRegex(@"^(docker|lxcbr|lxdbr|virbr|veth|tap|br-[0-9a-f]{12}\z)")]
    private static partial Regex InsideName();
}
