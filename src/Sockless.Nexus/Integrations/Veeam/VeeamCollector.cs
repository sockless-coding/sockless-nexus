using System.Globalization;
using System.Net;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Veeam;

/// <summary>
/// Repositories, jobs and backups of Veeam Backup &amp; Replication 12 and newer. Fields were checked against the specification of its
/// REST API, revisions 1.1-rev0 to 1.3-rev3 (helpcenter.veeam.com/references/vbr), in December 2026.
/// </summary>
public sealed class VeeamCollector : ICollector
{
    private const string Product = "Veeam Backup & Replication";
    private const int PageSize = 200, AtOnce = 4;
    private const long Gigabyte = 1L << 30;

    /// <summary>
    /// A server knows its own revision and the ones before it. The oldest of 13 comes first, because that is enough here, then those
    /// of 12.3 and 12.0.
    /// </summary>
    private static readonly string[] Revisions = ["1.3-rev0", "1.2-rev0", "1.1-rev0"];

    public SourceKind Kind => SourceKind.Veeam;
    public string Label => Product;
    public string AddressHint => "veeam.example.com, the backup server itself and not Enterprise Manager. Port 9419 is used when there is none.";
    public string[] Steps =>
    [
        "Version 12 or newer is needed. Its REST API comes with Enterprise Plus, the Universal License and rental. The Community Edition only has a part of it. For Standard and Enterprise, let an agent on the backup server read it: see the README.",
        "Create a user for Nexus on the backup server, and give it the role Veeam Backup Viewer (Users and Roles). Not more: Nexus only reads.",
        "When multi-factor authentication is on, make it a service account, because Nexus can't enter a code.",
        "Port 9419 of the backup server has to be reachable from Nexus.",
    ];
    public SourceField[] Fields => [new("user", "User", @"For example SERVER\nexus"), new("password", "Password", Secret: true)];

    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 9419);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        await SignInAsync(http, connection, ct);
        try
        {
            return await ReadAsync(http, connection.Address, ct);
        }
        finally
        {
            await SignOutAsync(http);
        }
    }

    private static async Task SignInAsync(PinnedHttp http, SourceConnection connection, CancellationToken ct)
    {
        foreach (var revision in Revisions)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/oauth2/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "password", ["username"] = connection["user"], ["password"] = connection["password"] }),
            };
            request.Headers.Add("x-api-version", revision);
            try
            {
                var token = (await http.SendAsync(request, ct)).Text("access_token") ?? throw new SourceException("It gave no token. Is this a Veeam backup server?");
                http.AddHeader("x-api-version", revision);
                http.AddHeader("Authorization", "Bearer " + token);
                return;
            }
            catch (HttpStatusException e) when (e.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new SourceException("It refused the user or password. A user with multi-factor authentication can't be used.", e);
            }
            catch (HttpStatusException e) when (e.Status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.NotAcceptable && revision != Revisions[^1])
            {
                // It may be too old for this revision.
            }
        }
    }

    /// <summary>The token would end by itself after 15 minutes.</summary>
    private static async Task SignOutAsync(PinnedHttp http)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Post, "api/oauth2/logout");
            await http.SendForBytesAsync(request, limit.Token);
        }
        catch (Exception e) when (e is SourceException or OperationCanceledException)
        {
            // What was read is still good.
        }
    }

    /// <summary>All of it or nothing: when one list can't be read, the run fails and what was known stays.</summary>
    private static async Task<Snapshot> ReadAsync(PinnedHttp http, string address, CancellationToken ct)
    {
        var (name, version) = await ReadServerAsync(http, ct);
        var jobs = await ListAsync(http, "api/v1/jobs/states", ct);
        var repositories = await ListAsync(http, "api/v1/backupInfrastructure/repositories/states", ct);
        var objects = (await ListAsync(http, "api/v1/backupObjects", ct)).Where(o => o.Text("id") is not null && o.Number("restorePointsCount") != 0).DistinctBy(o => o.Text("id")).ToList();
        var items = new BackupItemFact[objects.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, objects.Count), new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct }, async (at, stop) => items[at] = await ReadItemAsync(http, objects[at], stop));

        var snapshot = new Snapshot();
        snapshot.Devices.Add(new("server") // one source is one server
        {
            IsWhole = true, Kind = DeviceKind.Server, Name = name ?? (new Uri(address) is { HostNameType: UriHostNameType.Dns } uri ? uri.Host : Product), Software = $"{Product} {version}".TrimEnd(),
            BackupServer = new(Product)
            {
                Stores = [.. repositories.Where(r => r.Text("id") is not null).Select(Store)], Jobs = [.. jobs.Where(j => j.Text("id") is not null).Select(Job)],
                Items = [.. items.OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal)],
            },
        });
        return snapshot;
    }

    /// <summary>Only an administrator may read this, and that is more than Nexus should be.</summary>
    private static async Task<(string? Name, string? Version)> ReadServerAsync(PinnedHttp http, CancellationToken ct)
    {
        try
        {
            var server = await http.GetAsync("api/v1/serverInfo", ct);
            return (server.Text("name"), server.Text("buildVersion"));
        }
        catch (HttpStatusException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            return (null, null);
        }
    }

    private static async Task<List<JsonElement>> ListAsync(PinnedHttp http, string path, CancellationToken ct)
    {
        List<JsonElement> all = [];
        while (true)
        {
            var answer = await http.GetAsync($"{path}?skip={all.Count}&limit={PageSize}", ct);
            if (answer.Field("data") is not { ValueKind: JsonValueKind.Array } data)
                throw new SourceException($"The answer for {path} has no data.");
            all.AddRange(data.EnumerateArray());
            if (data.GetArrayLength() == 0 || all.Count >= (answer.Field("pagination")?.Number("total") ?? 0))
                return all;
        }
    }

    private static async Task<BackupItemFact> ReadItemAsync(PinnedHttp http, JsonElement item, CancellationToken ct)
    {
        var id = item.Text("id")!;
        var points = (await ListAsync(http, $"api/v1/backupObjects/{Uri.EscapeDataString(id)}/restorePoints", ct)).DistinctBy(p => p.Text("id")).Where(p => !p.Flag("isIncomplete")).Select(p => (Point: p, At: Time(p.Text("creationTime"))))
            .Where(p => p.At is not null).OrderByDescending(p => p.At).ToList();
        var newest = points.FirstOrDefault();
        return new(id, item.Text("name") ?? "Without a name", item.Text("platformName") ?? "")
        {
            Count = points.Count, LastAt = newest.At,
            State = newest.Point.Flag("isCorrupted") ? new("The newest one is damaged", Health.Failed) : newest.Point.Text("malwareStatus") switch
            {
                "Infected" => new("Malware was found in the newest one", Health.Failed),
                "Suspicious" => new("The newest one looks suspicious", Health.Warning),
                _ => null,
            },
        };
    }

    private static BackupStoreFact Store(JsonElement store)
    {
        var size = Bytes(store.Text("capacityGB")) is > 0 and var capacity ? capacity : (long?)null; // storage in a cloud has none
        return new(store.Text("id")!, new(store.Text("name") ?? "Without a name", store.Text("description"), store.Field("isOnline") is null ? null : store.Flag("isOnline") ? new("Online", Health.Good) : new("Offline", Health.Failed))
        {
            IsVolume = true, SizeBytes = size, FreeBytes = size is null ? null : Bytes(store.Text("freeGB")),
        });
    }

    private static BackupJobFact Job(JsonElement job)
    {
        var status = job.Text("status")?.ToLowerInvariant(); // written with a capital since 13
        return new(job.Text("id")!, job.Text("name") ?? "Without a name", Words(job.Text("type") ?? ""), job.Text("lastResult") switch
        {
            "Success" => new("Success", Health.Good),
            "Warning" => new("Warning", Health.Warning),
            "Failed" => new("Failed", Health.Failed),
            _ => null,
        })
        {
            Store = job.Text("repositoryName"), IsRunning = status is "running" or "starting" or "stopping", IsDisabled = status == "disabled",
            LastRunAt = Time(job.Text("lastRun")), NextRunAt = Time(job.Text("nextRun")),
        };
    }

    /// <summary>The usual ones. The others keep the name that Veeam gives them.</summary>
    private static string Words(string type) => type switch
    {
        "VSphereBackup" => "VMware backup",
        "HyperVBackup" => "Hyper-V backup",
        "VSphereReplica" => "VMware replica",
        "ProxmoxBackupJob" => "Proxmox backup",
        "NutanixAHVBackupJob" => "Nutanix backup",
        "BackupCopy" or "LegacyBackupCopy" => "Copy of backups",
        "FileBackup" => "Files",
        "WindowsAgentBackup" => "Windows agent",
        "LinuxAgentBackup" => "Linux agent",
        _ => type,
    };

    private static long? Bytes(string? gigabytes) => double.TryParse(gigabytes, CultureInfo.InvariantCulture, out var number) && number is >= 0 and < 1e9 ? (long)(number * Gigabyte) : null;

    private static DateTimeOffset? Time(string? text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at.Year > 2000 ? at.ToUniversalTime() : null;
}
