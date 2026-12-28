using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Agents;

/// <summary>What agents send is input from a stranger: any program with the credential can send anything.</summary>
internal static class AgentRequest
{
    private const int MaxText = 200;

    /// <summary>The hash of the credential that came with a request, or null. Look at it before reading the body.</summary>
    public static string? CredentialHash(HttpContext context) =>
        context.Request.Headers.Authorization.ToString() is ['B', 'e', 'a', 'r', 'e', 'r', ' ', .. { Length: > 0 and <= 200 } credential] ? AgentSecret.Hash(credential) : null;

    /// <summary>Null when it isn't what it should be.</summary>
    public static async Task<T?> ReadAsync<T>(HttpContext context, JsonTypeInfo<T> type, CancellationToken ct) where T : class
    {
        if (!context.Request.HasJsonContentType())
            return null;
        try
        {
            return await context.Request.ReadFromJsonAsync(type, ct);
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            return null;
        }
    }

    /// <summary>One line of a sensible length, or null. PostgreSQL also refuses some characters in JSON.</summary>
    public static string? Clean(string? text)
    {
        var clean = string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim();
        return clean.Length switch { 0 => null, > MaxText => clean[..MaxText].Trim(), _ => clean };
    }
}
