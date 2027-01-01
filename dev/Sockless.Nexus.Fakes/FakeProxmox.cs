using System.Globalization;

namespace Sockless.Nexus.Fakes;

public sealed class FakeGuest(int id, string name)
{
    public int Id => id;
    public string Name { get; set; } = name;
    public string Type { get; init; } = "qemu";
    public string Node { get; set; } = "pve1";
    public string Mac { get; set; } = "02:00:00:00:10:" + (id % 100).ToString("00", CultureInfo.InvariantCulture);
    public Guid Uuid { get; set; } = Guid.NewGuid();
    public string? Ip { get; set; }
    public string Status { get; set; } = "running";
    public string Tags { get; set; } = "";
    public string? Lock { get; set; }
    public bool IsManaged { get; set; }

    /// <summary>Doesn't react when it is asked to shut down.</summary>
    public bool IsStubborn { get; set; }
    public string Digest => Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{Name}|{Tags}|{Mac}")));
}

/// <summary>Answers like Proxmox VE, as far as Nexus asks. Written from its API description, not recorded from a real one.</summary>
public sealed class FakeProxmox : FakeHttps
{
    public const string Token = "nexus@pve!inventory", Secret = "00000000-0000-4000-8000-000000000001", ChangeToken = "nexus@pve!changes", ChangeSecret = "00000000-0000-4000-8000-000000000002";

    public Dictionary<string, string> Nodes { get; } = new() { ["pve1"] = "192.0.2.5" };
    public HashSet<string> Offline { get; } = [];
    public List<FakeGuest> Guests { get; } = [];

    /// <summary>Null for a server that is in no cluster.</summary>
    public string? Cluster { get; set; }
    public string? ClusterId { get; set; } = "00000000000000000000000000000001";
    public HashSet<string> Privileges { get; } = ["Sys.Audit", "VM.Audit", "VM.GuestAgent.Audit"];

    /// <summary>Package, old version and new version, the same on every node.</summary>
    public List<(string Name, string? Old, string New)> Updates { get; } = [];

    /// <summary>Lists updates only for who may change the host, as before pve-manager 9.2.31.</summary>
    public bool HidesUpdates { get; set; }

    /// <summary>The list of updates can't be made.</summary>
    public bool FailsToListUpdates { get; set; }
    public List<string> Changes { get; } = [];

    /// <summary>From this path on it stops answering, as when it goes down during a run.</summary>
    public string? FailsAt { get; set; }
    private bool _down;

