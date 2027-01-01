using System.Net;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Proxmox;

/// <summary>
/// Nodes, virtual machines and containers of Proxmox VE. Fields were checked against its API description
/// (pve.proxmox.com/pve-docs/api-viewer) in December 2026.
/// </summary>
public sealed class ProxmoxCollector : ICollector
{
    internal const string ChangeToken = "changeToken", ChangeSecret = "changeSecret";

    /// <summary>Never ask for the right to change the host, only to read this.</summary>
    private const string NoUpdates = "This version of Proxmox VE doesn't tell a token that can only read which updates are waiting. Version 9.2.31 and newer do, and so does an agent on the host.";

    public SourceKind Kind => SourceKind.Proxmox;
    public string Label => "Proxmox VE";
    public string AddressHint => "pve.example.com. Port 8006 is used when there is none. One node of a cluster is enough.";
    public string[] Steps =>
    [
        "Create a user for Nexus, such as nexus@pve (Datacenter, Permissions, Users).",
        "Create an API token for it, with privilege separation.",
        "Give both the user and the token the role PVEAuditor on the path /, with propagate. A token never has more rights than its user.",
        "To read the addresses inside virtual machines, also give both a role with VM.GuestAgent.Audit (Proxmox VE 9) or VM.Monitor (8).",
    ];
    public SourceField[] Fields => [new("token", "Token ID", "As Proxmox shows it: nexus@pve!inventory"), new("secret", "Token secret", Secret: true),
        new(ChangeToken, "Token for changes, ID", "Only when Nexus may change machines. Leave both empty otherwise. Collecting never uses it.", ForChanges: true), new(ChangeSecret, "Token for changes, secret", Secret: true, ForChanges: true)];

    public string? ParseAddress(string text) => PinnedHttp.ParseAddress(text, 8006);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", $"PVEAPIToken={connection["token"]}={connection["secret"]}");
        async Task<JsonElement> Get(string path) => (await http.GetAsync("api2/json" + path, ct)).TryGetProperty("data", out var data) ? data : throw new SourceException($"The answer for {path} has no data.");

        var snapshot = new Snapshot();
        var release = (await Get("/version")).Text("release") ?? "";
        CheckRights(await Get("/access/permissions"), release, snapshot);

