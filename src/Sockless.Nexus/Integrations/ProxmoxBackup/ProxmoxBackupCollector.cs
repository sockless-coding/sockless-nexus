using System.Net;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Proxmox;

namespace Sockless.Nexus.Integrations.ProxmoxBackup;

/// <summary>
/// Datastores, jobs and backups of Proxmox Backup Server. Fields were checked against its API description
/// (pbs.proxmox.com/docs/api-viewer) in December 2026.
/// </summary>
public sealed class ProxmoxBackupCollector : ICollector
{
    private const string Product = "Proxmox Backup Server";

    public SourceKind Kind => SourceKind.ProxmoxBackup;
    public string Label => Product;
    public string AddressHint => "pbs.example.com. Port 8007 is used when there is none.";
    public string[] Steps =>
    [
        "Create a user for Nexus, such as nexus@pbs (Configuration, Access Control, User Management).",
        "Create an API token for it.",
        "Under Permissions, give both the user and the token the role Audit on the path /, with propagate. A token never has more rights than its user.",
        "Nexus reads the list of backups, never what is in them.",
    ];
    public SourceField[] Fields => [new("token", "Token ID", "As it is shown there: nexus@pbs!inventory"), new("secret", "Token secret", Secret: true)];

    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 8007);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", $"PBSAPIToken={connection["token"]}:{connection["secret"]}"); // with a colon, unlike Proxmox VE
        async Task<JsonElement> Get(string path) => (await http.GetAsync("api2/json" + path, ct)).TryGetProperty("data", out var data) ? data : throw new SourceException($"The answer for {path} has no data.");

        var snapshot = new Snapshot();
        var version = await Get("/version");
        CheckRights(await Get("/access/permissions"), snapshot);

        var usage = (await Get("/status/datastore-usage")).Items().Where(u => u.Text("store") is not null).DistinctBy(u => u.Text("store")).ToDictionary(u => u.Text("store")!);
        List<BackupStoreFact> stores = [];
        List<BackupItemFact> items = [];
        foreach (var store in (await Get("/admin/datastore")).Items().OrderBy(s => s.Text("store"), StringComparer.Ordinal))
        {
            if (store.Text("store") is not { } name)
                continue;
            var fact = Store(name, store, usage.GetValueOrDefault(name));
            if (!fact.IsUnread)
                try
                {
                    items.AddRange(await ReadItemsAsync(name, Get));
                }
                catch (SourceException e) when (e is not UntrustedSourceException)
                {
                    snapshot.Problems.Add($"Datastore {name}: {e.Message}");
                    fact = fact with { IsUnread = true };
                }
            stores.Add(fact);
        }

        snapshot.Devices.Add(new("server") // one source is one server
        {
            IsWhole = true, Kind = DeviceKind.Server, Name = await ReadNameAsync(Get) ?? HostOf(connection.Address) ?? Product,
            Software = $"{Product} {string.Join('.', new[] { version.Text("version"), version.Text("release") }.OfType<string>())}".TrimEnd(),
            System = version.Text("version") is { } number ? new(SystemRelease.ProxmoxBackup, number.Split('.')[0]) : null,
            Updates = await ProxmoxUpdates.ReadAsync("localhost", "The token lacks Sys.Audit on / with propagate, so Nexus can't see which updates are waiting.", Get),
            Interfaces = await ReadInterfacesAsync(Get, snapshot),
            BackupServer = new(Product) { Stores = stores, Items = items, Jobs = await ReadJobsAsync(Get) },
        });
        return snapshot;
    }

    /// <summary>It leaves out what the token may not see, without saying so. Backups would look deleted after a change of rights.</summary>
    private static void CheckRights(JsonElement permissions, Snapshot snapshot)
    {
        bool Has(string privilege, string path) => ((string[])["/", path]).Any(p => permissions.Field(p)?.Number(privilege) == 1);
        if (!Has("Datastore.Audit", "/datastore"))
            snapshot.Problems.Add("The token lacks Datastore.Audit on / with propagate, so some datastores and backups may not be shown.");
        if (!Has("Remote.Audit", "/remote"))
            snapshot.Notes.Add("The token lacks Remote.Audit, so jobs that copy backups between servers may not be shown.");
    }

    private static BackupStoreFact Store(string name, JsonElement store, JsonElement usage)
    {
        var maintenance = store.Text("maintenance") is { } text ? text.Split(',')[0].Split('=')[^1] : null; // "offline", or "type=offline,message=..."
        var isAway = store.Text("mount-status") == "notmounted";
        // Somebody turned those off on purpose. That is no problem, so it gives no alert.
        var state = maintenance is not null ? new StateFact($"Maintenance: {maintenance}", Health.Unknown)
            : isAway ? new("Not mounted", Health.Unknown)
            : usage.Text("error") is { } error ? new(error, Health.Failed)
            : usage.ValueKind == JsonValueKind.Object ? new("Available", Health.Good) : null;
        // For one in S3, the numbers are those of the cache on this server.
        var isRemote = store.Text("backend-type") == "s3";
        return new(name, new(name, store.Text("comment") ?? (isRemote ? "In S3" : null), state)
        {
            IsVolume = true, SizeBytes = isRemote ? null : Positive(usage.Number("total")), FreeBytes = isRemote ? null : usage.Number("avail") is >= 0 and var free ? free : null,
        })
        { IsUnread = isAway || (maintenance is not null and not "read-only") };
    }

    private static async Task<List<BackupItemFact>> ReadItemsAsync(string store, Func<string, Task<JsonElement>> get)
    {
        var path = $"/admin/datastore/{Uri.EscapeDataString(store)}";
        List<BackupItemFact> items = [];
        // The list has the root as well, with an empty name.
        foreach (var space in (await get(path + "/namespace")).Items().Select(n => n.Text("ns") ?? "").Append("").Distinct().Order(StringComparer.Ordinal))
        {
            var snapshots = (await get(path + "/snapshots" + (space == "" ? "" : "?ns=" + Uri.EscapeDataString(space)))).Items();
            foreach (var group in snapshots.Where(s => s.Text("backup-id") is not null).GroupBy(s => (Type: s.Text("backup-type") ?? "", Id: s.Text("backup-id")!)).OrderBy(g => g.Key.Type, StringComparer.Ordinal).ThenBy(g => Labels.SortKey(g.Key.Id), StringComparer.Ordinal))
                items.Add(Item(store, space, group.Key.Type, group.Key.Id, [.. group.OrderByDescending(s => s.Number("backup-time"))]));
        }
        return items;
    }

    private static BackupItemFact Item(string store, string space, string type, string id, List<JsonElement> snapshots)
    {
        // One that is being made now, or that was cut off, has no size yet.
        var complete = snapshots.Where(s => s.Number("size") is not null).ToList();
        var checks = complete.Select(s => s.Field("verification")?.Text("state")).ToList();
        var damaged = checks.Count(c => c == "failed");
        var place = space == "" ? store : $"{store}/{space}";
        return new($"{place}/{type}/{id}", complete.Select(s => s.Text("comment")).FirstOrDefault(c => c is not null)?.Split('\n')[0] is { } note ? $"{id} ({Short(note)})" : id,
            type switch { "vm" => "Virtual machine", "ct" => "Container", "host" => "Files of a host", _ => type })
        {
            StoreKey = store, Place = place, Count = complete.Count, LastAt = Time(complete.FirstOrDefault().Number("backup-time")),
            Guest = type switch { "vm" => $"qemu/{id}", "ct" => $"lxc/{id}", _ => null },
            State = checks is ["failed", ..] ? new("The newest one is damaged", Health.Failed)
                : damaged > 0 ? new($"{damaged} older {(damaged == 1 ? "one is" : "ones are")} damaged", Health.Warning)
                : checks is ["ok", ..] ? new("Verified", Health.Good) : null,
        };
    }

    private static async Task<List<BackupJobFact>> ReadJobsAsync(Func<string, Task<JsonElement>> get)
    {
        List<BackupJobFact> jobs = [];
        foreach (var (kind, what) in ((string, string)[])[("sync", "Copy"), ("verify", "Verify"), ("prune", "Remove old ones"), ("gc", "Free up space")])
            foreach (var job in (await ReadAsync(kind)).Items())
            {
                if ((job.Text("id") ?? job.Text("store")) is not { } id || (kind == "gc" && job.Text("schedule") is null && job.Text("last-run-state") is null))
                    continue; // every datastore is in the list for gc, also when nobody planned it
                jobs.Add(new($"{kind}/{id}", job.Text("comment") is { } comment ? Short(comment) : id, what, Result(job.Text("last-run-state")))
                {
                    Store = job.Text("store"), IsDisabled = job.Flag("disable"), LastRunAt = Time(job.Number("last-run-endtime")), NextRunAt = Time(job.Number("next-run")),
                    IsRunning = job.Text("last-run-upid") is not null && job.Text("last-run-state") is null,
                });
            }
        return jobs;

        async Task<JsonElement> ReadAsync(string kind)
        {
            try
            {
                return await get(kind == "sync" ? "/admin/sync?sync-direction=all" : "/admin/" + kind);
            }
            catch (HttpStatusException e) when (kind == "sync" && e.Status == HttpStatusCode.BadRequest)
            {
                return await get("/admin/sync"); // older versions only know one direction
            }
            catch (HttpStatusException e) when (kind == "gc" && e.Status == HttpStatusCode.NotFound)
            {
                return default; // and have no such list
            }
        }
    }

    /// <summary>"OK", "WARNINGS: 2", "unknown", or else what went wrong.</summary>
    private static StateFact? Result(string? state) => state switch
    {
        null => null,
        "OK" => new("OK", Health.Good),
        "unknown" => new("Not known", Health.Unknown),
        _ when state.StartsWith("WARNINGS", StringComparison.Ordinal) => new(Short(state), Health.Warning),
        _ => new(Short(state), Health.Failed),
    };

    /// <summary>Nothing tells its name, except the tasks that ran on it.</summary>
    private static async Task<string?> ReadNameAsync(Func<string, Task<JsonElement>> get)
    {
        try
        {
            return (await get("/nodes/localhost/tasks?limit=1")).Items().Select(t => t.Text("node")).FirstOrDefault(n => n is not null and not "localhost");
        }
        catch (HttpStatusException)
        {
            return null;
        }
    }

    private static async Task<List<InterfaceFact>> ReadInterfacesAsync(Func<string, Task<JsonElement>> get, Snapshot snapshot)
    {
        try
        {
            return [.. from item in (await get("/nodes/localhost/network")).Items()
                       let addresses = (string[])["cidr", "cidr6"] is var fields ? fields.Select(f => Network.ParseAddress(item.Text(f)?.Split('/')[0])).OfType<IPAddress>().Where(ip => !IPAddress.IsLoopback(ip)).Select(ip => new AddressFact(ip, Assignment.Static)).ToList() : []
                       where item.Text("name") is not null && item.Text("type") != "loopback" && (addresses.Count > 0 || item.Text("type") == "eth")
                       select new InterfaceFact(item.Text("name")) { Kind = item.Text("type") == "eth" ? InterfaceKind.Physical : InterfaceKind.Virtual, Addresses = addresses }];
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.Forbidden)
        {
            snapshot.Notes.Add("The token lacks Sys.Audit, so the addresses of the server can't be read.");
            return [];
        }
    }

    private static string? HostOf(string address) => new Uri(address) is { HostNameType: UriHostNameType.Dns } uri ? uri.Host : null;
    private static long? Positive(long? number) => number > 0 ? number : null;
    private static DateTimeOffset? Time(long? seconds) => seconds is > 0 and < 100_000_000_000 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value) : null;
    private static string Short(string text) => text.Length > 200 ? text[..199] + "…" : text;
}
