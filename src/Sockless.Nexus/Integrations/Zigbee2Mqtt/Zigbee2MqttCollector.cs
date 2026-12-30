using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Zigbee2Mqtt;

/// <summary>
/// The devices of a Zigbee network, from the WebSocket of the frontend of Zigbee2MQTT. It tells everything it knows to whoever
/// connects, so Nexus only listens and never sends a message: a message there is a command. What devices measure and switch comes
/// along, and is thrown away here. The names follow lib/extension/frontend.ts and bridge.ts of Zigbee2MQTT 2.14.
/// </summary>
/// <param name="patience">It sends everything at once, so what isn't there soon doesn't come.</param>
public sealed class Zigbee2MqttCollector(TimeSpan? patience = null) : ICollector
{
    internal const string InTheClear = "clear";
    internal const int Unauthorized = 4401;

    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(20);

    public SourceKind Kind => SourceKind.Zigbee2Mqtt;
    public string Label => "Zigbee2MQTT";
    public string AddressHint => "zigbee.example.com. The address of its web page. Port 8080 is used when there is none. Put https:// in front if it has a certificate.";
    public string[] Steps =>
    [
        "Turn on the frontend of Zigbee2MQTT (frontend: enabled), and give it a token (auth_token). Without one, everyone in your network can control your devices.",
        "Turn on availability there, or nobody knows which devices are offline.",
        "Set last_seen under advanced to ISO_8601, to see when each device was last heard.",
        "The token can do everything that the frontend can. Nexus only listens with it, and keeps nothing of what your devices measure or switch.",
    ];
    public SourceField[] Fields =>
    [
        new(InTheClear, "Send the token without encryption", "Only needed without HTTPS. Whoever can read traffic between Nexus and Zigbee2MQTT then has the token, and can control your devices.", IsFlag: true),
        new("token", "Token", "The auth_token of the frontend. Leave it out if there is none.", Secret: true, IsOptional: true),
    ];

    public string? ParseAddress(string text) => PinnedHttp.ParseAnyAddress(text, 8080);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        using var socket = await OpenAsync(http, connection, ct);
        var heard = await ListenAsync(socket, ct);

        var info = heard.Info;
        var version = Clean(info.Text("version")) ?? throw new SourceException("It doesn't say its version. Is this Zigbee2MQTT?");
        var snapshot = new Snapshot();
        var coordinator = heard.Devices.Find(d => d.Text("type") == "Coordinator");
        // Without its address nothing says which network this is, and everything would seem to hang from nothing.
        var hub = AddressOf(coordinator) ?? throw new SourceException("It doesn't list its coordinator.");
        var about = info.Field("coordinator") ?? default;
        var network = info.Field("network") ?? default;
        snapshot.Devices.Add(new(hub)
        {
            IsWhole = true, Kind = DeviceKind.SmartHomeHub, Name = "Zigbee coordinator",
            ZigbeeNetwork = new(version, (int?)network.Number("channel"), Clean(network.Text("pan_id")))
            {
                IsOpen = info.Flag("permit_join"), NeedsRestart = info.Flag("restart_required"), Coordinator = Clean(about.Text("type")),
            },
        });

