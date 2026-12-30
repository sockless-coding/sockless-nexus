using System.Net.WebSockets;
using System.Text.Json;

namespace Sockless.Nexus.Common.Collection;

/// <summary>A WebSocket with one JSON value in each message. What goes wrong is a <see cref="SourceException"/>.</summary>
public sealed class JsonSocket(ClientWebSocket socket) : IDisposable
{
    private const int MaxMessage = 32 * 1024 * 1024;

    public Task SendAsync(object message, TimeSpan patience, CancellationToken ct) =>
        InTimeAsync(async limit => { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, limit); return true; }, patience, ct);

    /// <param name="patience">The connection can't be used any more when it takes longer.</param>
    /// <exception cref="SocketClosedException">The other side ended it.</exception>
    /// <exception cref="SocketTimeoutException">It took too long.</exception>
    public Task<JsonElement> ReceiveAsync(TimeSpan patience, CancellationToken ct) => InTimeAsync(async limit =>
    {
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, limit);
            if (part.MessageType == WebSocketMessageType.Close)
                throw new SocketClosedException((int?)part.CloseStatus);
            message.Write(buffer, 0, part.Count);
            if (message.Length > MaxMessage)
                throw new SourceException("Its answer is too long.");
            if (part.EndOfMessage)
                return JsonSerializer.Deserialize<JsonElement>(message.ToArray());
        }
    }, patience, ct);

    private static async Task<T> InTimeAsync<T>(Func<CancellationToken, Task<T>> action, TimeSpan patience, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(patience);
        try
        {
            return await action(limit.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SocketTimeoutException(e);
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

    public void Dispose() => socket.Dispose();
}

public sealed class SocketTimeoutException(Exception inner) : SourceException("It did not answer in time.", inner);

public sealed class SocketClosedException(int? code) : SourceException("It closed the connection.")
{
    /// <summary>Its reason, as a number.</summary>
    public int? Code => code;
}
