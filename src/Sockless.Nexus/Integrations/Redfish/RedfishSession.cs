using System.Net;
using System.Text;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Redfish;

/// <summary>Finding the servers behind a BMC, for reading them and for their power.</summary>
internal sealed class RedfishSession : IDisposable
{
    public const int MaxMembers = 200;
    private const string Root = "/redfish/v1/";

    public PinnedHttp Http { get; }

    public RedfishSession(SourceConnection connection)
    {
        Http = new(connection.Address, connection.Pin);
        Http.AddHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection["user"]}:{connection["password"]}")));
    }

    /// <summary>Usually one. An enclosure has more.</summary>
    public async Task<List<JsonElement>> ReadServersAsync(CancellationToken ct)
    {
        var systems = Link(await RequireAsync(Root, ct), "Systems") ?? throw new SourceException("It doesn't answer like Redfish.");
        var links = (await RequireAsync(systems, ct)).Items("Members").Select(Link).OfType<string>().ToList();
        if (links.Count == 0)
            throw new SourceException("It lists no server.");
        List<JsonElement> servers = [];
        foreach (var link in links.Take(MaxMembers))
            servers.Add(await RequireAsync(link, ct));
        return servers;
    }

    private async Task<JsonElement> RequireAsync(string path, CancellationToken ct)
    {
        try
        {
            return await Http.GetAsync(path, ct);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.Unauthorized)
        {
            throw new SourceException("It refused the user or password.", e);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.NotFound && path == Root)
        {
            throw new SourceException("It has no Redfish. Is this the address of the management page? Then turn Redfish on there, or update the software of the BMC.", e);
        }
    }

    /// <summary>An address can be given to another BMC, so it never says which server this is.</summary>
    public static (string? Key, Guid? Id, Serial? Serial) Identify(JsonElement system)
    {
        var serial = Serial.From(Clean(system.Text("Manufacturer")), Clean(system.Text("SerialNumber")));
        Guid? id = Guid.TryParse(system.Text("UUID"), out var uuid) && Identity.IsReal(uuid) ? uuid : null;
        return (id is not null ? $"system/{id}" : serial is not null ? $"serial/{serial.Number}" : null, id, serial);
    }

    /// <summary>Only a path below Redfish on this very BMC. Another address would get the password.</summary>
    public static string? Path(string? path) => path?.StartsWith(Root, StringComparison.Ordinal) == true ? path : null;
    public static string? Link(JsonElement json) => Path(json.Text("@odata.id"));
    public static string? Link(JsonElement json, string name) => json.Field(name) is { } link ? Link(link) : null;

    public static string? Clean(string? text) => string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim() switch { "" => null, { Length: > 200 } value => value[..200], var value => value };

    public void Dispose() => Http.Dispose();
}
