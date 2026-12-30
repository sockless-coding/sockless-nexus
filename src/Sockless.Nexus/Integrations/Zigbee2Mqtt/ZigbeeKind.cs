using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Zigbee2Mqtt;

/// <summary>
/// What a Zigbee device is, from what Zigbee2MQTT says that it can do. That is about the model, not about what the device measures.
/// See https://www.zigbee2mqtt.io/guide/usage/exposes.html and lib/exposes.ts of zigbee-herdsman-converters.
/// </summary>
internal static class ZigbeeKind
{
    public static DeviceKind Of(JsonElement definition)
    {
        var all = definition.Items("exposes").Where(e => e.ValueKind == JsonValueKind.Object).ToList();
        bool Has(string type) => all.Exists(e => e.Text("type") == type);
        // Settings, such as a child lock or the detection of an open window, can look like a lock or switch too. Theirs isn't called "state".
        bool Is(string type) => all.Exists(e => e.Text("type") == type && e.Items("features").Any(f => f.Text("property") is { } name && (name == "state" || name.StartsWith("state_", StringComparison.Ordinal))));

        // The most telling first: a thermostat has switches, and a plug has sensors.
        return Has("climate") ? DeviceKind.Thermostat
            : Is("lock") ? DeviceKind.Lock
            : Has("cover") ? DeviceKind.Blind
            : Has("light") ? DeviceKind.Light
            : Has("fan") ? DeviceKind.Appliance
            : Is("switch") ? DeviceKind.SmartPlug
            : all.Exists(e => e.Text("type") == "enum" && e.Text("name") == "action") ? DeviceKind.RemoteControl
            : all.Exists(Measures) ? DeviceKind.Sensor
            : DeviceKind.SmartHome;
    }

    private static bool Measures(JsonElement expose) => expose.Text("type") is "binary" or "numeric" && expose.Text("category") is null
        && expose.Text("name") is not (null or "linkquality" or "battery" or "battery_low" or "voltage");
}
