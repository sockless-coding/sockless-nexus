using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Juniper;

/// <summary>
/// Ports, VLANs, forwarding table with the devices in it, and LLDP neighbours of Juniper EX switches of the older generation, over NETCONF. Element names
/// were checked against Juniper's py-junos-eznc and junoscriptorium, and NAV by Uninett. Newer models answer differently ("ELS").
/// </summary>
public sealed partial class JuniperCollector : ICollector
{
    public SourceKind Kind => SourceKind.Juniper;
    public string Label => "Juniper EX";
    public string AddressHint => "switch.example.com. Port 830 is used when there is none.";
    public bool UsesSshKey => true;
    public string[] Steps =>
    [
        "Turn on NETCONF: set system services netconf ssh",
        "Create a user that may only read: set system login user nexus class read-only. Its public key follows after saving this form.",
        "Allow NETCONF only from the address of Nexus, with a firewall filter or from its own management VLAN.",
    ];
    public SourceField[] Fields =>
    [
        new("user", "User", "The one made for Nexus"),
        new(JunosSession.OldAlgorithms, "Allow old encryption", "Older switches know nothing newer. Only for a switch in a network that you trust: whoever can change traffic on the way has a better chance of breaking in.", IsFlag: true),
    ];

    public string? ParseAddress(string text) => PinnedSsh.ParseAddress(text, 830);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var session = await JunosSession.OpenAsync(connection, ct);
        var snapshot = new Snapshot();
        // The serial number says which switch this is. Without it there is nothing to store the rest under.
        var serial = (await session.AskAsync("get-chassis-inventory", ct)).Descendants("chassis").FirstOrDefault().Text("serial-number")
            ?? throw new SourceException("It did not give its serial number.");

        var software = await Ask("Version", "get-software-information");
        var interfaces = await Ask("Ports", "get-interface-information");
        var switching = await Ask("VLANs of ports", "get-ethernet-switching-interface-information");
        var vlans = await Ask("VLANs", "get-vlan-information");
        var table = await Ask("Forwarding table", "get-ethernet-switching-table-information");
        var neighbours = await Ask("LLDP neighbours", "get-lldp-neighbors-information");
        XElement? poe = null;
        try
        {
            poe = await session.AskAsync("get-poe-interface-information", ct);
        }
        catch (JunosException)
        {
            // Most models have none, and then don't know the question.
        }
        XElement? routed = null;
        try
        {
            routed = await session.AskAsync(new XElement("get-vlan-information", new XElement("extensive")), ct);
        }
        catch (JunosException)
        {
            // Only says which VLAN an address of the switch itself is in.
        }
        if (switching is not null && vlans is not null && switching.Descendants().Concat(vlans.Descendants()).Any(e => e.Name.LocalName.StartsWith("l2ng-", StringComparison.Ordinal)))
            snapshot.Problems.Add("This switch has the newer kind of VLAN configuration, which Nexus can't read yet. Its ports are shown without VLANs.");

        var device = Read(serial, software, interfaces, switching, vlans, table, neighbours, poe);
        snapshot.Devices.Add(device);
        // Only sightings: another source that knows one of them better takes it over.
        var own = device.Interfaces.Select(i => i.Mac).ToHashSet();
        snapshot.Devices.AddRange(device.Interfaces.SelectMany(i => i.Behind).Select(b => b.Mac).Distinct().Where(mac => !own.Contains(mac) && !MacAddress.IsShared(mac))
            .Select(mac => new DeviceFact("mac/" + MacAddress.Format(mac)) { Interfaces = [new(null) { Mac = mac }] }));
        snapshot.Networks.AddRange(Networks(interfaces, routed, device.Vlans));
        return snapshot;