        var resources = (await Get("/cluster/resources")).Items().ToList();
        var clusters = await ReadClusterAsync(Get, snapshot);
        foreach (var node in resources.Where(r => r.Text("type") == "node" && r.Text("node") is not null).OrderBy(r => r.Text("node"), StringComparer.Ordinal))
            snapshot.Devices.Add(await ReadNodeAsync(node.Text("node")!, node.Text("status") == "online", release, Get, snapshot) with { Cluster = clusters.GetValueOrDefault(node.Text("node")!) });
        foreach (var guest in resources.Where(r => r.Text("type") is "qemu" or "lxc" && !r.Flag("template")).OrderBy(r => r.Number("vmid")))
            if (await ReadGuestAsync(guest, Get, snapshot) is { } device)
                snapshot.Devices.Add(device);
        if (snapshot.Devices.Exists(d => d.Updates?.Answer == UpdateAnswer.NotTold))
            snapshot.Notes.Add(NoUpdates);
        return snapshot;
    }

    /// <summary>Proxmox leaves out what the token may not see, without saying so. Machines would look deleted after a change of rights.</summary>
    private static void CheckRights(JsonElement permissions, string release, Snapshot snapshot)
    {
        bool Has(string privilege, string path) => ((string[])["/", path]).Any(p =>
            permissions.ValueKind == JsonValueKind.Object && permissions.TryGetProperty(p, out var rights) && rights.ValueKind == JsonValueKind.Object && rights.Number(privilege) == 1);
        if (!Has("VM.Audit", "/vms"))
            snapshot.Problems.Add("The token lacks VM.Audit on / with propagate, so some machines may not be shown.");
        if (!Has("Sys.Audit", "/nodes"))
            snapshot.Problems.Add("The token lacks Sys.Audit on / with propagate, so nodes can't be read.");
        var agent = release.StartsWith("8.", StringComparison.Ordinal) ? "VM.Monitor" : "VM.GuestAgent.Audit";
        if (!Has(agent, "/vms"))
            snapshot.Notes.Add($"The token lacks {agent}, so the addresses inside virtual machines can't be read.");
    }

    /// <summary>The cluster of each node. Empty for a server that is in none. Extra, so without it the snapshot is still complete.</summary>
    private static async Task<Dictionary<string, ClusterFact>> ReadClusterAsync(Func<string, Task<JsonElement>> get, Snapshot snapshot)
    {
        List<JsonElement> status;
        try
        {
            status = [.. (await get("/cluster/status")).Items()];
        }
        catch (HttpStatusException e)
        {
            snapshot.Notes.Add($"It isn't known whether the nodes are in a cluster. {e.Message}");
            return [];
        }
        static bool? Is(JsonElement item, string field) => item.Number(field) is { } number ? number == 1 : null;
        if (status.Where(s => s.Text("type") == "cluster" && s.Text("name") is not null).Take(1).ToList() is not [var cluster])
            return [];
        return status.Where(s => s.Text("type") == "node" && s.Text("name") is not null).DistinctBy(s => s.Text("name"))
            .ToDictionary(s => s.Text("name")!, s => new ClusterFact(cluster.Text("cluster-id"), cluster.Text("name")!, Is(cluster, "quorate"), Is(s, "online")));
    }

    private static async Task<DeviceFact> ReadNodeAsync(string name, bool online, string release, Func<string, Task<JsonElement>> get, Snapshot snapshot)
    {
        var fact = new DeviceFact("node/" + name) { IsWhole = true, Name = name, Kind = DeviceKind.Server, Software = "Proxmox VE " + release, System = new(SystemRelease.Proxmox, release.Split('.')[0]) };
        if (!online)
        {
            snapshot.Problems.Add($"Node {name} is offline.");
            return fact with { Updates = new(UpdateAnswer.Failed, []) { Reason = "The node is offline." } };
        }
        try
        {
            foreach (var item in (await get($"/nodes/{Uri.EscapeDataString(name)}/network")).Items())
            {
                List<AddressFact> addresses = [.. from field in (string[])["address", "address6"] let ip = Network.ParseAddress(item.Text(field)) where ip is not null select new AddressFact(ip, Assignment.Static)];
                if (item.Text("iface") is { } iface && (addresses.Count > 0 || item.Text("type") == "eth"))
                    fact.Interfaces.Add(new(iface) { Kind = item.Text("type") == "eth" ? InterfaceKind.Physical : InterfaceKind.Virtual, Addresses = addresses });
            }
        }
        catch (SourceException e) when (e is not UntrustedSourceException)
        {
            snapshot.Problems.Add($"Node {name}: {e.Message}");
        }
        return fact with { Updates = await ProxmoxUpdates.ReadAsync(name, NoUpdates, get) };
    }

    private static async Task<DeviceFact?> ReadGuestAsync(JsonElement guest, Func<string, Task<JsonElement>> get, Snapshot snapshot)
    {
        var (type, id, node) = (guest.Text("type")!, guest.Number("vmid"), guest.Text("node"));
        var name = guest.Text("name") ?? $"{type}-{id}";
        if (id is null || node is null)
            return null;
        var path = $"/nodes/{Uri.EscapeDataString(node)}/{type}/{id}";
        JsonElement config;
        try
        {
            config = await get(path + "/config");
        }
        catch (SourceException e) when (e is not UntrustedSourceException)
        {
            snapshot.Problems.Add($"{name}: {e.Message}");
            return null;
        }

        var running = guest.Text("status") == "running";
        var (interfaces, systemId) = (Interfaces(config), SystemId(type, config));
        if (running && interfaces.Count > 0 && (type == "lxc" || Options(config.Text("agent")) is var agent && (agent.ContainsKey("1") || agent.GetValueOrDefault("enabled") == "1")))
            await ReadAddressesAsync(path, type, interfaces, get);

        return new(Key(type, $"{id}", config))
        {
            IsWhole = true, Name = name, Kind = type == "qemu" ? DeviceKind.VirtualMachine : DeviceKind.Container, SystemId = systemId, ParentKey = "node/" + node, Interfaces = interfaces,
            IsRunning = guest.Text("status") switch { "running" => true, "stopped" => false, _ => null }, Tags = Tags(config.Text("tags")),
        };
    }

    /// <summary>A number is given out again after a machine is deleted. With its own id in the key, the next one is another device.</summary>
    internal static string Key(string type, string id, JsonElement config) => $"{type}/{id}/{SystemId(type, config)?.ToString() ?? (Interfaces(config) is [var first, ..] ? MacAddress.Format(first.Mac!) : "")}";
    private static Guid? SystemId(string type, JsonElement config) => type == "qemu" && Guid.TryParse(Options(config.Text("smbios1")).GetValueOrDefault("uuid"), out var uuid) ? uuid : null;
    internal static List<string> Tags(string? text) => [.. (text ?? "").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries).Distinct().Order(StringComparer.Ordinal)];

    private static List<InterfaceFact> Interfaces(JsonElement config)
    {
        List<InterfaceFact> interfaces = [];
        foreach (var property in config.EnumerateObject().Where(p => p.Name.StartsWith("net", StringComparison.Ordinal) && int.TryParse(p.Name.AsSpan(3), out _)).OrderBy(p => int.Parse(p.Name.AsSpan(3))))
        {
            // A virtual machine has "virtio=<mac>,bridge=...", a container "name=eth0,hwaddr=<mac>,...".
            var options = Options(property.Value.GetString());
            if (options.Values.Select(MacAddress.Parse).FirstOrDefault(m => m is not null) is { } mac)
                interfaces.Add(new(options.GetValueOrDefault("name", property.Name)) { Mac = mac, MacIsAssigned = true, Kind = InterfaceKind.Virtual });
        }

        return interfaces;
    }

    /// <summary>Extra. Not every machine runs the guest agent, and one that doesn't answer is no reason to call the snapshot incomplete.</summary>
    private static async Task ReadAddressesAsync(string path, string type, List<InterfaceFact> interfaces, Func<string, Task<JsonElement>> get)
    {
        JsonElement answer;
        try
        {
            answer = await get(path + (type == "lxc" ? "/interfaces" : "/agent/network-get-interfaces"));
        }
        catch (HttpStatusException e) when (e.Status is HttpStatusCode.InternalServerError or HttpStatusCode.Forbidden or HttpStatusCode.NotImplemented or HttpStatusCode.NotFound)
        {
            return;
        }
        if (type == "qemu" && answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("result", out var result))
            answer = result;
        foreach (var item in answer.Items())
        {
            var mac = MacAddress.Parse(item.Text("hardware-address") ?? item.Text("hwaddr"));
            if (mac is null || interfaces.Find(i => mac.Equals(i.Mac)) is not { } match)
                continue; // bridges and tunnels inside the machine
            var texts = item.TryGetProperty("ip-addresses", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.Items().Select(a => a.Text("ip-address")) : [item.Text("inet")?.Split('/')[0], item.Text("inet6")?.Split('/')[0]];
            foreach (var ip in texts.Select(Network.ParseAddress).OfType<IPAddress>().Where(ip => !ip.IsIPv6LinkLocal && !IPAddress.IsLoopback(ip)))
                if (match.Addresses.All(a => !a.Ip.Equals(ip)))
                    match.Addresses.Add(new(ip));
        }
    }

    /// <summary>"virtio=AA:BB,bridge=vmbr0" as a dictionary. A part without a name, such as the 1 in "1,fstrim_cloned_disks=1", is its own name.</summary>
    private static Dictionary<string, string> Options(string? text) =>
        (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).DistinctBy(p => p[0]).ToDictionary(p => p[0], p => p[^1]);
}
