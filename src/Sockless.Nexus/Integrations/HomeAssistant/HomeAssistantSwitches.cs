using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.HomeAssistant;

/// <summary>A light or switch in Home Assistant, with what says for certain which device it is.</summary>
/// <param name="Part">Its own name, for one of several on a device.</param>
/// <param name="Zigbee">The address in a Zigbee network, as Zigbee2MQTT writes it.</param>
/// <param name="Matter">What the record of a Matter device over Thread is called.</param>
public sealed record HomeSwitch(string Entity, string Device, string Name, string? Part, bool IsLight, string? Model, List<PhysicalAddress> Macs, string? Zigbee, string? Matter);

/// <summary>
/// Lists what could be switched, for an Admin who chooses from it. Only reads, and only when somebody looks: nothing of it is stored
/// until it is chosen.
/// </summary>
public static partial class HomeAssistantSwitches
{
    /// <summary>These make switches of ports, clients and machines. Nexus changes those itself, with the rules for them.</summary>
    private static readonly HashSet<string> Left = ["unifi", "proxmoxve", "pfsense", "opnsense", "hassio"];

    public static async Task<List<HomeSwitch>> ListAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        using var socket = await HomeAssistantSocket.OpenAsync(http, connection["token"], ct);
        if ((await socket.EntitiesAsync(ct))?.Field("entities") is not { ValueKind: JsonValueKind.Array } entities || await socket.DevicesAsync(ct) is not { ValueKind: JsonValueKind.Array } registry)
            throw new SourceException("It doesn't list its entities and devices.");
        var devices = registry.EnumerateArray().Where(d => d.Text("id") is not null && d.Text("disabled_by") is null).DistinctBy(d => d.Text("id")).ToDictionary(d => d.Text("id")!);
        List<HomeSwitch> all = [];
        foreach (var entity in entities.EnumerateArray())
            // "ec" marks what is only a setting of a device, such as a child lock, and "hb" what somebody hid.
            if (entity.Text("ei") is { } id && IsSwitch(id) && entity.Field("ec") is null && !entity.Flag("hb") && !Left.Contains(entity.Text("pl") ?? "") && entity.Text("di") is { } of && devices.TryGetValue(of, out var device))
                all.Add(new(id, of, device.Text("name_by_user") ?? device.Text("name") ?? id, entity.Text("en"), id.StartsWith("light.", StringComparison.Ordinal), device.Text("model"),
                    [.. Pairs(device, "connections").Where(c => c.Kind == "mac").Select(c => MacAddress.Parse(c.Value)).OfType<PhysicalAddress>().Where(m => !MacAddress.IsShared(m))],
                    Pairs(device, "identifiers").Where(i => i.Kind == "mqtt").Select(i => Zigbee2Mqtt().Match(i.Value)).Where(m => m.Success).Select(m => m.Groups[1].Value).FirstOrDefault(),
                    ThreadReader.KeyOf(device) is { } matter ? $"thread/{matter}" : null));
        return all;
    }

    /// <summary>Only these two kinds, and nothing that could mean something else in a path or a message.</summary>
    public static bool IsSwitch(string entity) => Entity().IsMatch(entity);

    private static IEnumerable<(string Kind, string Value)> Pairs(JsonElement device, string name) =>
        device.Items(name).Where(p => p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 2 && p[0].ValueKind == JsonValueKind.String && p[1].ValueKind == JsonValueKind.String).Select(p => (p[0].GetString()!, p[1].GetString()!));

    [GeneratedRegex(@"^(light|switch)\.[a-z0-9_]{1,200}\z")]
    private static partial Regex Entity();

    /// <summary>See getDevicePayload in lib/extension/homeassistant.ts of Zigbee2MQTT. Groups have another form.</summary>
    [GeneratedRegex(@"^zigbee2mqtt_(0x[0-9a-f]{16})\z")]
    private static partial Regex Zigbee2Mqtt();
}
