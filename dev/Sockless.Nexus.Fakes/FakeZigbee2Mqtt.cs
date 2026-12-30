using System.Net.WebSockets;
using System.Text.Json;

namespace Sockless.Nexus.Fakes;

/// <summary>Answers like the frontend of Zigbee2MQTT, without HTTPS. The names and the order follow the source of version 2.14.</summary>
public sealed class FakeZigbee2Mqtt : FakeHttps
{
    public const string Token = "made-up-zigbee-token";
    public const string Hub = "0x00124b0000000001";

    protected override bool HasCertificate => false;

    /// <summary>Everything that was sent to it. Each message would be a command.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Received { get; } = [];

    public string State { get; set; } = "online";
    public bool HasAvailability { get; set; } = true;
    public bool IsOpen { get; set; }

    /// <summary>Devices whose state it leaves out.</summary>
    public HashSet<string> Silent { get; } = [];

    /// <summary>Each with what it says about itself, and whether it is online.</summary>
    public Dictionary<string, (object Device, Dictionary<string, object?> State, bool IsOnline)> Devices { get; } = new()
    {
        ["hall/motion"] = (Device("0x00124b0000000010", "hall/motion", "EndDevice", "Example", "MS-1", "Motion sensor", "Behind the coats"), new() { ["battery"] = 100, ["occupancy"] = true, ["linkquality"] = 120, ["last_seen"] = "2026-12-30T10:00:00+01:00" }, true),
        ["kitchen lamp"] = (Device("0x00124b0000000011", "kitchen lamp", "Router", "Example", "BULB-2", "Dimmable bulb"), new() { ["state"] = "ON", ["linkquality"] = 200, ["last_seen"] = 1798624800000, ["update"] = new { state = "available", installed_version = 1, latest_version = 2 } }, true),
        ["cellar door"] = (Device("0x00124b0000000012", "cellar door", "EndDevice", "Example", "DS-1", "Door sensor"), new() { ["battery"] = 7, ["contact"] = false, ["linkquality"] = 30, ["last_seen"] = "2026-12-28T10:00:00Z" }, false),
        ["0x00124b0000000013"] = (Device("0x00124b0000000013", "0x00124b0000000013", "EndDevice", null, null, null), new() { ["battery_low"] = false, ["linkquality"] = 0 }, true),
    };

    public static object Device(string address, string name, string type, string? vendor, string? model, string? what, string? description = null) => new
    {
        ieee_address = address, type, network_address = 1234, supported = model is not null, friendly_name = name, disabled = false, description,
        definition = model is null ? null : new { model, vendor, description = what, supports_ota = true }, power_source = type == "Router" ? "Mains (single phase)" : "Battery",
        software_build_id = "1.0.2", model_id = "raw-model", manufacturer = "raw-maker", interview_completed = model is not null, interviewing = false,
    };

    protected override async Task AnswerAsync(HttpContext context)
    {
        if (context.Request.Path != "/api" || context.Request.Headers.Upgrade != "websocket")
        {
            context.Response.StatusCode = 404;
            return;
        }
        var ct = context.RequestAborted;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        if (context.Request.Query["token"] != Token)
        {
            await socket.CloseAsync((WebSocketCloseStatus)4401, "Unauthorized", ct);
            return;
        }
        await SendAsync("bridge/state", new { state = State });
        await SendAsync("bridge/info", new
        {
            version = "2.14.4", coordinator = new { ieee_address = Hub, type = "EmberZNet", meta = new { } }, network = new { pan_id = 6754, channel = 15 },
            permit_join = IsOpen, restart_required = false, config = new { advanced = new { last_seen = "ISO_8601" } },
        });
        await SendAsync("bridge/devices", Devices.Values.Select(d => d.Device).Prepend(new { ieee_address = Hub, type = "Coordinator", friendly_name = "Coordinator", network_address = 0, supported = true, disabled = false, interview_completed = true }));
        if (HasAvailability)
            foreach (var (name, device) in Devices)
                await SendAsync($"{name}/availability", new { state = device.IsOnline ? "online" : "offline" });
        foreach (var (name, device) in Devices.Where(d => !Silent.Contains(d.Key)))
            await SendAsync(name, device.State);

        var buffer = new byte[16 * 1024];
        try
        {
            while (await socket.ReceiveAsync(buffer, ct) is { MessageType: not WebSocketMessageType.Close } part)
                Received.Enqueue(System.Text.Encoding.UTF8.GetString(buffer, 0, part.Count));
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
        }

        Task SendAsync(string topic, object payload) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { topic, payload }), WebSocketMessageType.Text, true, ct);
    }
}
