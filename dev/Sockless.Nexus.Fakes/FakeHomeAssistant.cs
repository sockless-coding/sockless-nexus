using System.Net.WebSockets;
using System.Text.Json;

namespace Sockless.Nexus.Fakes;

/// <summary>Answers like Home Assistant OS to a user who isn't an administrator. The names follow the source of Home Assistant 2026.12.</summary>
public sealed class FakeHomeAssistant : FakeHttps
{
    public const string Token = "made-up-home-assistant-token";

    public string State { get; set; } = "RUNNING";

    /// <summary>Every command that came over the WebSocket.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Commands { get; } = [];

    /// <summary>With what each is about: its integration, translation key, state and attributes.</summary>
    public Dictionary<string, (string Platform, string? Key, string State, object Attributes)> Entities { get; } = new()
    {
        ["update.home_assistant_core_update"] = ("hassio", "update", "on", Update("Home Assistant Core", "2026.12.3", "2026.12.4")),
        ["update.home_assistant_operating_system_update"] = ("hassio", "update", "off", Update("Home Assistant Operating System", "17.0", "17.0")),
        ["update.home_assistant_supervisor_update"] = ("hassio", "update", "on", Update("Home Assistant Supervisor", "2026.12.0", "2026.12.1", auto: true)),
        ["update.example_app_update"] = ("hassio", "update", "off", Update("Example app", "1.0", "1.0")),
        ["update.kitchen_plug_firmware"] = ("shelly", null, "on", Update("Kitchen plug", "1", "2")),
        ["sensor.backup_last_successful_automatic_backup"] = ("backup", "last_successful_automatic_backup", "2026-12-30T03:45:00+00:00", new { }),
        ["person.somebody"] = ("person", null, "home", new { }),
    };

    /// <summary>Its Matter devices with how they are connected. Null when it can't say.</summary>
    public Dictionary<string, (string Name, string? Via, string? Network, string Role, string State)> Matter { get; } = new()
    {
        ["door"] = ("Garden door", null, "thread", "sleepy_end_device", "off"),
        ["plug"] = ("Heater plug", null, "thread", "routing_end_device", "unavailable"),
        ["bulb"] = ("Desk bulb", null, "wifi", "end_device", "on"),
        ["bridge"] = ("Bridge", null, "ethernet", "bridge", "on"),
        ["behind"] = ("Lamp behind the bridge", "bridge", "ethernet", "bridge", "on"),
    };

    /// <summary>The devices that were asked something over the radio.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Asked { get; } = [];

    public List<object> Issues { get; } =
    [
        Issue("issue_addon_boot_fail", "error", new { addon = "Example app" }),
        Issue("automatic_backup_failed", "warning", null, domain: "backup"),
        Issue("ignored_one", "warning", null, ignored: true),
    ];

    public static object Update(string title, string installed, string latest, bool auto = false) => new { title, installed_version = installed, latest_version = latest, auto_update = auto, friendly_name = title + " Update" };

    public static object Issue(string key, string severity, object? placeholders, string domain = "hassio", bool ignored = false) => new
    {
        domain, issue_id = key + "_1", translation_key = key, severity, ignored, is_fixable = false, translation_placeholders = placeholders,
    };

    protected override async Task AnswerAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;
        if (path == "/api/websocket" && context.Request.Headers.Upgrade == "websocket")
            await TalkAsync(context);
        else if (context.Request.Headers.Authorization != $"Bearer {Token}")
            context.Response.StatusCode = 401;
        else if (path == "/api/config")
            await context.Response.WriteAsJsonAsync(new { version = "2026.12.3", location_name = "Home", state = State });
        else if (path.StartsWith("/api/states/", StringComparison.Ordinal) && Entities.TryGetValue(path[12..], out var entity))
            await context.Response.WriteAsJsonAsync(new { entity_id = path[12..], state = entity.State, attributes = entity.Attributes });
        else if (path.StartsWith("/api/states/switch.", StringComparison.Ordinal) && Matter.TryGetValue(path["/api/states/switch.".Length..], out var device))
            await context.Response.WriteAsJsonAsync(new { entity_id = path[12..], state = device.State, attributes = new { friendly_name = device.Name } });
        else
            context.Response.StatusCode = 404;
    }

    private async Task TalkAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await SendAsync(new { type = "auth_required", ha_version = "2026.12.3" });
        var isSignedIn = false;
        var buffer = new byte[64 * 1024];
        while (true)
        {
            WebSocketReceiveResult part;
            try
            {
                part = await socket.ReceiveAsync(buffer, ct);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                return;
            }
            if (part.MessageType == WebSocketMessageType.Close)
                return;
            var message = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, part.Count));
            if (!isSignedIn)
            {
                isSignedIn = message.GetProperty("access_token").GetString() == Token;
                await SendAsync(new { type = isSignedIn ? "auth_ok" : "auth_invalid" });
                if (!isSignedIn)
                    return;
                continue;
            }
            var (id, type) = (message.GetProperty("id").GetInt32(), message.GetProperty("type").GetString()!);
            Commands.Enqueue(type);
            object? result = type switch
            {
                "config/entity_registry/list_for_display" => new { entity_categories = new { }, entities = Entities.Select(e => new { ei = e.Key, pl = e.Value.Platform, tk = e.Value.Key, di = (string?)null }).Concat(Matter.Keys.Select(k => new { ei = "switch." + k, pl = "matter", tk = (string?)null, di = (string?)k })) },
                "config/device_registry/list" => Matter.Select(d => Device(d.Key, d.Value.Name, d.Value.Via, "matter", $"deviceid_00000000000000AA-{d.Key}-MatterNodeDevice"))
                    .Append(Device("cam", "Somebody's camera", null, "example", "camera-1")),
                "matter/node_diagnostics" => Diagnose(message.GetProperty("device_id").GetString()!),
                "repairs/list_issues" => new { issues = Issues },
                "frontend/get_translations" => new { resources = new Dictionary<string, string> { ["component.hassio.issues.issue_addon_boot_fail.title"] = "App {addon} failed to start at boot", ["component.backup.issues.automatic_backup_failed.title"] = "Automatic backup could not be created" } },
                _ => null,
            };
            await SendAsync(new { id, type = "result", success = result is not null, result });
        }

        object? Diagnose(string id)
        {
            Asked.Enqueue(id);
            return Matter.GetValueOrDefault(id) is { Network: { } network } device
                ? new { node_id = 1, network_type = network, node_type = device.Role, network_name = network == "thread" ? "example-thread" : null, ip_adresses = Array.Empty<string>(), mac_address = (string?)null, available = device.State != "unavailable" }
                : null;
        }

        static object Device(string id, string name, string? via, string integration, string identifier) => new
        {
            id, name, name_by_user = id == "door" ? "Cellar hatch" : null, via_device_id = via, identifiers = new[] { new[] { integration, identifier } }, disabled_by = (string?)null,
            manufacturer = "Example", model = "TD-1", sw_version = "1.2", serial_number = (string?)null,
        };

        Task SendAsync(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, ct);
    }
}
