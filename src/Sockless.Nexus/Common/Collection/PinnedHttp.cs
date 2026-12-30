using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sockless.Nexus.Common.Collection;

/// <summary>
/// HTTPS to a device. Its certificate has to be valid by itself or be the pinned one. Verification can't be switched off. It
/// follows no redirects and uses no proxy, because its requests carry a secret.
/// </summary>
public sealed class PinnedHttp : IDisposable
{
    private readonly HttpClient _client;
    private string? _refused;
    private readonly string? _pin;

    public PinnedHttp(string address, string? pin)
    {
        _pin = pin;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new()
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    var fingerprint = certificate?.GetCertHashString(HashAlgorithmName.SHA256);
                    if (pin is null ? errors == SslPolicyErrors.None : fingerprint is not null && fingerprint.Equals(pin, StringComparison.OrdinalIgnoreCase))
                        return true;
                    _refused = fingerprint;
                    return false;
                },
            },
        };
        _client = new(handler) { BaseAddress = new(address), Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 32 * 1024 * 1024 };
    }

    /// <summary>With TryAddWithoutValidation, because some devices use forms that .NET doesn't accept.</summary>
    public void AddHeader(string name, string value) => _client.DefaultRequestHeaders.TryAddWithoutValidation(name, value);

    /// <exception cref="SourceException">No usable answer. See <see cref="HttpStatusException"/> for a refusal.</exception>
    public async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync(request, ct);
    }

    public async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await _client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpStatusException(response.StatusCode, request.RequestUri!.ToString());
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            return body.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(body);
        }
        catch (HttpRequestException e)
        {
            if (Interlocked.Exchange(ref _refused, null) is { } fingerprint)
                throw new UntrustedSourceException(fingerprint, changed: _pin is not null);
            throw new SourceException($"It can't be reached: {e.InnerException?.Message ?? e.Message}", e);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SourceException("It did not answer in time.", e);
        }
        catch (JsonException e)
        {
            throw new SourceException("The answer is not JSON. Is this the right address?", e);
        }
    }

    /// <summary>A WebSocket over the same connection rules, so with the same check of the certificate.</summary>
    public async Task<ClientWebSocket> OpenSocketAsync(string path, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(new UriBuilder(new Uri(_client.BaseAddress!, path)) { Scheme = "wss" }.Uri, _client, ct);
            return socket;
        }
        catch (WebSocketException e)
        {
            socket.Dispose();
            if (Interlocked.Exchange(ref _refused, null) is { } fingerprint)
                throw new UntrustedSourceException(fingerprint, changed: _pin is not null);
            throw new SourceException("It doesn't open a WebSocket. A reverse proxy in front of it has to allow that.", e);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _client.Dispose();

    /// <summary>For the kinds that are reached with HTTPS: only the scheme, host and port count.</summary>
    public static string? ParseAddress(string text, int defaultPort)
    {
        text = text.Trim();
        if (!text.Contains("://"))
            text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host == "" || uri.UserInfo != "")
            return null;
        var hasPort = uri.OriginalString[8..].Split('/')[0] is var host && System.Text.RegularExpressions.Regex.IsMatch(host, @":\d+$") && (!host.StartsWith('[') || host.Contains("]:"));
        return $"https://{uri.Host}:{(hasPort ? uri.Port : defaultPort)}/";
    }
}

public sealed class HttpStatusException(HttpStatusCode status, string path) : SourceException(status switch
{
    HttpStatusCode.Unauthorized => "It refused the sign-in. Check the token or key.",
    HttpStatusCode.Forbidden => $"The account may not read {path}.",
    _ => $"It answered {(int)status} for {path}.",
})
{
    public HttpStatusCode Status => status;
}
