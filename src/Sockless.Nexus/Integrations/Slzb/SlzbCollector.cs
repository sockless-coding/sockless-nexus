using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Slzb;

/// <summary>
/// SMLIGHT SLZB coordinators: a box on the network with one or more radios, each for Zigbee or Thread. It only passes on what others
/// send over them, so it doesn't know the devices. SMLIGHT made these two addresses for Home Assistant; the names in them follow its
/// own library, pysmlight 0.6.3 (Apache 2.0).
/// </summary>
public sealed class SlzbCollector : ICollector
{
    internal const string InTheClear = "clear";

    public SourceKind Kind => SourceKind.Slzb;
    public string Label => "SMLIGHT SLZB coordinator";
    public string AddressHint => "coordinator.example.com. The address of its web page. Put https:// in front if it has a certificate.";
    public string[] Steps =>
    [
        "Set a user and password on its web page. Without them, everyone in your network can change it.",
        "It has one account only, so Nexus gets the same one as you. Nexus only reads with it.",
        "Its web page usually has no encryption. Keep it in a network that you trust.",
        "Nexus shows its radios, what each is used for, and its software. The Zigbee devices come from Zigbee2MQTT, which is a source of its own.",
    ];
    public SourceField[] Fields =>
    [
        new(InTheClear, "Send the password without encryption", "Only needed without HTTPS. Whoever can read traffic between Nexus and the coordinator then has the password, and can change it.", IsFlag: true),
        new("user", "User", "Leave both out if it has no password.", IsOptional: true),
        new("password", "Password", Secret: true, IsOptional: true),
    ];

    public string? ParseAddress(string text) => PinnedHttp.ParseAnyAddress(text, 80);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        if (connection["password"] != "")
        {
            if (!PinnedHttp.IsEncrypted(connection.Address) && connection[InTheClear] != "true")
                throw new SourceException("Its address has no encryption. Allow sending the password without it, on the page to edit this source. Nothing was sent.");
            http.AddHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection["user"]}:{connection["password"]}")));
        }
        var info = await ReadAsync(http, "ha_info", "Info", ct);
        // Its address says which box this is.
        var mac = MacAddress.Parse(info.Text("MAC")) ?? throw new SourceException("It did not give its MAC address.");

        var (snapshot, now) = (new Snapshot(), DateTimeOffset.UtcNow);
        JsonElement sensors = default;
        try
        {
            sensors = await ReadAsync(http, "ha_sensors", "Sensors", ct);
        }
        catch (SourceException e)
        {
            snapshot.Problems.Add($"Temperatures and connections: {e.Message}");
        }

        var radios = info.Items("radios").ToList();
        if (radios.Count == 0 && info.Text("zb_hw") is not null)
            radios.Add(info); // older software only knows one
        snapshot.Devices.Add(new("device/" + MacAddress.Format(mac))
        {
            IsWhole = true, Kind = DeviceKind.SmartHomeHub, Manufacturer = "SMLIGHT", Model = Clean(info.Text("model")), Name = Clean(info.Text("hostname")),
            Software = Clean(info.Text("sw_version")) is { } version ? "SLZB-OS " + version.TrimStart('v') : null,
            Interfaces = [new(sensors.Flag("ethernet") ? "Ethernet" : sensors.Flag("wifi_connected") ? "Wi-Fi" : "Network") { Mac = mac, Kind = InterfaceKind.Management, Addresses = Network.ParseAddress(info.Text("device_ip")) is { } ip && !ip.Equals(IPAddress.Any) ? [new(ip, LastSeenAt: now)] : [] }],
            Hardware = sensors.ValueKind != JsonValueKind.Object ? null : new(null, null, null, []) { ProcessorTemperature = Degrees(sensors, "esp32_temp"), StartedAt = Since(sensors.Number("uptime"), now) },
            Radios = [.. radios.Select((r, at) => Radio(r, at, sensors, now))],
        });
        return snapshot;
    }

    private static async Task<JsonElement> ReadAsync(PinnedHttp http, string path, string part, CancellationToken ct)
    {
        try
        {
            return (await http.GetAsync(path, ct)).Field(part) is { ValueKind: JsonValueKind.Object } found ? found : throw new SourceException("It doesn't answer like an SLZB coordinator.");
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.NotFound)
        {
            throw new SourceException("It has no page for other programs. Is this an SLZB coordinator? Then update its software.", e);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.Unauthorized)
        {
            throw new SourceException("It refused the user or password.", e);
        }
    }

    private static RadioFact Radio(JsonElement radio, int at, JsonElement sensors, DateTimeOffset now)
    {
        var type = radio.Number("zb_type");
        var role = type switch
        {
            -1 => RadioRole.Unused,
            0 => RadioRole.ZigbeeCoordinator,
            1 => RadioRole.ZigbeeRouter,
            2 or 8 => RadioRole.Thread, // for a border router elsewhere, or for the one in the box itself
            4 => RadioRole.ZigbeeHub,
            5 or 6 or 7 => RadioRole.ZWave,
            _ => RadioRole.Unknown,
        };
        // How long somebody has been connected to it. A router needs nobody, and neither does the hub in the box.
        var used = role is RadioRole.Unused or RadioRole.ZigbeeRouter or RadioRole.ZigbeeHub ? null : sensors.Number(type == 8 ? "otbr_uptime" : at == 0 ? "socket_uptime" : $"socket{at + 1}_uptime");
        return new(Clean(radio.Text("zb_hw")) ?? $"Radio {at + 1}", role, radio.Text("zb_version") is { } version and not "-1" ? Clean(version) : null,
            Degrees(sensors, at == 0 ? "zb_temp" : $"zb_temp{at + 1}"), used is null ? null : used > 0, Since(used, now));
    }

    private static int? Degrees(JsonElement sensors, string name) => double.TryParse(sensors.Text(name), CultureInfo.InvariantCulture, out var degrees) && degrees is > -60 and < 200 and not 0 ? (int)Math.Round(degrees) : null;

    private static DateTimeOffset? Since(long? seconds, DateTimeOffset now) => seconds is > 0 and < 3_000_000_000 ? now.AddSeconds(-seconds.Value) : null;

    private static string? Clean(string? text) => string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim() switch { "" => null, { Length: > 200 } value => value[..200], var value => value };
}
