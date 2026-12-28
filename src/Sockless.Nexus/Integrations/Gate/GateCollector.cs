using System.Net;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Gate;

/// <summary>The sites that Sockless Gate publishes and where each one leads, from its list for programs. It gives no devices.</summary>
public sealed class GateCollector : ICollector
{
    private const string Hosts = "api/v1/hosts";

    public SourceKind Kind => SourceKind.Gate;
    public string Label => "Sockless Gate";
    public string AddressHint => "gate.example.com. The address of its admin page. Without a port, 8444 is used.";
    public string[] Steps =>
    [
        "In Gate, an Admin opens Users > Programs and adds a program with the name Nexus. Gate shows the token once.",
        "The token only opens the list of hosts. It can't change anything.",
        "Gate's admin page only answers in the local network, so Nexus has to be there too.",
    ];
    public SourceField[] Fields => [new("token", "Token", "Starts with sgt_", Secret: true)];
    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 8444);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", $"Bearer {connection["token"]}");
        JsonElement answer;
        try
        {
            answer = await http.GetAsync(Hosts, ct);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.ServiceUnavailable)
        {
            throw new SourceException("Gate is still starting, or nothing was set up in it yet.", e);
        }
        catch (HttpStatusException e) when (e.Status is HttpStatusCode.NotFound or HttpStatusCode.Redirect)
        {
            throw new SourceException("This Gate has no list of hosts for programs. Update Gate, and check the address.", e);
        }
        if (answer.Field("hosts") is not { ValueKind: JsonValueKind.Array } hosts)
            throw new SourceException("Its answer has no list of hosts.");

        var snapshot = new Snapshot();
        foreach (var host in hosts.EnumerateArray())
            snapshot.Sites.Add(new(host.Text("id") ?? throw new SourceException("Its answer has a host without an id."))
            {
                Name = host.Text("name") ?? "", Hostnames = [.. host.Items("hostnames").Where(h => h.ValueKind == JsonValueKind.String).Select(h => h.GetString()!)],
                IsEnabled = host.Flag("enabled"), InMaintenance = host.Flag("maintenance"), Backend = host.Text("backend"), RedirectsTo = host.Text("redirectsTo"),
                Access = Access(host.Field("access")) ?? new("", SiteAccess.Unknown, null), SignIn = host.Text("signIn"), Firewall = host.Text("firewall"),
                Paths = [.. host.Items("routes").Select(r => new SitePathFact(r.Text("path") ?? "/", r.Text("backend") ?? "", Access(r.Field("access")), r.Flag("skipsSignIn")))],
            });
        return snapshot;
    }

    private static AccessFact? Access(JsonElement? access) => access is not { } json ? null
        : new(json.Text("name") ?? "", Enum.TryParse<SiteAccess>(json.Text("kind"), out var kind) && Enum.IsDefined(kind) ? kind : SiteAccess.Unknown, json.Text("summary"));
}