    protected override async Task AnswerAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;
        var mayChange = context.Request.Headers.Authorization == $"PVEAPIToken={ChangeToken}={ChangeSecret}";
        if (!mayChange && context.Request.Headers.Authorization != $"PVEAPIToken={Token}={Secret}")
        {
            context.Response.StatusCode = 401;
            return;
        }
        _down = FailsAt is not null && (_down || path.Contains(FailsAt, StringComparison.Ordinal));
        if (_down)
        {
            context.Abort();
            return;
        }
        if (context.Request.Method != "GET")
        {
            Changes.Add(path);
            context.Response.StatusCode = mayChange ? Change(context.Request.Method, path.Replace("/api2/json/nodes/", "", StringComparison.Ordinal).Split('/'), await context.Request.ReadFormAsync()) : 403;
            if (LosesAnswers)
                context.Abort();
            else if (context.Response.StatusCode == 200)
                await context.Response.WriteAsJsonAsync(new { data = "UPID:pve1:0000:0000:0000:task:100:nexus@pve!changes:" });
            return;
        }
        if (path.EndsWith("/apt/update", StringComparison.Ordinal) && (HidesUpdates || !Privileges.Contains("Sys.Audit")))
            context.Response.StatusCode = 403;
        else if (Answer(path.Replace("/api2/json", "", StringComparison.Ordinal).Trim('/').Split('/')) is { } data)
            await context.Response.WriteAsJsonAsync(new Dictionary<string, object> { ["data"] = data });
        else
            context.Response.StatusCode = 500;
    }

    /// <summary>Does what is asked, and then nobody hears of it.</summary>
    public bool LosesAnswers { get; set; }
    public string Release { get; set; } = "9.1";
    private string _exit = "OK";

    private int Change(string method, string[] path, IFormCollection form)
    {
        if (path is not [var node, var type, var id, .. var rest] || Guests.Find(g => g.Type == type && g.Node == node && g.Id.ToString(CultureInfo.InvariantCulture) == id) is not { } guest)
            return 500;
        switch (method, rest)
        {
            case ("POST", ["status", "start"]):
                (guest.Status, _exit) = ("running", "OK");
                return 200;
            case ("POST", ["status", "shutdown"]):
                _exit = guest.IsStubborn ? "VM quit/powerdown failed - got timeout" : "OK";
                guest.Status = guest.IsStubborn ? "running" : "stopped";
                return 200;
            case ("PUT", ["config"]) when form["digest"] == guest.Digest:
                foreach (var (key, value) in form)
                    if (key is "name" or "hostname")
                        guest.Name = value!;
                    else if (key == "tags")
                        guest.Tags = value!;
                    else if (key == "delete" && value == "tags")
                        guest.Tags = "";
                return 200;
            default: return 500;
        }
    }

    private object? Answer(string[] path)
    {
        switch (path)
        {
            case ["version"]: return new { version = Release + ".1", release = Release, repoid = "0000000" };
            case ["access", "permissions"]: return new Dictionary<string, object> { ["/"] = Privileges.ToDictionary(p => p, _ => 1) };
            case ["cluster", "status"]:
                var nodes = Nodes.Select((n, i) => new Dictionary<string, object> { ["type"] = "node", ["id"] = "node/" + n.Key, ["name"] = n.Key, ["ip"] = n.Value, ["nodeid"] = i + 1, ["local"] = i == 0 ? 1 : 0, ["online"] = Offline.Contains(n.Key) ? 0 : 1, ["level"] = "" });
                if (Cluster is null)
                    return nodes;
                Dictionary<string, object> cluster = new() { ["type"] = "cluster", ["id"] = "cluster", ["name"] = Cluster, ["version"] = 2, ["nodes"] = Nodes.Count, ["quorate"] = (Nodes.Count - Offline.Count) * 2 > Nodes.Count ? 1 : 0 };
                if (ClusterId is not null)
                    cluster["cluster-id"] = ClusterId;
                return nodes.Prepend(cluster);
            case ["cluster", "resources"]:
                return Nodes.Keys.Select(n => (object)new { id = "node/" + n, type = "node", node = n, status = Offline.Contains(n) ? "offline" : "online" })
                    .Concat(Guests.Select(g => (object)new { id = $"{g.Type}/{g.Id}", type = g.Type, node = g.Node, vmid = g.Id, name = g.Name, status = g.Status, template = 0, tags = g.Tags }));
            case ["nodes", var node, ..] when !Nodes.ContainsKey(node) || Offline.Contains(node): return null;
            case ["nodes", var node, "network"]:
                return new object[] { new { iface = "nic0", type = "eth", active = 1 }, new { iface = "vmbr0", type = "bridge", address = Nodes[node], cidr = Nodes[node] + "/24", gateway = "192.0.2.1" } };
            case ["nodes", _, "apt", "update"]: return FailsToListUpdates ? null : Updates.Select(FakePackage.Describe);
            case ["nodes", _, "tasks", _, "status"]: return new { status = "stopped", exitstatus = _exit };
            case ["nodes", _, var type, var id, .. var rest] when Guests.Find(g => g.Type == type && g.Id.ToString(CultureInfo.InvariantCulture) == id) is { } guest:
                return (type, rest) switch
                {
                    ("qemu", ["config"]) => new { digest = guest.Digest, tags = guest.Tags, name = guest.Name, smbios1 = $"uuid={guest.Uuid}", net0 = $"virtio={guest.Mac.ToUpperInvariant()},bridge=vmbr0,tag=20", agent = guest.Ip is null ? "0" : "1,fstrim_cloned_disks=1" },
                    ("lxc", ["config"]) => new { digest = guest.Digest, tags = guest.Tags, hostname = guest.Name, net0 = $"name=eth0,bridge=vmbr0,hwaddr={guest.Mac.ToUpperInvariant()},ip=dhcp,type=veth" },
                    (_, ["status", "current"]) => new { status = guest.Status, @lock = guest.Lock, ha = new { managed = guest.IsManaged ? 1 : 0 } },
                    ("qemu", ["agent", "network-get-interfaces"]) when guest.Ip is not null => new Dictionary<string, object>
                    {
                        ["result"] = new[] { Interface("lo", "00:00:00:00:00:00", "127.0.0.1"), Interface("ens18", guest.Mac, guest.Ip), Interface("docker0", "02:42:00:00:00:01", "172.17.0.1") },
                    },
                    ("lxc", ["interfaces"]) when guest.Ip is not null => new object[] { new { name = "eth0", hwaddr = guest.Mac, inet = guest.Ip + "/24" } },
                    _ => null,
                };
            default: return null;
        }
    }

    private static Dictionary<string, object> Interface(string name, string mac, string ip) => new()
    {
        ["name"] = name, ["hardware-address"] = mac, ["ip-addresses"] = new[] { new Dictionary<string, object> { ["ip-address"] = ip, ["ip-address-type"] = "ipv4", ["prefix"] = 24 } },
    };
}
