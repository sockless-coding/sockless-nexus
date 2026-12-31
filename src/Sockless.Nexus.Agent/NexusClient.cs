using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text.Json.Serialization.Metadata;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>The message is for people.</summary>
internal sealed class AgentException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The connection to Nexus. Its certificate has to be valid, or be the pinned one. There is no way around that.</summary>
internal sealed class NexusClient : IDisposable
{
    private readonly HttpClient _http;
    private string? _refused;

    public NexusClient(string server, string? pin)
    {
        _http = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15),
            SslOptions = new()
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    var fingerprint = certificate?.GetCertHashString(HashAlgorithmName.SHA256);
                    if (pin is null ? errors == SslPolicyErrors.None : fingerprint is not null && fingerprint.Equals(pin.Replace(":", ""), StringComparison.OrdinalIgnoreCase))
                        return true;
                    _refused = fingerprint;
                    return false;
                },
            },
        }) { BaseAddress = new(server), Timeout = TimeSpan.FromMinutes(1) };
    }

    public Task<EnrolResponse> EnrolAsync(EnrolRequest request, CancellationToken ct) =>
        SendAsync(AgentProtocol.EnrolPath, request, null, ProtocolJson.Default.EnrolRequest, ProtocolJson.Default.EnrolResponse, ct);

    public Task<ReportResponse> ReportAsync(AgentReport report, string credential, CancellationToken ct) =>
        SendAsync(AgentProtocol.ReportPath, report, credential, ProtocolJson.Default.AgentReport, ProtocolJson.Default.ReportResponse, ct);

    public Task<UpdateResponse> AskForUpdateAsync(UpdateRequest request, string credential, CancellationToken ct) =>
        SendAsync(AgentProtocol.UpdatePath, request, credential, ProtocolJson.Default.UpdateRequest, ProtocolJson.Default.UpdateResponse, ct);

    public Task<WorkResponse> AskForWorkAsync(WorkRequest request, string credential, CancellationToken ct) =>
        SendAsync(AgentProtocol.WorkPath, request, credential, ProtocolJson.Default.WorkRequest, ProtocolJson.Default.WorkResponse, ct);

    /// <summary>What the package manager says. Nobody waits for it, so this doesn't try for long.</summary>
    /// <returns>Whether there is any use in sending more. An older Nexus doesn't know this, and one that restarts will be back.</returns>
    /// <exception cref="AgentException">Nexus can't be reached at the moment.</exception>
    public async Task<bool> TellProgressAsync(WorkProgress progress, string credential)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.ProgressPath) { Content = JsonContent.Create(progress, ProtocolJson.Default.WorkProgress) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        try
        {
            using var response = await _http.SendAsync(request, limit.Token);
            return (int)response.StatusCode < 500 ? response.IsSuccessStatusCode : throw new AgentException($"Nexus answered {(int)response.StatusCode}.");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            throw new AgentException("Nexus can't be reached.", e);
        }
    }

    /// <summary>A file of the release, which Nexus gets from GitHub for an agent that can't.</summary>
    public async Task<Stream> OpenReleaseFileAsync(string file, string credential, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{AgentProtocol.UpdatePath}/{file}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadAsStreamAsync(ct);
        response.Dispose();
        throw new AgentException($"Nexus answered {(int)response.StatusCode} for {file}.");
    }

    private async Task<TOut> SendAsync<TIn, TOut>(string path, TIn body, string? credential, JsonTypeInfo<TIn> input, JsonTypeInfo<TOut> output, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, input) };
        if (credential is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new AgentException(credential is null ? "Nexus doesn't accept this token. It works once, and for an hour. Get a new one." : "Nexus doesn't know this agent any more. Install it again with a new token.");
            if (!response.IsSuccessStatusCode)
                throw new AgentException($"Nexus answered {(int)response.StatusCode}.");
            return await response.Content.ReadFromJsonAsync(output, ct) ?? throw new AgentException("Nexus gave an empty answer.");
        }
        catch (HttpRequestException e)
        {
            throw new AgentException(Interlocked.Exchange(ref _refused, null) is { } fingerprint
                ? $"The certificate of Nexus is not trusted here. Its fingerprint is {fingerprint}. If that is the right one, install again with --pin {fingerprint}"
                : $"Nexus can't be reached: {Reason(e)}", e);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new AgentException("Nexus did not answer in time.", e);
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new AgentException("The answer is not from Nexus. Is this the right address?", e);
        }
    }

    /// <summary>All of it: with TLS, only the innermost one says what is wrong.</summary>
    internal static string Reason(Exception e)
    {
        List<string> said = [];
        for (var inner = e.InnerException ?? e; inner is not null; inner = inner.InnerException)
            said.Add(inner.Message);
        return string.Join(" ", said.Distinct());
    }

    public void Dispose() => _http.Dispose();
}
