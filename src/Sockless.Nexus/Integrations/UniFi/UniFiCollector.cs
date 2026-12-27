using System.Globalization;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.UniFi;

/// <summary>
/// Devices, ports, networks and clients of UniFi Network, through its official local API. Fields were checked against the published
/// schema for version 10.1.68. It names the switch or access point of a client, but not the port, and it has no VLANs of ports.
/// </summary>
public sealed class UniFiCollector : ICollector
{
    internal const string Base = "proxy/network/integration/v1";
    private const int PageSize = 200;

    public SourceKind Kind => SourceKind.UniFi;
    public string Label => "UniFi Network";
    public string AddressHint => "unifi.example.com, the console that runs UniFi Network.";
    public string[] Steps =>
    [
        "Open UniFi Network on the console, then Settings, Control Plane, Integrations. In some versions it is found under another name.",
        "Create an API key for Nexus. It is shown once.",
        "Know what that means: the key has the rights of the admin that made it. Nexus only reads until you turn on changes.",
    ];
    public SourceField[] Fields => [new("key", "API key", Secret: true)];

    internal static string Key(System.Net.NetworkInformation.PhysicalAddress mac) => "device/" + MacAddress.Format(mac);

    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 443);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("X-API-KEY", connection["key"]);
        var snapshot = new Snapshot();
        var sites = await ListAsync(http, "/sites", ct);
        if (sites.Count == 0)
            snapshot.Problems.Add("The key sees no site.");
        foreach (var site in sites)
            await ReadSiteAsync(http, "/sites/" + Uri.EscapeDataString(site.Text("id") ?? ""), snapshot, ct);
        return snapshot;
    }

    private static async Task ReadSiteAsync(PinnedHttp http, string site, Snapshot snapshot, CancellationToken ct)
    {
        List<VlanFact> vlans = [];
        await TryAsync("Networks", async () =>
        {
            foreach (var network in await ListAsync(http, site + "/networks", ct))
                vlans.AddRange(await ReadNetworkAsync(http, site, network, snapshot, ct));
        });

        // Ids are given out again when a device is adopted anew, so the key is its MAC address.
        var keys = new Dictionary<string, string>();
        List<(JsonElement Overview, JsonElement Details)> devices = [];
        foreach (var overview in await ListAsync(http, site + "/devices", ct))
        {
            if (overview.Text("id") is not { } id || MacAddress.Parse(overview.Text("macAddress")) is not { } mac)
                continue;
            keys[id] = Key(mac);
            var details = overview;
            await TryAsync(overview.Text("name") ?? id, async () => details = await http.GetAsync($"{Base}{site}/devices/{Uri.EscapeDataString(id)}", ct));
            devices.Add((overview, details));
        }
        foreach (var (overview, details) in devices)
            snapshot.Devices.Add(ReadDevice(overview, details, keys, vlans));

        await TryAsync("Clients", async () =>
        {
            foreach (var client in await ListAsync(http, site + "/clients", ct))
                if (MacAddress.Parse(client.Text("macAddress")) is { } mac) // those of a VPN have none
                    snapshot.Devices.Add(new("client/" + MacAddress.Format(mac))
                    {
                        // Without a name of its own, a client is called by its address.
                        Name = MacAddress.Parse(client.Text("name")) is null ? client.Text("name") : null,
                        UplinkKey = client.Text("uplinkDeviceId") is { } uplink ? keys.GetValueOrDefault(uplink) : null, IsWireless = client.Text("type") == "WIRELESS",
                        Interfaces = [new(null) { Mac = mac, Addresses = Addresses(client) }],
                    });
        });

        async Task TryAsync(string what, Func<Task> read)
        {
            try
            {
                await read();
            }
            catch (SourceException e) when (e is not UntrustedSourceException)
            {
                snapshot.Problems.Add($"{what}: {e.Message}");
            }
        }
    }

    private static DeviceFact ReadDevice(JsonElement overview, JsonElement details, Dictionary<string, string> keys, List<VlanFact> vlans)
    {
        var features = overview.Items("features").Select(f => f.GetString()).ToHashSet();
        List<InterfaceFact> interfaces = [new("Management") { Mac = MacAddress.Parse(overview.Text("macAddress")), Kind = InterfaceKind.Management, Addresses = Addresses(overview) }];
        var physical = details.Field("interfaces") ?? default;
        foreach (var port in physical.Items("ports").Where(p => p.Number("idx") is not null))
            interfaces.Add(new($"Port {port.Number("idx")}")
            {
                IsUp = port.Text("state") switch { "UP" => true, "DOWN" => false, _ => null },
                SpeedMbps = (int?)(port.Number("speedMbps") ?? port.Number("maxSpeedMbps")),
                Poe = port.Field("poe") is not { } poe ? null : !poe.Flag("enabled") ? Poe.Off : poe.Text("state") is "UP" or "LIMITED" ? Poe.Delivering : Poe.On,
            });
        var radios = physical.Items("radios").Select(r => $"Radio {r.Field("frequencyGHz")?.GetRawText()} GHz").ToList();
        interfaces.AddRange(radios.Select((name, at) => new InterfaceFact(radios.Take(at).Count(n => n == name) is var before and > 0 ? $"{name}, {before + 1}" : name) { Kind = InterfaceKind.Radio }));

        return new(keys[overview.Text("id")!])
        {
            IsWhole = true, Name = overview.Text("name"), Manufacturer = "Ubiquiti", Model = overview.Text("model"),
            Kind = features.Contains("gateway") ? DeviceKind.Router : features.Contains("accessPoint") ? DeviceKind.AccessPoint : features.Contains("switching") ? DeviceKind.Switch : null,
            Software = overview.Text("firmwareVersion") is { } version ? "Firmware " + version : null,
            UplinkKey = details.Field("uplink")?.Text("deviceId") is { } uplink ? keys.GetValueOrDefault(uplink) : null, Vlans = vlans, Interfaces = interfaces,
        };
    }

    /// <summary>Only a network that UniFi routes has a range. The others are just a VLAN here.</summary>
    private static async Task<List<VlanFact>> ReadNetworkAsync(PinnedHttp http, string site, JsonElement network, Snapshot snapshot, CancellationToken ct)
    {
        var (vlan, name) = ((int?)network.Number("vlanId"), network.Text("name") ?? "Unnamed");
        if (network.Text("management") is "GATEWAY" or "SWITCH" && network.Text("id") is { } id)
        {
            var range = (await http.GetAsync($"{Base}{site}/networks/{Uri.EscapeDataString(id)}", ct)).Field("ipv4Configuration") ?? default;
            if (Network.ParsePrefix($"{range.Text("hostIpAddress")}/{range.Number("prefixLength")?.ToString(CultureInfo.InvariantCulture)}") is { } prefix)
                snapshot.Networks.Add(new(prefix, name) { VlanId = vlan, Gateway = Network.ParseAddress(range.Text("hostIpAddress")) });
        }
        return vlan is null ? [] : [new(vlan.Value, name)];
    }

    private static List<AddressFact> Addresses(JsonElement item) => Network.ParseAddress(item.Text("ipAddress")) is { } ip ? [new(ip, LastSeenAt: DateTimeOffset.UtcNow)] : [];

    internal static async Task<List<JsonElement>> ListAsync(PinnedHttp http, string path, CancellationToken ct)
    {
        List<JsonElement> all = [];
        while (true)
        {
            var page = await http.GetAsync($"{Base}{path}?offset={all.Count}&limit={PageSize}", ct);
            var items = page.Items("data").ToList();
            all.AddRange(items);
            var total = page.Number("totalCount") ?? throw new SourceException($"The answer for {path} is not a list.");
            if (all.Count >= total)
                return all;
            if (items.Count == 0)
                throw new SourceException($"The list {path} ended too early: {all.Count} of {total}.");
        }
    }
}
