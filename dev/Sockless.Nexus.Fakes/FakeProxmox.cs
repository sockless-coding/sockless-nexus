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
}

/// <summary>Answers like Proxmox VE, as far as Nexus asks. Written from its API description, not recorded from a real one.</summary>
public sealed class FakeProxmox : FakeHttps
{
    public const string Token = "nexus@pve!inventory", Secret = "00000000-0000-4000-8000-000000000001";

    public Dictionary<string, string> Nodes { get; } = new() { ["pve1"] = "192.0.2.5" };
    public HashSet<string> Offline { get; } = [];
    public List<FakeGuest> Guests { get; } = [];
    public HashSet<string> Privileges { get; } = ["Sys.Audit", "VM.Audit", "VM.GuestAgent.Audit"];

    /// <summary>From this path on it stops answering, as when it goes down during a run.</summary>
    public string? FailsAt { get; set; }
    private bool _down;

    protected override async Task AnswerAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;
        if (context.Request.Headers.Authorization != $"PVEAPIToken={Token}={Secret}")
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
        if (Answer(path.Replace("/api2/json", "", StringComparison.Ordinal).Trim('/').Split('/')) is { } data)
            await context.Response.WriteAsJsonAsync(new Dictionary<string, object> { ["data"] = data });
        else
            context.Response.StatusCode = 500;
    }

    private object? Answer(string[] path)
    {
        switch (path)
        {
            case ["version"]: return new { version = "9.1.1", release = "9.1", repoid = "0000000" };
            case ["access", "permissions"]: return new Dictionary<string, object> { ["/"] = Privileges.ToDictionary(p => p, _ => 1) };
            case ["cluster", "resources"]:
                return Nodes.Keys.Select(n => (object)new { id = "node/" + n, type = "node", node = n, status = Offline.Contains(n) ? "offline" : "online" })
                    .Concat(Guests.Select(g => (object)new { id = $"{g.Type}/{g.Id}", type = g.Type, node = g.Node, vmid = g.Id, name = g.Name, status = g.Status, template = 0, tags = g.Tags }));
            case ["nodes", var node, ..] when !Nodes.ContainsKey(node) || Offline.Contains(node): return null;
            case ["nodes", var node, "network"]:
                return new object[] { new { iface = "nic0", type = "eth", active = 1 }, new { iface = "vmbr0", type = "bridge", address = Nodes[node], cidr = Nodes[node] + "/24", gateway = "192.0.2.1" } };
            case ["nodes", _, var type, var id, .. var rest] when Guests.Find(g => g.Type == type && g.Id.ToString(CultureInfo.InvariantCulture) == id) is { } guest:
                return (type, rest) switch
                {
                    ("qemu", ["config"]) => new { name = guest.Name, smbios1 = $"uuid={guest.Uuid}", net0 = $"virtio={guest.Mac.ToUpperInvariant()},bridge=vmbr0,tag=20", agent = guest.Ip is null ? "0" : "1,fstrim_cloned_disks=1" },
                    ("lxc", ["config"]) => new { hostname = guest.Name, net0 = $"name=eth0,bridge=vmbr0,hwaddr={guest.Mac.ToUpperInvariant()},ip=dhcp,type=veth" },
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
