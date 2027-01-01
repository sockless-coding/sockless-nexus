namespace Sockless.Nexus.Fakes;

/// <param name="Size">Null while it is being made.</param>
public sealed record FakeBackup(string Type, string Id, DateTimeOffset At, long? Size = 1_000_000, string? Verified = null, string? Comment = null, string Space = "");

/// <summary>Answers like Proxmox Backup Server, as far as Nexus asks. Written from its API description, not recorded from a real one.</summary>
public sealed class FakeProxmoxBackup : FakeHttps
{
    public const string Token = "nexus@pbs!inventory", Secret = "00000000-0000-4000-8000-000000000003";

    public Dictionary<string, List<FakeBackup>> Stores { get; } = new() { ["main"] = [] };
    public HashSet<string> Privileges { get; } = ["Sys.Audit", "Datastore.Audit", "Remote.Audit"];
    public List<(string Name, string? Old, string New)> Updates { get; } = [];
    public string? Maintenance { get; set; }
    public string MountStatus { get; set; } = "nonremovable";
    public string? Error { get; set; }
    public long Used { get; set; } = 400_000_000_000;

    /// <summary>What the job to verify said the last time. Null while it runs.</summary>
    public string? VerifyResult { get; set; } = "OK";

    /// <summary>Knows less, as versions before 3.3.</summary>
    public bool IsOld { get; set; }

    /// <summary>What is in a datastore can't be listed.</summary>
    public bool FailsToList { get; set; }

    protected override async Task AnswerAsync(HttpContext context)
    {
        if (context.Request.Headers.Authorization != $"PBSAPIToken={Token}:{Secret}")
        {
            context.Response.StatusCode = 401;
            return;
        }
        var path = context.Request.Path.Value!.Replace("/api2/json/", "", StringComparison.Ordinal).Split('/');
        if (IsOld && context.Request.Query.ContainsKey("sync-direction"))
            context.Response.StatusCode = 400;
        else if (IsOld && path is ["admin", "gc"])
            context.Response.StatusCode = 404;
        else if (path is ["nodes", "localhost", "apt", "update"] && !Privileges.Contains("Sys.Audit"))
            context.Response.StatusCode = 403;
        else if (Answer(path, context.Request.Query["ns"].ToString()) is { } data)
            await context.Response.WriteAsJsonAsync(new Dictionary<string, object> { ["data"] = data });
        else
            context.Response.StatusCode = 500;
    }

    private object? Answer(string[] path, string space)
    {
        var ran = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds();
        switch (path)
        {
            case ["version"]: return new { version = "4.1", release = "2", repoid = "0000000" };
            case ["access", "permissions"]: return new Dictionary<string, object> { ["/"] = Privileges.ToDictionary(p => p, _ => true) };
            case ["status", "datastore-usage"]:
                return Stores.Keys.Select(s => Error is null ? (object)new { store = s, total = 1_000_000_000_000, used = Used, avail = 1_000_000_000_000 - Used } : new { store = s, error = Error });
            case ["admin", "datastore"]:
                return Stores.Keys.Select(s => new Dictionary<string, object?> { ["store"] = s, ["comment"] = "Made up", ["maintenance"] = Maintenance, ["mount-status"] = MountStatus });
            case ["admin", "datastore", var store, "namespace"] when !FailsToList:
                return Stores[store].Select(b => b.Space).Append("").Distinct().Select(n => new { ns = n });
            case ["admin", "datastore", var store, "snapshots"] when !FailsToList:
                return Stores[store].Where(b => b.Space == space).Select(b => new Dictionary<string, object?>
                {
                    ["backup-type"] = b.Type, ["backup-id"] = b.Id, ["backup-time"] = b.At.ToUnixTimeSeconds(), ["size"] = b.Size, ["comment"] = b.Comment, ["files"] = Array.Empty<string>(), ["protected"] = false,
                    ["verification"] = b.Verified is null ? null : new { state = b.Verified, upid = "UPID:pbs1:0" },
                });
            case ["admin", "sync"]: return Array.Empty<object>();
            case ["admin", "verify"]:
                return new[] { new Dictionary<string, object?> { ["id"] = "v-1", ["store"] = "main", ["comment"] = "Weekly check", ["schedule"] = "sat 05:00", ["last-run-upid"] = "UPID:pbs1:1", ["last-run-state"] = VerifyResult, ["last-run-endtime"] = VerifyResult is null ? null : ran, ["next-run"] = ran + 604800 } };
            case ["admin", "prune"]:
                return new[] { new Dictionary<string, object?> { ["id"] = "p-1", ["store"] = "main", ["schedule"] = "daily", ["disable"] = true, ["last-run-upid"] = "UPID:pbs1:2", ["last-run-state"] = "some old error", ["last-run-endtime"] = ran } };
            case ["admin", "gc"]: return Stores.Keys.Select(s => new Dictionary<string, object?> { ["store"] = s }); // nobody planned it
            case ["nodes", "localhost", "apt", "update"]: return Updates.Select(FakePackage.Describe);
            case ["nodes", "localhost", "tasks"]: return new[] { new { node = "pbs1" } };
            case ["nodes", "localhost", "network"]: return new object[] { new { name = "lo", type = "loopback", cidr = "127.0.0.1/8" }, new { name = "nic0", type = "eth", cidr = "192.0.2.9/24" } };
            default: return null;
        }
    }
}
