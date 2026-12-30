using System.Net.WebSockets;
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
    private const int MaxMessage = 32 * 1024 * 1024;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly ClientWebSocket _socket;
    private int _id;

    private HomeAssistantSocket(ClientWebSocket socket) => _socket = socket;

    public static async Task<HomeAssistantSocket> OpenAsync(PinnedHttp http, string token, CancellationToken ct)
    {
        var socket = new HomeAssistantSocket(await http.OpenSocketAsync("api/websocket", ct));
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

    private Task SendAsync(object message, CancellationToken ct) =>
        InTimeAsync(async limit => { await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, limit); return true; }, ct);

    private Task<JsonElement> ReceiveAsync(CancellationToken ct) => InTimeAsync(async limit =>
    {
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var part = await _socket.ReceiveAsync(buffer, limit);
            if (part.MessageType == WebSocketMessageType.Close)
                throw new SourceException("It closed the connection.");
            message.Write(buffer, 0, part.Count);
            if (message.Length > MaxMessage)
                throw new SourceException("Its answer is too long.");
            if (part.EndOfMessage)
                return JsonSerializer.Deserialize<JsonElement>(message.ToArray());
        }
    }, ct);

    private static async Task<T> InTimeAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            return await action(limit.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SourceException("It did not answer in time.", e);
        }
        catch (WebSocketException e)
        {
            throw new SourceException("The connection broke off.", e);
        }
        catch (JsonException e)
        {
            throw new SourceException("The answer is not JSON. Is this the right address?", e);
        }
    }

    public void Dispose() => _socket.Dispose();
}