        async Task<XElement?> Ask(string what, string operation)
        {
            try
            {
                return await session.AskAsync(operation, ct);
            }
            catch (JunosException e)
            {
                snapshot.Problems.Add($"{what}: {e.Message}");
                return null;
            }
        }
    }

    private static DeviceFact Read(string serial, XElement? software, XElement? interfaces, XElement? switching, XElement? vlans, XElement? table, XElement? neighbours, XElement? poe)
    {
        var members = All(switching, "interface").Where(i => i.Text("interface-name") is not null)
            .ToLookup(i => Port(i.Text("interface-name")!), i => i.Descendants("interface-vlan-member").Select(m => (Id: Number(m.Text("interface-vlan-member-tagid")), Name: m.Text("interface-vlan-name"), IsTagged: m.Text("interface-vlan-member-tagness") == "tagged")).ToList());
        var names = All(vlans, "vlan").Select(v => (Id: Number(v.Text("vlan-tag")), Name: v.Text("vlan-name"))).Concat(members.SelectMany(m => m).SelectMany(m => m).Select(m => (m.Id, m.Name)))
            .Where(v => v is { Id: > 0, Name: not null }).DistinctBy(v => v.Id).Select(v => new VlanFact(v.Id!.Value, v.Name!)).OrderBy(v => v.Id).ToList();

        var behind = (from entry in All(table, "mac-table-entry")
                      let mac = MacAddress.Parse(entry.Text("mac-address"))
                      where mac is not null && entry.Text("mac-type") is null or "Learn"
                      from port in entry.Descendants().Where(e => e.Name.LocalName is "mac-interfaces" or "mac-interface" && !e.HasElements)
                      where port.Value.Trim().Contains('/') || port.Value.Trim().StartsWith("ae", StringComparison.Ordinal)
                      select (Port: Port(port.Value), Fact: new SeenFact(mac, names.Find(v => v.Name == entry.Text("mac-vlan"))?.Id))).Distinct().ToLookup(x => x.Port, x => x.Fact);
        var lldp = All(neighbours, "lldp-neighbor-information").Where(n => (n.Text("lldp-local-port-id") ?? n.Text("lldp-local-interface")) is not null).ToLookup(n => Port(n.Text("lldp-local-interface") ?? n.Text("lldp-local-port-id")!),
            n => new NeighbourFact(n.Text("lldp-remote-chassis-id"), n.Text("lldp-remote-port-id"), n.Text("lldp-remote-port-description"), n.Text("lldp-remote-system-name")));
        var power = All(poe, "interface-information").Where(p => p.Text("interface-name") is not null).ToLookup(p => Port(p.Text("interface-name")!),
            p => p.Text("interface-enabled")?.ToUpperInvariant() is "DISABLED" ? Poe.Off : p.Text("interface-status")?.ToUpperInvariant() is "ON" ? Poe.Delivering : Poe.On);

        List<InterfaceFact> ports = [], upper = [];
        foreach (var item in All(interfaces, "physical-interface"))
        {
            if (item.Text("name") is not { } name || !Shown().IsMatch(name))
                continue;
            var mac = MacAddress.Parse(item.Text("current-physical-address") ?? item.Text("hardware-physical-address"));
            var isPort = name.Contains('/');
            var units = item.Elements("logical-interface").Where(u => u.Text("name") is not null).Select(u => (Name: u.Text("name")!, Addresses: Addresses(u))).ToList();
            var main = units.Find(u => u.Name == name + ".0").Addresses ?? [];
            var vlan = members[name].FirstOrDefault() ?? [];
            if (name is not ("vlan" or "irb")) // only a container for the units below
                ports.Add(new(name)
                {
                    Mac = mac, Kind = isPort ? InterfaceKind.Physical : name.StartsWith("ae", StringComparison.Ordinal) ? InterfaceKind.Virtual : InterfaceKind.Management, Addresses = main, Description = item.Text("description"),
                    IsEnabled = item.Text("admin-status") switch { "up" => true, "down" => false, _ => null }, IsUp = item.Text("oper-status") switch { "up" => true, "down" => false, _ => null },
                    SpeedMbps = Speed(item.Text("speed")), Poe = power.Contains(name) ? power[name].First() : null,
                    UntaggedVlan = vlan.Where(v => !v.IsTagged && v.Id > 0).Select(v => v.Id).FirstOrDefault(), TaggedVlans = [.. vlan.Where(v => v.IsTagged && v.Id > 0).Select(v => v.Id!.Value).Distinct().Order()],
                    Neighbours = [.. lldp[name]], Behind = [.. behind[name]],
                });
            upper.AddRange(units.Where(u => u.Name != name + ".0" && u.Addresses.Count > 0).Select(u => new InterfaceFact(u.Name) { Mac = mac, Kind = InterfaceKind.Virtual, Addresses = u.Addresses }));
        }
        var about = All(software, "software-information").FirstOrDefault();
        return new("chassis/" + serial)
        {
            IsWhole = true, Name = about.Text("host-name"), Kind = DeviceKind.Switch, Manufacturer = "Juniper", Model = about.Text("product-model")?.ToUpperInvariant(), SerialNumber = serial, Vlans = names,
            Software = (about.Text("junos-version") ?? Bracketed().Match(string.Join(' ', about?.Descendants("comment").Select(c => c.Value) ?? [])).Groups[1].Value.OrNull()) is { } version ? "Junos " + version : null,
            Interfaces = [.. ports, .. upper],
        };
    }

    /// <summary>The ranges in which the switch has an address, such as the one to manage it. The number of the unit is not that of the VLAN.</summary>
    private static IEnumerable<NetworkFact> Networks(XElement? interfaces, XElement? routed, List<VlanFact> names)
    {
        // Such as "vlan.20 (UP)".
        var vlans = All(routed, "vlan").Where(v => v.Text("vlan-l3-interface") is not null).ToLookup(v => v.Text("vlan-l3-interface")!.Split(' ')[0], v => Number(v.Text("vlan-tag")));
        foreach (var unit in All(interfaces, "physical-interface").Where(i => i.Text("name") is "vlan" or "irb").SelectMany(i => i.Elements("logical-interface")))
            foreach (var address in unit.Descendants("interface-address"))
                // The range is written short, as in 192.0.2/24. Only its length is used.
                if (unit.Text("name") is { } name && Network.ParseAddress(address.Text("ifa-local")?.Split('/')[0]) is { IsIPv6LinkLocal: false } ip
                    && Network.ParsePrefix($"{ip}/{address.Text("ifa-destination")?.Split('/').ElementAtOrDefault(1)}") is { } prefix && prefix.PrefixLength < (ip.GetAddressBytes().Length * 8) - 1)
                {
                    var vlan = vlans[name].Distinct().ToList() is [> 0 and var only] ? only : (int?)null;
                    yield return new(prefix, names.Find(v => v.Id == vlan)?.Name ?? name) { VlanId = vlan };
                }
    }

    private static IEnumerable<XElement> All(XElement? answer, string name) => answer?.Descendants(name) ?? [];
    private static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>"ge-0/0/1.0" is a unit of port "ge-0/0/1". Some answers mark one that is up with a star.</summary>
    private static string Port(string name) => name.Trim().TrimEnd('*').Split('.')[0];

    private static List<AddressFact> Addresses(XElement unit) =>
        [.. from address in unit.Descendants("ifa-local") let ip = Network.ParseAddress(address.Value.Split('/')[0]) where ip is { IsIPv6LinkLocal: false } select new AddressFact(ip, Assignment.Static)];

    private static int? Speed(string? text) => SpeedText().Match(text ?? "") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * (m.Groups[2].Value is "g" or "G" ? 1000 : 1) : null;

    /// <summary>Ports, bundles, management and routed VLANs. Not the many that are internal.</summary>
    [GeneratedRegex(@"^((ge|xe|et|fe)-\d+/\d+/\d+|ae\d+|me\d+|vme|vlan|irb)$")]
    private static partial Regex Shown();

    [GeneratedRegex(@"^(\d{1,6})\s*([mMgG])")]
    private static partial Regex SpeedText();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex Bracketed();
}

file static class XmlReading
{
    public static string? Text(this XElement? element, string name) => element?.Element(name)?.Value.OrNull();
}
