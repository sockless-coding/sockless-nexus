using System.Diagnostics;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Zigbee2Mqtt;

/// <summary>
/// Has Zigbee2MQTT ask every router who it hears. That changes nothing, but it keeps the network busy for minutes, so only a person
/// starts it, and it is not part of the collector. It is the one message that Nexus ever sends to Zigbee2MQTT, and nothing in it
/// comes from outside. See lib/extension/networkMap.ts of Zigbee2MQTT 2.14.
/// </summary>
public sealed class Zigbee2MqttMesh
{
    private const string Request = "bridge/request/networkmap", Response = "bridge/response/networkmap";

    /// <param name="patience">It takes a second for each router, and much longer for one that doesn't answer.</param>
    public async Task<ZigbeeMeshFact> AskAsync(SourceConnection connection, TimeSpan patience, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        using var socket = await Zigbee2MqttCollector.OpenAsync(http, connection, ct);
        var started = Stopwatch.StartNew();
        var ours = Guid.NewGuid().ToString("N");
        var isAsked = false;
        try
        {
            while (true)
            {
                var left = patience - started.Elapsed;
                var message = await socket.ReceiveAsync(left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1), ct);
                var payload = message.Field("payload") ?? default;
                if (!isAsked)
                {
                    // Its first message shows that the token is right, and that this is Zigbee2MQTT.
                    if (message.Text("topic")?.StartsWith("bridge/", StringComparison.Ordinal) != true)
                        continue;
                    await socket.SendAsync(new { topic = Request, payload = new { type = "raw", routes = false, transaction = ours } }, TimeSpan.FromSeconds(10), ct);
                    isAsked = true;
                }
                // Somebody else may have asked too.
                if (message.Text("topic") != Response || payload.Text("transaction") != ours)
                    continue;
                if (payload.Text("status") != "ok" || payload.Field("data")?.Field("value") is not { ValueKind: JsonValueKind.Object } map)
                    throw new SourceException("Zigbee2MQTT couldn't question the network. Its own log says why.");
                return Read(map);
            }
        }
        catch (SocketClosedException e) when (e.Code == Zigbee2MqttCollector.Unauthorized)
        {
            throw new SourceException("It refused the token.", e);
        }
        catch (SocketTimeoutException e)
        {
            throw new SourceException($"There was no answer within {patience.TotalMinutes:0} minutes.", e);
        }
    }

    private static ZigbeeMeshFact Read(JsonElement map)
    {
        static string? End(JsonElement link, string name) => Zigbee2MqttCollector.AddressOf(link.Field(name)?.Text("ieeeAddr"));
        var routers = map.Items("nodes").Where(n => n.Text("type") is "Coordinator" or "Router").Select(n => (Address: Zigbee2MqttCollector.AddressOf(n.Text("ieeeAddr")), IsSilent: n.Items("failed").Any())).Where(n => n.Address is not null).ToList();
        if (routers.Count == 0)
            throw new SourceException("Its answer has no coordinator in it.");
        // In its table a router says what a neighbour is to it: 1 is a child. The one with the table is the target.
        var links = from link in map.Items("links")
                    let device = End(link, "source")
                    let router = End(link, "target")
                    where device is not null && router is not null && device != router
                    select new ZigbeeLinkFact(device, router, (int)Math.Clamp(link.Number("lqi") ?? link.Number("linkquality") ?? 0, 0, 255), link.Number("relationship") == 1);
        return new([.. links.DistinctBy(l => (l.Device, l.Router))], [.. routers.Select(r => r.Address!).Distinct()], [.. routers.Where(r => r.IsSilent).Select(r => r.Address!).Distinct()]);
    }
}
