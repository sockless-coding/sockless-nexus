using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.HomeAssistant;

/// <summary>
/// The Matter devices of a Home Assistant that use Thread. Which ones do, it only tells for one at a time, and for that it sends each
/// device a question over the radio. That costs the battery of some, so every device is asked once and the answer is remembered until
/// Nexus restarts. See components/matter/api.py of Home Assistant 2026.12 and client.py of matter-python-client 1.6.
/// </summary>
internal sealed class ThreadReader(TimeProvider time)
{
    /// <summary>A collection may take five minutes. What is left over is asked the next time.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2), Retry = TimeSpan.FromHours(1);
    private const string Matter = "matter", IdPrefix = "deviceid_";

    /// <param name="IsThread">Null when it didn't say.</param>
    private sealed record Answer(bool? IsThread, bool? Sleeps, string? Network, DateTimeOffset At);

    private sealed record Listed(string Id, string Key, JsonElement Device)
    {
        public string Name => Device.Text("name_by_user") ?? Device.Text("name") ?? "Thread device";
    }

    private readonly ConcurrentDictionary<(string Address, string Key), Answer> _answers = [];

    public async Task ReadAsync(PinnedHttp http, HomeAssistantSocket socket, SourceConnection connection, JsonElement entities, Func<string, Task<JsonElement?>> stateOf, Snapshot snapshot, CancellationToken ct)
    {
        if (await socket.DevicesAsync(ct) is not { ValueKind: JsonValueKind.Array } registry)
        {
            snapshot.Problems.Add("It doesn't list its devices, so Nexus can't find those that use Thread.");
            return;
        }
        var all = registry.EnumerateArray().Select(d => (Device: d, Id: d.Text("id"), Key: KeyOf(d))).Where(d => d.Id is not null && d.Key is not null).ToList();
        var ids = all.Select(d => d.Id).ToHashSet();
        // What is behind a bridge doesn't use Thread itself. One that was turned off has nobody to ask.
        var devices = all.Where(d => d.Device.Text("disabled_by") is null && !(d.Device.Text("via_device_id") is { } via && ids.Contains(via))).Select(d => new Listed(d.Id!, d.Key!, d.Device)).DistinctBy(d => d.Key).ToList();

        var now = time.GetUtcNow();
        var open = devices.Where(d => !_answers.TryGetValue((connection.Address, d.Key), out var known) || (known.IsThread is null && now - known.At >= Retry)).ToList();
        if (open.Count > 0)
            await AskAsync(http, connection, open, ct);

        List<string> unknown = [];
        foreach (var device in devices)
        {
            var answer = _answers.GetValueOrDefault((connection.Address, device.Key));
            if (answer?.IsThread is null)
                unknown.Add(device.Name);
            else if (answer.IsThread.Value)
                snapshot.Devices.Add(new($"thread/{device.Key}")
                {
                    IsWhole = true, IsWireless = true, Kind = KindOf(entities, device.Id), Name = device.Name, Manufacturer = device.Device.Text("manufacturer"), Model = device.Device.Text("model"),
                    SerialNumber = device.Device.Text("serial_number"), Software = device.Device.Text("sw_version"),
                    Thread = new(answer.Network, answer.Sleeps, await IsOnlineAsync(entities, device.Id, stateOf)),
                });
        }
        if (unknown.Count > 0)
            snapshot.Problems.Add($"It didn't say yet whether these use Thread: {string.Join(", ", unknown.Order(StringComparer.CurrentCultureIgnoreCase))}.");
    }

    /// <summary>On a connection of its own: when a device keeps it waiting, the rest of the collection doesn't suffer.</summary>
    private async Task AskAsync(PinnedHttp http, SourceConnection connection, List<Listed> devices, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        try
        {
            using var socket = await HomeAssistantSocket.OpenAsync(http, connection["token"], ct);
            foreach (var device in devices.TakeWhile(_ => started.Elapsed < Limit))
            {
                // Before it is asked, so that one that never answers doesn't keep the others from their turn.
                _answers[(connection.Address, device.Key)] = new(null, null, null, time.GetUtcNow());
                var about = await socket.MatterDeviceAsync(device.Id, ct);
                _answers[(connection.Address, device.Key)] = new(about?.Text("network_type") switch { null or "unknown" => null, var type => type == "thread" }, about?.Text("node_type") switch
                {
                    "sleepy_end_device" => true,
                    "end_device" or "routing_end_device" => false,
                    _ => null,
                }, about?.Text("network_name"), time.GetUtcNow());
            }
        }
        catch (SourceException)
        {
            // Those without an answer are named as a problem.
        }
    }

    /// <summary>
    /// Home Assistant knows it without asking the device: then everything of the device is "unavailable". What else the state says is
    /// about what is measured or switched, and goes no further than here.
    /// </summary>
    private static async Task<bool?> IsOnlineAsync(JsonElement entities, string device, Func<string, Task<JsonElement?>> stateOf)
    {
        foreach (var entity in entities.EnumerateArray().Where(e => e.Text("di") == device && e.Text("pl") == Matter).Select(e => e.Text("ei")).OfType<string>().Order(StringComparer.Ordinal))
            if ((await stateOf(entity))?.Text("state") is { } state)
                return state != "unavailable";
        return null;
    }

    /// <summary>From what kinds of entities it has, the most telling first. "ec" marks what is only a setting or about the device itself.</summary>
    private static DeviceKind KindOf(JsonElement entities, string device)
    {
        var domains = entities.EnumerateArray().Where(e => e.Text("di") == device && e.Text("pl") == Matter && e.Field("ec") is null).Select(e => e.Text("ei")?.Split('.')[0]).ToHashSet();
        return domains.Contains("climate") ? DeviceKind.Thermostat
            : domains.Contains("lock") ? DeviceKind.Lock
            : domains.Contains("cover") ? DeviceKind.Blind
            : domains.Contains("light") ? DeviceKind.Light
            : domains.Contains("fan") || domains.Contains("vacuum") ? DeviceKind.Appliance
            : domains.Contains("media_player") ? DeviceKind.Speaker
            : domains.Contains("switch") ? DeviceKind.SmartPlug
            : domains.Contains("event") ? DeviceKind.RemoteControl
            : domains.Contains("binary_sensor") || domains.Contains("sensor") ? DeviceKind.Sensor
            : DeviceKind.SmartHome;
    }

    /// <summary>What Matter calls the device, which stays the same until it joins anew.</summary>
    internal static string? KeyOf(JsonElement device) =>
        device.Items("identifiers").Where(i => i.ValueKind == JsonValueKind.Array && i.GetArrayLength() == 2 && i[0].ValueKind == JsonValueKind.String && i[0].GetString() == Matter && i[1].ValueKind == JsonValueKind.String)
            .Select(i => i[1].GetString()!).Where(i => i.StartsWith(IdPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).FirstOrDefault()?[IdPrefix.Length..];
}