        var silent = 0;
        foreach (var device in heard.Devices.Where(d => d.Text("type") != "Coordinator"))
        {
            if (AddressOf(device) is not { } address)
            {
                snapshot.Problems.Add("One of its devices has no address.");
                continue;
            }
            var name = device.Text("friendly_name") ?? address;
            if (!heard.States.TryGetValue(name, out var state))
                silent++;
            snapshot.Devices.Add(Read(device, address, name, state, heard.Online.TryGetValue(name, out var online) ? online : null, hub));
        }
        if (silent > 0)
            snapshot.Problems.Add($"It didn't say how {silent} of its devices are doing.");
        if (heard.Online.Count == 0 && snapshot.Devices.Count > 1)
            snapshot.Notes.Add("Availability is off in Zigbee2MQTT, so nobody knows which devices are offline.");
        if (info.Field("config")?.Field("advanced")?.Text("last_seen") == "disable")
            snapshot.Notes.Add("It doesn't say when it last heard a device. Set last_seen under advanced to ISO_8601.");
        return snapshot;
    }

    internal static async Task<JsonSocket> OpenAsync(PinnedHttp http, SourceConnection connection, CancellationToken ct)
    {
        var token = connection["token"];
        if (token != "" && !PinnedHttp.IsEncrypted(connection.Address) && connection[InTheClear] != "true")
            throw new SourceException("Its address has no encryption. Allow sending the token without it, on the page to edit this source. Nothing was sent.");
        return new(await http.OpenSocketAsync(token == "" ? "api" : $"api?token={Uri.EscapeDataString(token)}", ct));
    }

    private static DeviceFact Read(JsonElement device, string address, string name, JsonElement state, bool? online, string hub)
    {
        var definition = device.Field("definition") ?? default;
        return new(address)
        {
            IsWhole = true, Kind = ZigbeeKind.Of(definition), Name = Clean(name), UplinkKey = hub, IsWireless = true,
            Manufacturer = Clean(definition.Text("vendor") ?? device.Text("manufacturer")), Model = Clean(definition.Text("model") ?? device.Text("model_id")),
            Software = Clean(device.Text("software_build_id")),
            Zigbee = new(address, device.Text("type") switch { "Router" => ZigbeeRole.Router, "EndDevice" => ZigbeeRole.EndDevice, "GreenPower" => ZigbeeRole.GreenPower, _ => ZigbeeRole.Unknown })
            {
                What = Clean(definition.Text("description")), Description = Clean(device.Text("description")),
                Signal = Between(state.Number("linkquality"), 255), Battery = Between(state.Number("battery"), 100),
                IsBatteryLow = state.Field("battery_low") is { ValueKind: JsonValueKind.True or JsonValueKind.False } low ? low.GetBoolean() : null,
                LastHeardAt = Time(state.Field("last_seen")), IsOnline = online, HasUpdate = state.Field("update")?.Text("state") == "available",
                IsDisabled = device.Flag("disabled"), IsIncomplete = device.Field("interview_completed") is { ValueKind: JsonValueKind.False },
            },
        };
    }

    private sealed class Heard
    {
        public JsonElement Info { get; set; }
        public List<JsonElement> Devices { get; set; } = [];

        /// <summary>By the name of the device, as it is now in Zigbee2MQTT.</summary>
        public Dictionary<string, JsonElement> States { get; } = [];
        public Dictionary<string, bool> Online { get; } = [];
        public bool HasLists => Info.ValueKind == JsonValueKind.Object && Devices.Count > 0;
        public bool IsComplete => HasLists && Devices.TrueForAll(d => d.Text("type") == "Coordinator" || (d.Text("friendly_name") is { } name && States.ContainsKey(name)));
    }

    /// <summary>
    /// First comes what it keeps for everyone, such as its devices and which are online, and then the state of each device. Nothing
    /// marks the end, so it is there when every device was heard.
    /// </summary>
    private async Task<Heard> ListenAsync(JsonSocket socket, CancellationToken ct)
    {
        var heard = new Heard();
        var started = Stopwatch.StartNew();
        while (!heard.IsComplete)
        {
            // Other messages keep coming when something happens, so the limit is for all of it.
            if (_patience - started.Elapsed is var left && left <= TimeSpan.Zero)
                return heard.HasLists ? heard : throw NoLists(null);
            JsonElement message;
            try
            {
                message = await socket.ReceiveAsync(left, ct);
            }
            catch (SocketTimeoutException e)
            {
                return heard.HasLists ? heard : throw NoLists(e);
            }
            catch (SocketClosedException e) when (e.Code == Unauthorized)
            {
                throw new SourceException("It refused the token.", e);
            }
            if (message.Text("topic") is not { } topic || message.Field("payload") is not { } payload)
                continue;
            // Older versions send some states as a word of its own.
            var word = payload.ValueKind == JsonValueKind.String ? payload.GetString() : payload.Text("state");
            if (topic == "bridge/state" && word == "offline")
                throw new SourceException("Zigbee2MQTT is starting or stopping.");
            else if (topic == "bridge/info")
                heard.Info = payload;
            else if (topic == "bridge/devices")
                heard.Devices = [.. payload.Items()];
            else if (topic.StartsWith("bridge/", StringComparison.Ordinal))
                continue;
            else if (topic.EndsWith(Availability, StringComparison.Ordinal) && word is "online" or "offline" && topic.Length > Availability.Length)
                heard.Online[topic[..^Availability.Length]] = word == "online";
            else if (payload.ValueKind == JsonValueKind.Object)
                heard.States[topic] = payload;
        }
        return heard;

        static SourceException NoLists(Exception? e) => new("It didn't list its devices. Is this the address of the frontend of Zigbee2MQTT?", e);
    }

    private const string Availability = "/availability";

    private static string? AddressOf(JsonElement device) => AddressOf(device.Text("ieee_address"));

    internal static string? AddressOf(string? address) =>
        address is { Length: 18 } text && text.StartsWith("0x", StringComparison.Ordinal) && text[2..].All(char.IsAsciiHexDigit) ? text.ToLowerInvariant() : null;

    private static int? Between(long? number, int most) => number >= 0 && number <= most ? (int)number : null;

    /// <summary>As text, or in milliseconds. One that it never heard has the first day of 1970.</summary>
    private static DateTimeOffset? Time(JsonElement? value)
    {
        DateTimeOffset at;
        if (value is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var milliseconds) && milliseconds is > 0 and < 32503680000000)
            at = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        else if (value is not { ValueKind: JsonValueKind.String } text || !DateTimeOffset.TryParse(text.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at))
            return null;
        return at.Year > 2000 ? at.ToUniversalTime() : null;
    }

    private static string? Clean(string? text) => string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim() switch { "" => null, { Length: > 200 } value => value[..200], var value => value };
}
