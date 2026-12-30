using System.Net;
using System.Text;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Redfish;

/// <summary>
/// A server through the small computer on its board that manages it (a BMC, for IPMI), over Redfish. The names follow the schemas that
/// DMTF publishes. It follows the links in the answers, because every maker puts things elsewhere. It only ever sends GET: signing in
/// with a session would create something on the BMC, so the password goes along with each request.
/// </summary>
public sealed class RedfishCollector : ICollector
{
    private const string Root = "/redfish/v1/";
    private const int MaxMembers = 200;

    public SourceKind Kind => SourceKind.Redfish;
    public string Label => "Server with IPMI (Redfish)";
    public string AddressHint => "bmc.example.com. The address of its management page, not of the server itself. Port 443 is used when there is none.";
    public string[] Steps =>
    [
        "On the management page of the server, add a user for Nexus that can only read. Supermicro calls that role User, others ReadOnly.",
        "Turn on Redfish if the page has a setting for it. Nexus doesn't use IPMI over the network itself, which gives away a hash of the password to anyone who asks.",
        "Let only Nexus and yourself reach that address. Whoever controls it controls the server.",
        "Some makers ask for a licence for a part of it. Nexus says what it could not read.",
    ];
    public SourceField[] Fields => [new("user", "User", "The one made for Nexus"), new("password", "Password", Secret: true)];

    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 443);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection["user"]}:{connection["password"]}")));
        return await new Reading(http, ct).ReadAsync();
    }

    private sealed class Reading(PinnedHttp http, CancellationToken ct)
    {
        private readonly Snapshot _snapshot = new();
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

        public async Task<Snapshot> ReadAsync()
        {
            var systems = Link(await RequireAsync(Root), "Systems") ?? throw new SourceException("It doesn't answer like Redfish.");
            var links = (await RequireAsync(systems)).Items("Members").Select(Link).OfType<string>().ToList();
            if (links.Count == 0)
                throw new SourceException("It lists no server.");
            foreach (var link in links.Take(MaxMembers))
                await ReadServerAsync(await RequireAsync(link));
            return _snapshot;
        }

        private async Task ReadServerAsync(JsonElement system)
        {
            var maker = Clean(system.Text("Manufacturer"));
            var serial = Serial.From(maker, Clean(system.Text("SerialNumber")));
            Guid? id = Guid.TryParse(system.Text("UUID"), out var uuid) && Identity.IsReal(uuid) ? uuid : null;
            // An address can be given to another BMC, so it never says which server this is.
            var key = id is not null ? $"system/{id}" : serial is not null ? $"serial/{serial.Number}" : throw new SourceException("It says neither a system id nor a serial number, so Nexus can't tell which server it is.");

            // Fans and voltages of a server that is off look broken.
            var isOn = system.Text("PowerState") switch { "On" => true, "Off" => false, _ => (bool?)null };
            var managers = Links(system, "ManagedBy");
            var manager = managers.Count == 0 ? null : await TryAsync(managers[0], "The BMC");
            var (fans, supplies, sensors) = (new List<PartFact>(), new List<PartFact>(), new List<PartFact>());
            int? processor = null, inside = null;

            foreach (var (name, summary) in (ReadOnlySpan<(string, JsonElement?)>)[("Processors", system.Field("ProcessorSummary")), ("Memory", system.Field("MemorySummary"))])
                if (isOn != false && summary is { } part && State(part) is { } state)
                    sensors.Add(new(name, state, null, null));

            var chassis = Links(system, "Chassis");
            if (chassis.Count == 0)
                _snapshot.Notes.Add("It doesn't say in which case the server is, so temperatures, fans and power supplies can't be read.");
            foreach (var link in chassis)
            {
                if (await TryAsync(link, "The case") is not { } box)
                    continue;
                if (Link(box, "Thermal") is null && Link(box, "Power") is null)
                    _snapshot.Notes.Add("It has no temperatures, fans and power supplies in the form that Nexus reads.");
                if (await TryAsync(Link(box, "Thermal"), "Temperatures and fans") is { } thermal)
                {
                    var temperatures = Present(thermal, "Temperatures").Select(t => (Json: t, Celsius: isOn == false ? null : Celsius(t))).ToList();
                    sensors.AddRange(temperatures.Select(t => new PartFact(NameOf(t.Json, "Temperature"), isOn == false ? null : State(t.Json), null, t.Celsius)));
                    int? Of(string place) => temperatures.Where(t => t.Json.Text("PhysicalContext") == place).Max(t => t.Celsius);
                    processor ??= Of("CPU");
                    inside ??= Of("Intake") ?? Of("SystemBoard");
                    fans.AddRange(Present(thermal, "Fans").Select(f => new PartFact(NameOf(f, "Fan"), isOn == false ? null : State(f),
                        isOn != false && f.Text("ReadingUnits") is null or "RPM" && f.Number("Reading") is >= 0 and < 100_000 and var rpm ? (int)rpm : null, null)));
                }
                if (await TryAsync(Link(box, "Power"), "Power supplies and voltages") is { } power)
                {
                    supplies.AddRange(Present(power, "PowerSupplies").Select(p => new PartFact(NameOf(p, "Power supply"), State(p), null, null)));
                    sensors.AddRange(Present(power, "Voltages").Select(v => new PartFact(NameOf(v, "Voltage"), isOn == false ? null : State(v), null, null) { Volts = isOn == false ? null : Volts(v) }));
                }
            }

            _snapshot.Devices.Add(new(key)
            {
                IsWhole = true, Kind = DeviceKind.Server, Name = Clean(system.Text("HostName")), Manufacturer = maker, Model = Clean(system.Text("Model")), SerialNumber = serial?.Number, SystemId = id,
                Interfaces = [.. await ReadPortsAsync(system), .. manager is { } found ? await ReadManagementAsync(found) : []],
                Hardware = new(Clean(system.Field("ProcessorSummary")?.Text("Model")), (int?)Positive(system.Field("ProcessorSummary")?.Number("LogicalProcessorCount"), 100_000), Memory(system), await ReadDisksAsync(system))
                {
                    IsOn = isOn, Fans = Distinct(fans), PowerSupplies = Distinct(supplies), Sensors = Distinct(sensors), Temperature = inside, ProcessorTemperature = processor,
                    Bios = Clean(system.Text("BiosVersion")), ManagementFirmware = Clean(manager?.Text("FirmwareVersion")),
                },
            });
        }

        /// <summary>The network ports of the server itself. With them, Nexus sees that an agent on it means the same device.</summary>
        private async Task<List<InterfaceFact>> ReadPortsAsync(JsonElement system)
        {
            List<InterfaceFact> ports = [];
            foreach (var port in await MembersAsync(Link(system, "EthernetInterfaces"), "Network ports"))
                if (Mac(port) is { } mac && !ports.Exists(p => mac.Equals(p.Mac)))
                    ports.Add(new(null)
                    {
                        // What its system calls it is better, but only an agent knows that.
                        Mac = mac, SpareName = $"LAN {Clean(port.Text("Id")) ?? $"{ports.Count + 1}"}", Kind = InterfaceKind.Physical,
                        SpeedMbps = (int?)Positive(port.Number("SpeedMbps"), int.MaxValue), IsUp = port.Text("LinkStatus") switch { "LinkUp" => true, "LinkDown" or "NoLink" => false, _ => null },
                    });
            return ports;
        }

        private async Task<List<InterfaceFact>> ReadManagementAsync(JsonElement manager)
        {
            List<InterfaceFact> ports = [];
            foreach (var port in await MembersAsync(Link(manager, "EthernetInterfaces"), "The address of the BMC"))
            {
                var addresses = port.Items("IPv4Addresses").Concat(port.Items("IPv6Addresses")).Select(a => (Ip: Network.ParseAddress(a.Text("Address")), Origin: a.Text("AddressOrigin"))).Where(a => a.Ip is not null).ToList();
                var isInside = addresses.Count > 0 && addresses.TrueForAll(a => a.Ip!.IsIPv6LinkLocal || a.Ip.ToString().StartsWith("169.254.", StringComparison.Ordinal));
                // A BMC can have a second one, to the server itself. Many boards use the same address for that.
                if (isInside || Mac(port) is not { } mac || MacAddress.IsLocal(mac) || ports.Exists(p => mac.Equals(p.Mac)))
                    continue;
                ports.Add(new(ports.Count == 0 ? "BMC" : $"BMC {ports.Count + 1}")
                {
                    Mac = mac, Kind = InterfaceKind.Management, SpeedMbps = (int?)Positive(port.Number("SpeedMbps"), int.MaxValue),
                    Addresses = [.. addresses.Where(a => !a.Ip!.IsIPv6LinkLocal && !a.Ip.Equals(IPAddress.Any) && !a.Ip.Equals(IPAddress.IPv6Any)).DistinctBy(a => a.Ip)
                        .Select(a => new AddressFact(a.Ip!, a.Origin == "Static" ? Assignment.Static : Assignment.Unknown, _now))],
                });
            }
            return ports;
        }

        /// <summary>Usually only those behind a controller that the BMC can talk to.</summary>
        private async Task<List<DiskFact>> ReadDisksAsync(JsonElement system)
        {
            List<DiskFact> disks = [];
            var seen = new HashSet<string>();
            foreach (var controller in await MembersAsync(Link(system, "Storage"), "Disks"))
                foreach (var link in controller.Items("Drives").Select(Link).OfType<string>().Take(MaxMembers))
                    if (seen.Add(link) && await TryAsync(link, "A disk") is { } disk && !IsAbsent(disk))
                        disks.Add(new(NameOf(disk, "Disk"), Clean(disk.Text("Model")), Clean(disk.Text("SerialNumber")), Positive(disk.Number("CapacityBytes"), long.MaxValue) ?? 0, disk.Text("MediaType") switch { "SSD" => true, "HDD" => false, _ => null })
                        {
                            State = State(disk) is var state && state?.IsProblem != true && disk.Flag("FailurePredicted") ? new("Failure predicted", Health.Warning) : state,
                        });
            return [.. disks.GroupBy(d => d.Name).SelectMany(g => g.Select((d, at) => at == 0 ? d : d with { Name = $"{d.Name} ({at + 1})" }))];
        }

        private async Task<JsonElement> RequireAsync(string path)
        {
            try
            {
                return await http.GetAsync(path, ct);
            }
            catch (HttpStatusException e) when (e.Status == HttpStatusCode.Unauthorized)
            {
                throw new SourceException("It refused the user or password.", e);
            }
            catch (HttpStatusException e) when (e.Status == HttpStatusCode.NotFound && path == Root)
            {
                throw new SourceException("It has no Redfish. Is this the address of the management page? Then turn Redfish on there, or update the software of the BMC.", e);
            }
        }

        /// <summary>A part that may be left out. What the account or the licence doesn't allow stays that way, so it doesn't make the run partial.</summary>
        private async Task<JsonElement?> TryAsync(string? path, string what)
        {
            if (path is null)
                return null;
            try
            {
                return await http.GetAsync(path, ct) is { ValueKind: JsonValueKind.Object } answer ? answer : throw new SourceException("The answer is empty.");
            }
            catch (HttpStatusException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                Say(_snapshot.Notes, $"{what}: {(e.Status == HttpStatusCode.Forbidden ? "this user or the licence of the BMC doesn't allow reading it." : "it doesn't have this.")}");
            }
            catch (SourceException e) when (e is not UntrustedSourceException)
            {
                Say(_snapshot.Problems, $"{what}: {e.Message}");
            }
            return null;
        }

        private async Task<List<JsonElement>> MembersAsync(string? path, string what)
        {
            List<JsonElement> members = [];
            if (await TryAsync(path, what) is not { } list)
                return members;
            var links = list.Items("Members").Select(Link).OfType<string>().ToList();
            if (links.Count > MaxMembers || list.Field("Members@odata.nextLink") is not null)
                Say(_snapshot.Problems, $"{what}: there are more than Nexus reads.");
            foreach (var link in links.Take(MaxMembers))
                if (await TryAsync(link, what) is { } member)
                    members.Add(member);
            return members;
        }

        private static void Say(List<string> to, string text)
        {
            if (!to.Contains(text))
                to.Add(text);
        }
    }

    /// <summary>Only a path below Redfish on this very BMC. Another address would get the password.</summary>
    private static string? Link(JsonElement json) => json.Text("@odata.id") is { } path && path.StartsWith("/redfish/v1/", StringComparison.Ordinal) ? path : null;
    private static string? Link(JsonElement json, string name) => json.Field(name) is { } link ? Link(link) : null;
    private static List<string> Links(JsonElement json, string name) => json.Field("Links") is { } links ? [.. links.Items(name).Select(Link).OfType<string>().Distinct()] : [];

    private static bool IsAbsent(JsonElement part) => part.Field("Status")?.Text("State") is "Absent" or "Disabled" or "UnavailableOffline";

    /// <summary>Without the empty places, such as a connector without a fan.</summary>
    private static IEnumerable<JsonElement> Present(JsonElement json, string name) => json.Items(name).Where(p => !IsAbsent(p)).Take(MaxMembers);

    private static StateFact? State(JsonElement part) => part.Field("Status")?.Text("Health") switch
    {
        "OK" => new("OK", Health.Good),
        "Warning" => new("Warning", Health.Warning),
        "Critical" => new("Critical", Health.Failed),
        { } other when Clean(other) is { } text => new(text, Health.Unknown),
        _ => null,
    };

    private static string NameOf(JsonElement part, string otherwise) => Clean(part.Text("Name")) ?? Clean(part.Text("FanName")) ?? $"{otherwise} {Clean(part.Text("MemberId")) ?? Clean(part.Text("Id"))}".TrimEnd();

    /// <summary>An alert goes by the name of a part, so two never have the same one.</summary>
    private static List<PartFact> Distinct(List<PartFact> parts) => [.. parts.GroupBy(p => p.Name).SelectMany(g => g.Select((p, at) => at == 0 ? p : p with { Name = $"{p.Name} ({at + 1})" }))];

    private static int? Celsius(JsonElement sensor) => sensor.Number("ReadingCelsius") is > -60 and < 200 and not 0 and var degrees ? (int)degrees : null;
    private static decimal? Volts(JsonElement sensor) => sensor.Field("ReadingVolts") is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out var volts) && volts is > -1000 and < 1000 ? Math.Round(volts, 2) : null;
    private static long? Positive(long? number, long most) => number > 0 && number <= most ? number : null;

    private static long? Memory(JsonElement system) => system.Field("MemorySummary")?.Field("TotalSystemMemoryGiB") is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out var size) && size is > 0 and < 1_000_000 ? (long)(size * (1L << 30)) : null;

    private static System.Net.NetworkInformation.PhysicalAddress? Mac(JsonElement port) =>
        ((string[])["PermanentMACAddress", "MACAddress"]).Select(name => MacAddress.Parse(port.Text(name))).FirstOrDefault(mac => mac is not null && !MacAddress.IsShared(mac));

    private static string? Clean(string? text) => string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim() switch { "" => null, { Length: > 200 } value => value[..200], var value => value };
}
