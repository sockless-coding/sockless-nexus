using System.Text.RegularExpressions;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.TpLink;

/// <summary>
/// Ports, VLANs and power of TP-Link Easy Smart switches, from their web page: they have no SNMP and no interface for programs. The
/// names in it are not documented. They were checked against hass_tplink_easy_smart by vmakeev and the notes of tplink-easysmart-mcp
/// (both MIT). It doesn't show what is behind a port.
/// </summary>
public sealed partial class TpLinkCollector : ICollector
{
    internal const string InTheClear = "clear";

    public SourceKind Kind => SourceKind.TpLink;
    public string Label => "TP-Link Easy Smart";
    public string AddressHint => "switch.example.com. The web page of the switch, without HTTPS because it has none.";
    public string[] Steps =>
    [
        "Give the switch a password that you use nowhere else. It has one account only, so Nexus gets the same one as you, and it may do everything.",
        "Its web page has no encryption. Keep the switch in a network that only Nexus and admins reach.",
        "It lets in one person at a time: when Nexus reads it, you may have to sign in again. Collecting once an hour is enough.",
        "Nexus shows its ports, VLANs and power. What is behind a port, only the next switch can tell.",
    ];
    public SourceField[] Fields =>
    [
        new("user", "User", "Usually admin"),
        new("password", "Password", Secret: true),
        new(InTheClear, "Send the password without encryption", "The switch knows no other way. Whoever can read traffic between Nexus and the switch then has the password, and can change the switch.", IsFlag: true),
    ];

    public string? ParseAddress(string text)
    {
        text = text.Trim();
        if (!text.Contains("://"))
            text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri is { Scheme: "http", UserInfo: "" } && uri.Host != "" ? $"http://{uri.Host}:{uri.Port}/" : null;
    }

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        if (connection[InTheClear] != "true")
            throw new SourceException("Its web page has no encryption. Allow sending the password without it, on the page to edit this source. Nothing was sent.");
        await using var session = await SwitchWebSession.OpenAsync(connection.Address, connection["user"], connection["password"], ct);
        var snapshot = new Snapshot();
        var system = await session.GetAsync(SwitchWebSession.System, "info_ds", ct);
        string? About(string field) => system.Texts("info_ds", field) is [var text] ? Clean(text) : null;
        // Its address says which switch this is.
        var mac = MacAddress.Parse(About("macStr")) ?? throw new SourceException("It did not give its MAC address.");
        var (name, model) = (About("descriStr"), About("hardwareStr"));

        var ports = await session.GetAsync(SwitchWebSession.Ports, "all_info", ct);
        // The lists are longer than there are ports.
        var count = ports.Number("max_port_num") ?? 0;
        var (enabled, speed) = (ports.Numbers("all_info", "state"), ports.Numbers("all_info", "spd_act"));
        if (count is < 1 or > 64 || enabled.Count < count || speed.Count < count)
            throw new SourceException("Its list of ports is not as expected.");

        SwitchPage? vlans = null, portVlans = null, power = null;
        await TryAsync("VLANs", async () =>
        {
            var page = await session.GetAsync(SwitchWebSession.Vlans, "qvlan_ds", ct);
            if (page.Number("qvlan_ds", "state") != 1)
                return; // it uses none, or a kind of its own that has no numbers
            var second = await session.GetAsync(SwitchWebSession.PortVlans, "pvid_ds", ct);
            var known = page.Numbers("qvlan_ds", "vids").Count;
            if (page.Number("qvlan_ds", "count") is not { } used || used < 0 || used > known || page.Numbers("qvlan_ds", "tagMbrs").Count < used || page.Numbers("qvlan_ds", "untagMbrs").Count < used || second.Numbers("pvid_ds", "pvids").Count < count)
                throw new SourceException("Its list of VLANs is not as expected.");
            (vlans, portVlans) = (page, second);
        });
        if (HasPower().IsMatch(model ?? ""))
            await TryAsync("Power", async () => power = await session.GetAsync(SwitchWebSession.Power, "portConfig", ct));

        var ids = vlans?.Numbers("qvlan_ds", "vids").Take(vlans.Number("qvlan_ds", "count") ?? 0).ToList() ?? [];
        var names = vlans?.Texts("qvlan_ds", "names") ?? [];
        var tagged = vlans?.Numbers("qvlan_ds", "tagMbrs") ?? [];
        List<InterfaceFact> interfaces = [new("Management") { Mac = mac, Kind = InterfaceKind.Management, Addresses = Network.ParseAddress(About("ipStr")) is { } ip ? [new(ip, LastSeenAt: DateTimeOffset.UtcNow)] : [] }];
        for (var i = 0; i < count; i++)
        {
            var bit = 1L << i; // the first port is the lowest
            int? own = portVlans is not null && portVlans.Numbers("pvid_ds", "pvids")[i] is > 0 and < 4095 and var id ? (int)id : null;
            interfaces.Add(new($"Port {i + 1}")
            {
                IsEnabled = enabled[i] == 1, IsUp = speed[i] != 0, SpeedMbps = speed[i] switch { 2 or 3 => 10, 4 or 5 => 100, 6 => 1000, _ => null }, Poe = PowerOf(power, i),
                UntaggedVlan = own, TaggedVlans = [.. ids.Where((v, at) => v is > 0 and < 4095 && v != own && (tagged[at] & bit) != 0).Select(v => (int)v).Distinct().Order()],
            });
        }
        snapshot.Devices.Add(new("device/" + MacAddress.Format(mac))
        {
            // Until someone gives it a name, it is called like its model.
            IsWhole = true, Kind = DeviceKind.Switch, Name = name is not null && model?.StartsWith(name, StringComparison.OrdinalIgnoreCase) == true ? null : name,
            Manufacturer = "TP-Link", Model = model, Software = About("firmwareStr") is { } version ? "Firmware " + version : null, Interfaces = interfaces,
            Vlans = [.. ids.Select((id, at) => (Id: id, Name: Clean(names.ElementAtOrDefault(at)))).Where(v => v.Id is > 0 and < 4095).DistinctBy(v => v.Id).Select(v => new VlanFact((int)v.Id, v.Name ?? $"VLAN {v.Id}"))],
        });
        return snapshot;

        async Task TryAsync(string what, Func<Task> read)
        {
            try
            {
                await read();
            }
            catch (SourceException e)
            {
                snapshot.Problems.Add($"{what}: {e.Message}");
            }
        }
    }

    /// <summary>Not every port of such a switch gives power. The first ones do.</summary>
    private static Poe? PowerOf(SwitchPage? page, int at)
    {
        if (page is null || at >= (page.Number("poe_port_num") ?? 0))
            return null;
        var (state, status) = (page.Numbers("portConfig", "state"), page.Numbers("portConfig", "powerstatus"));
        return at >= state.Count ? null : state[at] switch { 0 => Poe.Off, 1 => at < status.Count && status[at] == 2 ? Poe.Delivering : Poe.On, _ => null };
    }

    private static string? Clean(string? text) => string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim() switch { "" => null, { Length: > 200 } value => value[..200], var value => value };

    /// <summary>A P behind the number of ports, as in TL-SG105PE.</summary>
    [GeneratedRegex(@"^TL-S\w\d+M?P", RegexOptions.IgnoreCase)]
    private static partial Regex HasPower();
}
