using System.Globalization;
using System.Net;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.HomeAssistant;

/// <summary>
/// How a Home Assistant is doing itself: its version, updates that wait, the problems it found and its last backup. Of what it
/// controls, only the devices that use Thread, because nothing else knows them, and never what they measure or switch.
/// </summary>
public sealed class HomeAssistantCollector(TimeProvider? time = null) : ICollector
{
    private readonly ThreadReader _thread = new(time ?? TimeProvider.System);

    private const string Supervisor = "hassio", Store = "hacs", Backup = "backup";
    private const string SystemTitle = "Home Assistant Operating System";

    public SourceKind Kind => SourceKind.HomeAssistant;
    public string Label => "Home Assistant";
    public string AddressHint => "homeassistant.example.com. Port 443 is used when there is none, so add :8123 if yours answers there.";
    public string[] Steps =>
    [
        "In Home Assistant, open Settings > People > Users and add a user for Nexus. Leave Administrator off.",
        "Sign in as that user, open its profile, and under Security create a long-lived access token. It is shown once.",
        "Home Assistant has no tokens that can only read: whoever has this one can also switch what Home Assistant controls. Nexus only reads with it, until an Admin allows changes.",
        "It has to answer over HTTPS, because the token is sent along.",
    ];
    public SourceField[] Fields => [new("token", "Token", "Of the user made for Nexus, not of an administrator", Secret: true)];
    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 443);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", $"Bearer {connection["token"]}");
        var config = await http.GetAsync("api/config", ct);
        if (config.ValueKind != JsonValueKind.Object || config.Text("version") is not { } version)
            throw new SourceException("It doesn't answer like Home Assistant.");
        // While it starts, it doesn't know its updates and problems yet. What it said before is better.
        if (config.Text("state") is { } state && state != "RUNNING")
            throw new SourceException("Home Assistant is starting or stopping.");

        using var socket = await HomeAssistantSocket.OpenAsync(http, connection["token"], ct);
        if (await socket.EntitiesAsync(ct) is not { } registry || registry.Field("entities") is not { ValueKind: JsonValueKind.Array } entities)
            throw new SourceException("It doesn't list its entities, so Nexus can't find its updates.");

        var snapshot = new Snapshot();
        List<PartUpdateFact> updates = [];
        DateTimeOffset? backup = null;
        foreach (var entity in entities.EnumerateArray())
        {
            if (entity.Text("ei") is not { } id)
                continue;
            var platform = entity.Text("pl");
            if (platform is Supervisor or Store && id.StartsWith("update.", StringComparison.Ordinal))
            {
                if (await StateAsync(http, id, ct) is { } update)
                    updates.Add(Update(id, update));
            }
            else if (platform == Backup && entity.Text("tk") == "last_successful_automatic_backup" && await StateAsync(http, id, ct) is { } last
                && DateTimeOffset.TryParse(last.Text("state"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                backup = at.ToUniversalTime();
        }
        foreach (var unknown in updates.Where(u => u.IsWaiting is null))
            snapshot.Problems.Add($"It doesn't know whether there is an update for {unknown.Name}.");
        if (updates.Count == 0)
            snapshot.Notes.Add("It lists no updates of itself. Only Home Assistant OS does that, not Home Assistant in a container.");

        var system = updates.Find(u => u.Name == SystemTitle)?.Installed;
        snapshot.Devices.Add(new("server") // it says no id of its own to somebody who isn't an administrator
        {
            IsWhole = true, Name = config.Text("location_name"), Software = system is null ? $"Home Assistant {version}" : $"Home Assistant OS {system}",
            HomeAssistant = new(version, [.. updates.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)], await ReadIssuesAsync(socket, ct)) { LastBackupAt = backup },
        });
        await _thread.ReadAsync(http, socket, connection, entities, id => StateAsync(http, id, ct), snapshot, ct);
        return snapshot;
    }

    /// <summary>Null when it has none, such as one that was just removed.</summary>
    private static async Task<JsonElement?> StateAsync(PinnedHttp http, string entity, CancellationToken ct)
    {
        try
        {
            return await http.GetAsync($"api/states/{Uri.EscapeDataString(entity)}", ct);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static PartUpdateFact Update(string id, JsonElement entity)
    {
        var about = entity.Field("attributes") ?? default;
        return new(id, about.Text("title") ?? about.Text("friendly_name") ?? id, about.Text("installed_version"), about.Text("latest_version"),
            entity.Text("state") switch { "on" => true, "off" => false, _ => null }, about.Flag("auto_update"));
    }

    private static async Task<List<IssueFact>> ReadIssuesAsync(HomeAssistantSocket socket, CancellationToken ct)
    {
        // Without them the whole run fails, so that problems from before don't look solved.
        if (await socket.IssuesAsync(ct) is not { } answer || answer.Field("issues") is not { ValueKind: JsonValueKind.Array } list)
            throw new SourceException("It doesn't list the problems it found.");
        var issues = list.EnumerateArray().Where(i => !i.Flag("ignored")).ToList();
        if (issues.Count == 0)
            return [];
        var texts = (await socket.IssueTextsAsync([.. issues.Select(i => i.Text("domain")).OfType<string>().Distinct()], ct))?.Field("resources");
        return [.. issues.Select(i => new IssueFact($"{i.Text("domain")}/{i.Text("issue_id")}", Title(i, texts), i.Text("severity") switch
        {
            "critical" => new("Critical", Health.Failed),
            "error" => new("Error", Health.Failed),
            "warning" => new("Warning", Health.Warning),
            var other => new(other ?? "Unknown", Health.Unknown),
        })).DistinctBy(i => i.Key)];
    }

    /// <summary>Such as "Update for {name} failed", with the names filled in.</summary>
    private static string Title(JsonElement issue, JsonElement? texts)
    {
        var (domain, key) = (issue.Text("domain"), issue.Text("translation_key") ?? issue.Text("issue_id"));
        if (texts?.Text($"component.{domain}.issues.{key}.title") is not { } title)
            return $"{domain}: {key}";
        if (issue.Field("translation_placeholders") is { ValueKind: JsonValueKind.Object } values)
            foreach (var value in values.EnumerateObject().Where(v => v.Value.ValueKind == JsonValueKind.String))
                title = title.Replace($"{{{value.Name}}}", value.Value.GetString(), StringComparison.Ordinal);
        return title;
    }
}
