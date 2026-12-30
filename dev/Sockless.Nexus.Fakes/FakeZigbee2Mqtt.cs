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

    /// <summary>What it says when it is asked to question the network. Null when it can't.</summary>
    public object? Map { get; set; } = new
    {
        nodes = new object[]
        {
            new { ieeeAddr = Hub, type = "Coordinator", failed = Array.Empty<string>() }, new { ieeeAddr = "0x00124b0000000011", type = "Router", failed = Array.Empty<string>() },
            new { ieeeAddr = "0x00124b0000000020", type = "Router", failed = new[] { "lqi" } }, new { ieeeAddr = "0x00124b0000000010", type = "EndDevice" }, new { ieeeAddr = "0x00124b0000000012", type = "EndDevice" }, new { ieeeAddr = "0x00124b0000000013", type = "EndDevice" },
        },
        links = new[]
        {
            Link("0x00124b0000000011", Hub, 180, 2), Link(Hub, "0x00124b0000000011", 170, 2), Link("0x00124b0000000010", "0x00124b0000000011", 140, 1),
            Link("0x00124b0000000010", Hub, 20, 1), // it moved, and the coordinator didn't forget it yet
            Link("0x00124b0000000013", Hub, 90, 1),
        },
    };

    /// <summary>It waits for this before it answers.</summary>
    public Task Asked { get; set; } = Task.CompletedTask;

    /// <summary>How long the routers need.</summary>
    public TimeSpan Takes { get; set; }

    /// <param name="relationship">What the device is to the router: 1 is a child, 2 another router.</param>
    public static object Link(string device, string router, int signal, int relationship) => new { source = new { ieeeAddr = device, networkAddress = 1 }, target = new { ieeeAddr = router, networkAddress = 2 }, lqi = signal, relationship };

    /// <summary>Devices whose state it leaves out.</summary>
    public HashSet<string> Silent { get; } = [];

    /// <summary>Each with what it says about itself, and whether it is online.</summary>
    public Dictionary<string, (object Device, Dictionary<string, object?> State, bool IsOnline)> Devices { get; } = new()
    {
        ["hall/motion"] = (Device("0x00124b0000000010", "hall/motion", "EndDevice", "Example", "MS-1", "Motion sensor", "Behind the coats", [Measured("binary", "occupancy"), Measured("numeric", "battery")]), new() { ["battery"] = 100, ["occupancy"] = true, ["linkquality"] = 120, ["last_seen"] = "2026-12-30T10:00:00+01:00" }, true),
        ["kitchen lamp"] = (Device("0x00124b0000000011", "kitchen lamp", "Router", "Example", "BULB-2", "Dimmable bulb", null, [Switched("light", "state")]), new() { ["state"] = "ON", ["linkquality"] = 200, ["last_seen"] = 1798624800000, ["update"] = new { state = "available", installed_version = 1, latest_version = 2 } }, true),
        ["cellar door"] = (Device("0x00124b0000000012", "cellar door", "EndDevice", "Example", "DS-1", "Door sensor", null, [Measured("binary", "contact")]), new() { ["battery"] = 7, ["contact"] = false, ["linkquality"] = 30, ["last_seen"] = "2026-12-28T10:00:00Z" }, false),
        ["0x00124b0000000013"] = (Device("0x00124b0000000013", "0x00124b0000000013", "EndDevice", null, null, null), new() { ["battery_low"] = false, ["linkquality"] = 0 }, true),
    };

    public static object Measured(string type, string name, string? category = null) => category is null ? new { type, name, property = name, access = 1 } : new { type, name, property = name, access = 1, category };
    public static object Switched(string type, string property) => new { type, features = new[] { new { type = "binary", name = "state", property, access = 7 } } };

    public static object Device(string address, string name, string type, string? vendor, string? model, string? what, string? description = null, object[]? exposes = null) => new
    {
        ieee_address = address, type, network_address = 1234, supported = model is not null, friendly_name = name, disabled = false, description,
        definition = model is null ? null : new { model, vendor, description = what, supports_ota = true, exposes = exposes ?? [] }, power_source = type == "Router" ? "Mains (single phase)" : "Battery",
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
            {
                Received.Enqueue(System.Text.Encoding.UTF8.GetString(buffer, 0, part.Count));
                var message = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, part.Count));
                if (message.GetProperty("topic").GetString() != "bridge/request/networkmap")
                    continue;
                await Asked.WaitAsync(ct);
                await Task.Delay(Takes, ct);
                var transaction = message.GetProperty("payload").GetProperty("transaction").GetString();
                await SendAsync("bridge/response/networkmap", new { data = new { type = "raw", routes = false, value = new { nodes = Array.Empty<object>() } }, status = "ok", transaction = "of somebody else" });
                await SendAsync("bridge/response/networkmap", Map is null ? new { data = new { }, status = "error", error = "It is broken", transaction } : new { data = new { type = "raw", routes = false, value = Map }, status = "ok", transaction });
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
        }

        Task SendAsync(string topic, object payload) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { topic, payload }), WebSocketMessageType.Text, true, ct);
    }
}
