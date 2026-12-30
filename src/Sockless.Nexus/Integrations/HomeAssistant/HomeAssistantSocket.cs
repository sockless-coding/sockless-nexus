using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;

namespace Sockless.Nexus.Integrations.HomeAssistant;

/// <summary>
/// The WebSocket API of Home Assistant, for what its REST API doesn't have. The token could do more than read, so the commands that
/// Nexus can send are the ones here.
/// </summary>
internal sealed class HomeAssistantSocket : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly JsonSocket _socket;
    private int _id;

    private HomeAssistantSocket(JsonSocket socket) => _socket = socket;

    public static async Task<HomeAssistantSocket> OpenAsync(PinnedHttp http, string token, CancellationToken ct)
    {
        var socket = new HomeAssistantSocket(new(await http.OpenSocketAsync("api/websocket", ct)));
        try
        {
            if ((await socket.ReceiveAsync(ct)).Text("type") != "auth_required")
                throw new SourceException("It doesn't answer like Home Assistant.");
            await socket.SendAsync(new { type = "auth", access_token = token }, ct);
            if ((await socket.ReceiveAsync(ct)).Text("type") != "auth_ok")
                throw new SourceException("It refused the sign-in. Check the token.");
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public Task<JsonElement?> EntitiesAsync(CancellationToken ct) => AskAsync(id => new { id, type = "config/entity_registry/list_for_display" }, ct);

    public Task<JsonElement?> IssuesAsync(CancellationToken ct) => AskAsync(id => new { id, type = "repairs/list_issues" }, ct);

    /// <summary>The texts that belong to issues, in English.</summary>
    public Task<JsonElement?> IssueTextsAsync(string[] integrations, CancellationToken ct) =>
        AskAsync(id => new { id, type = "frontend/get_translations", language = "en", category = "issues", integration = integrations }, ct);

    public Task<JsonElement?> DevicesAsync(CancellationToken ct) => AskAsync(id => new { id, type = "config/device_registry/list" }, ct);

    /// <summary>How a Matter device is connected. Home Assistant sends the device a question for it, so not for every collection.</summary>
    public Task<JsonElement?> MatterDeviceAsync(string device, CancellationToken ct) => AskAsync(id => new { id, type = "matter/node_diagnostics", device_id = device }, ct);

    /// <summary>Null when it refuses, such as for a command that this version doesn't have.</summary>
    private async Task<JsonElement?> AskAsync(Func<int, object> command, CancellationToken ct)
    {
        var id = ++_id;
        await SendAsync(command(id), ct);
        while (true)
        {
            var answer = await ReceiveAsync(ct);
            if (answer.Text("type") == "result" && answer.Field("id") is { ValueKind: JsonValueKind.Number } number && number.GetInt32() == id)
                return answer.Flag("success") ? answer.Field("result") : null;
        }
    }

    private Task SendAsync(object message, CancellationToken ct) => _socket.SendAsync(message, Patience, ct);
    private Task<JsonElement> ReceiveAsync(CancellationToken ct) => _socket.ReceiveAsync(Patience, ct);

    public void Dispose() => _socket.Dispose();
}
