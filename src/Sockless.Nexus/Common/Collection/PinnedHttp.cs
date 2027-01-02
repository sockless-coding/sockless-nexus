using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sockless.Nexus.Common.Collection;

/// <summary>
/// HTTPS to a device. Its certificate has to be valid by itself or be the pinned one. Verification can't be switched off. It
/// follows no redirects and uses no proxy, because its requests carry a secret. Some devices have no HTTPS: their collector has to
/// see to it that no secret is sent to an address for which <see cref="IsEncrypted"/> is false, unless an Admin allowed that.
/// </summary>
public sealed class PinnedHttp : IDisposable
{
    private readonly HttpClient _client;
    private string? _refused;
    private readonly string? _pin;

    /// <param name="digest">For a device that asks for a digest of the password. It is never sent in another way.</param>
    public PinnedHttp(string address, string? pin, NetworkCredential? digest = null, TimeSpan? timeout = null)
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
        if (digest is not null)
            handler.Credentials = new CredentialCache { { new Uri(address), "Digest", digest } };
        _client = new(handler) { BaseAddress = new(address), Timeout = timeout ?? TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 32 * 1024 * 1024 };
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
            var body = await SendForBytesAsync(request, ct);
            return body.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(body);
        }
        catch (JsonException e)
        {
            throw new SourceException("The answer is not JSON. Is this the right address?", e);
        }
    }

    /// <summary>For an answer that is not JSON.</summary>
    public async Task<byte[]> SendForBytesAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await _client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new HttpStatusException(response.StatusCode, request.RequestUri!.ToString());
            return await response.Content.ReadAsByteArrayAsync(ct);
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
    }

    /// <summary>A WebSocket over the same connection rules, so with the same check of the certificate.</summary>
    public async Task<ClientWebSocket> OpenSocketAsync(string path, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(new UriBuilder(new Uri(_client.BaseAddress!, path)) { Scheme = IsEncrypted(_client.BaseAddress!.ToString()) ? "wss" : "ws" }.Uri, _client, ct);
            return socket;
        }
        catch (WebSocketException e)
        {
            socket.Dispose();
            if (Interlocked.Exchange(ref _refused, null) is { } fingerprint)
                throw new UntrustedSourceException(fingerprint, changed: _pin is not null);
            if (e.InnerException is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError } cause)
                throw new SourceException($"It can't be reached: {cause.InnerException?.Message ?? cause.Message}", e);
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
        return $"https://{uri.Host}:{(HasPort(uri) ? uri.Port : defaultPort)}/";
    }

    /// <summary>For the kinds that often have no HTTPS. Without a scheme it is HTTP. A path counts too, for one behind a reverse proxy.</summary>
    public static string? ParseAnyAddress(string text, int defaultPort, int defaultEncryptedPort = 443)
    {
        text = text.Trim();
        if (!text.Contains("://"))
            text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host == "" || uri.UserInfo != "")
            return null;
        return $"{uri.Scheme}://{uri.Host}:{(HasPort(uri) ? uri.Port : uri.Scheme == "https" ? defaultEncryptedPort : defaultPort)}{uri.AbsolutePath.TrimEnd('/')}/";
    }

    public static bool IsEncrypted(string address) => address.StartsWith("https://", StringComparison.Ordinal);

    private static bool HasPort(Uri uri) => uri.OriginalString[(uri.Scheme.Length + 3)..].Split('/', '?', '#')[0] is var host && System.Text.RegularExpressions.Regex.IsMatch(host, @":\d+$") && (!host.StartsWith('[') || host.Contains("]:"));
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
