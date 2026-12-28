using System.Globalization;
using System.Net;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Port;

/// <summary>Container hosts and their containers, from the inventory of Sockless Port. It gives no devices.</summary>
public sealed class PortCollector : ICollector
{
    public SourceKind Kind => SourceKind.Port;
    public string Label => "Sockless Port";
    public string AddressHint => "port.example.com, or with a port, such as port.example.com:8443 for its own HTTPS.";
    public string[] Steps =>
    [
        "Port has to answer over HTTPS: through a reverse proxy, or with its own HTTPS turned on (Port__Https__Port). Without it, anyone on the network could read the token.",
        "In Port, an administrator opens Settings > Programs and makes a token. Port shows it once.",
        "The token only opens the list of containers and what the scans of their images found. It can't start, stop or change anything.",
    ];
    public SourceField[] Fields => [new("token", "Token", "Starts with spi_", Secret: true)];
    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 443);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", $"Bearer {connection["token"]}");
        JsonElement answer;
        try
        {
            answer = await http.GetAsync("api/inventory", ct);
        }
        catch (HttpStatusException e) when (e.Status is HttpStatusCode.NotFound or HttpStatusCode.Redirect)
        {
            throw new SourceException("This Port has no inventory for programs, or something in front of it asks for a sign-in. Update Port, and check the address.", e);
        }
        if (answer.Field("endpoints") is not { ValueKind: JsonValueKind.Array } endpoints)
            throw new SourceException("Its answer has no list of endpoints.");

        var snapshot = new Snapshot();
        foreach (var endpoint in endpoints.EnumerateArray())
        {
            var host = new ContainerHostFact(endpoint.Text("id") ?? throw new SourceException("Its answer has an endpoint without an id."))
            {
                Name = endpoint.Text("name") ?? "", Address = endpoint.Text("address"), Engine = endpoint.Text("engine"), Problem = endpoint.Text("problem"),
                Containers = [.. endpoint.Items("containers").Select(Container)],
            };
            snapshot.ContainerHosts.Add(host);
            if (host.Problem is not null)
                snapshot.Problems.Add($"{host.Name}: {host.Problem}");
        }
        await ReadScansAsync(http, snapshot, ct);
        return snapshot;
    }

    private static async Task ReadScansAsync(PinnedHttp http, Snapshot snapshot, CancellationToken ct)
    {
        JsonElement answer;
        try
        {
            answer = await http.GetAsync("api/inventory/images", ct);
        }
        catch (HttpStatusException e) when (e.Status is HttpStatusCode.NotFound or HttpStatusCode.Redirect)
        {
            snapshot.Notes.Add("This Port doesn't say yet what its scans of images found. Update Port to see that.");
            return;
        }
        catch (SourceException e) // the containers are still worth having
        {
            snapshot.Problems.Add($"The scans of images could not be read. {e.Message}");
            return;
        }
        if (answer.Field("scans") is not { ValueKind: JsonValueKind.Array } scans)
        {
            snapshot.Problems.Add("Its answer has no list of scans.");
            return;
        }
        snapshot.ImageScans.AddRange(scans.EnumerateArray().Where(s => s.Text("id") is not null).Select(Scan));
    }

    private static ImageScanFact Scan(JsonElement json) => new(json.Text("id")!)
    {
        Name = json.Text("name"), ScannedAt = DateTimeOffset.TryParse(json.Text("scannedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.ToUniversalTime() : null,
        System = json.Text("os"), IsEndOfLife = json.Flag("osEndOfLife"),
        Critical = Count(json, "critical"), High = Count(json, "high"), Medium = Count(json, "medium"), Low = Count(json, "low"), Unknown = Count(json, "unknown"),
        Findings = [.. json.Items("findings").Select(f => new ImageFindingFact(f.Text("id") ?? "", f.Text("package") ?? "", f.Text("installed"), f.Text("fixed"),
            Enum.TryParse<Severity>(f.Text("severity"), out var severity) && Enum.IsDefined(severity) ? severity : Severity.Unknown, f.Text("title")))],
    };

    private static int Count(JsonElement json, string name) => (int)(json.Number(name) ?? 0);

    private static ContainerFact Container(JsonElement json) => new(json.Text("name") ?? "")
    {
        Image = json.Text("image"), ImageId = json.Text("imageId"), State = json.Text("state"), IsUnhealthy = json.Flag("unhealthy"), Stack = json.Text("stack"), Service = json.Text("service"), NetworkMode = json.Text("networkMode"),
        Ports = [.. json.Items("ports").Select(p => new PublishedPortFact(Network.ParseAddress(p.Text("ip")), (int)(p.Number("public") ?? 0), (int)(p.Number("private") ?? 0), p.Text("type") ?? "tcp"))],
        Networks = [.. json.Items("networks").Select(n => new ContainerNetworkFact(n.Text("name") ?? "", Network.ParseAddress(n.Text("ip"))))],
    };
}
