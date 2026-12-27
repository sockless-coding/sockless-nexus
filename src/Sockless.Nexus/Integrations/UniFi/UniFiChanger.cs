using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.UniFi;

/// <summary>
/// The actions of UniFi Network's official local API, and networks that are only a VLAN. Checked against the published schema for
/// version 10.1.68.
/// </summary>
public sealed class UniFiChanger : IChanger
{
    /// <summary>The API has a version of its own (v1), so what counts here is the major version of the application.</summary>
    private const string Versions = "10.";

    public SourceKind Kind => SourceKind.UniFi;
    public string[] Steps =>
    [
        "Nothing more to set up: the API key has all rights of the admin that made it.",
        "Changes are only made on UniFi Network 10.",
        "Possible are: turning the power of a port off and on, restarting an access point, and adding a VLAN.",
    ];
    public string Safety => "UniFi can't take a change back by itself. So Nexus only does here what doesn't cut anything off for good.";
    public TimeSpan Settles => TimeSpan.FromMinutes(2);

    public bool Can(ChangeRequest request) => request is PowerCyclePort or RestartAccessPoint or SetVlan;

    public async Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        using var http = Open(connection);
        return (await PrepareAsync(http, request, ct)).Plan;
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        using var http = Open(connection);
        ChangePlan now;
        Func<HttpRequestMessage> make;
        try
        {
            (now, make) = await PrepareAsync(http, request, ct);
        }
        catch (SourceException e) when (e is not ChangeRefusedException)
        {
            throw new ChangeRefusedException(e.Message, e); // so far it was only read
        }
        if (!now.IsSameAs(plan.Values))
            throw new ChangeRefusedException("It is no longer as the preview showed.");
        await SendAsync(http, make(), ct);
        return request.IsAction ? new DoneAction() : new Applied(async token =>
        {
            using var again = Open(connection);
            var (undo, take) = await PrepareAsync(again, plan.Undo!, token);
            if (!undo.IsDone)
                await SendAsync(again, take(), token);
        });
    }

    private static PinnedHttp Open(SourceConnection connection)
    {
        var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("X-API-KEY", connection["key"]);
        return http;
    }

    /// <summary>UniFi answers with 4xx when it doesn't do something. After anything else nobody knows.</summary>
    private static async Task SendAsync(PinnedHttp http, HttpRequestMessage message, CancellationToken ct)
    {
        using (message)
            try
            {
                await http.SendAsync(message, ct);
            }
            catch (HttpStatusException e) when ((int)e.Status is >= 400 and < 500 && e.Status != HttpStatusCode.RequestTimeout)
            {
                throw new ChangeRefusedException($"UniFi refused it ({(int)e.Status}).", e);
            }
    }

    private static async Task<(ChangePlan Plan, Func<HttpRequestMessage> Make)> PrepareAsync(PinnedHttp http, ChangeRequest request, CancellationToken ct)
    {
        var version = (await http.GetAsync(UniFiCollector.Base + "/info", ct)).Text("applicationVersion");
        if (version?.StartsWith(Versions, StringComparison.Ordinal) != true)
            throw new ChangeRefusedException($"Changes were never tested on UniFi Network {version ?? "of an unknown version"}, so Nexus doesn't make any there. Reading still works.");
        var (site, device) = await FindAsync(http, request.Key!, ct);
        var path = $"{site}/devices/{Uri.EscapeDataString(device.Text("id")!)}";
        switch (request)
        {
            case PowerCyclePort change:
                CheckOnline(device);
                var port = ((await http.GetAsync(UniFiCollector.Base + path, ct)).Field("interfaces") ?? default).Items("ports").FirstOrDefault(p => $"Port {p.Number("idx")}" == change.Port);
                if (port.Field("poe")?.Flag("enabled") != true)
                    throw new ChangeRefusedException($"{change.Port} gives no power.");
                return (new([new("Power", "On", "Off for a moment, then on again")], null, []), () => Action($"{path}/interfaces/ports/{port.Number("idx")}/actions", "POWER_CYCLE"));
            case RestartAccessPoint:
                CheckOnline(device);
                var features = device.Items("features").Select(f => f.GetString()).ToHashSet();
                if (!features.Contains("accessPoint") || features.Contains("gateway") || features.Contains("switching"))
                    throw new ChangeRefusedException("Nexus only restarts what is an access point and nothing else.");
                return (new([new("Access point", "Running", "Restarted")], null, []), () => Action(path + "/actions", "RESTART"));
            case SetVlan change:
                return await PrepareVlanAsync(http, site, change, ct);
            default:
                throw new System.Diagnostics.UnreachableException();
        }

        static HttpRequestMessage Action(string path, string name) => new(HttpMethod.Post, UniFiCollector.Base + path) { Content = JsonContent.Create(new { action = name }) };
    }

    private static async Task<(ChangePlan, Func<HttpRequestMessage>)> PrepareVlanAsync(PinnedHttp http, string site, SetVlan change, CancellationToken ct)
    {
        if (change.Id is < 2 or > 4000 || (change.Name is { } text && !VlanName.IsValid(text)))
            throw new ChangeRefusedException($"UniFi knows VLANs from 2 to 4000. {VlanName.Rule}");
        var networks = await UniFiCollector.ListAsync(http, site + "/networks", ct);
        var known = networks.Find(n => n.Number("vlanId") == change.Id);
        var now = known.ValueKind == JsonValueKind.Undefined ? null : known.Text("name") ?? "Unnamed";
        if (now is not null && change.Name is not null && now != change.Name)
            throw new ChangeRefusedException($"There is a VLAN {change.Id} already. It is called {now}.");
        if (now is null && change.Name is not null && networks.Exists(n => n.Text("name") == change.Name))
            throw new ChangeRefusedException($"There is a network called {change.Name} already.");
        var plan = new ChangePlan([new($"VLAN {change.Id}", now, change.Name)], change with { Name = now }, change.Name is null ? [] : ["UniFi switches normally pass a new VLAN on all ports that allow all of them. A wireless network for it has to be made in UniFi."]);
        if (change.Name is null && now is not null)
        {
            var network = $"{site}/networks/{Uri.EscapeDataString(known.Text("id")!)}";
            if (known.Text("management") != "UNMANAGED")
                throw new ChangeRefusedException($"UniFi does more with {now} than passing on its VLAN. Remove it in UniFi.");
            if ((await http.GetAsync($"{UniFiCollector.Base}{network}/references", ct)).Items("referenceResources").Select(r => r.Text("resourceType")).ToList() is { Count: > 0 } users)
                throw new ChangeRefusedException($"{now} is still in use: {string.Join(", ", users)}.");
            return (plan, () => new(HttpMethod.Delete, UniFiCollector.Base + network));
        }
        return (plan, () => new(HttpMethod.Post, $"{UniFiCollector.Base}{site}/networks") { Content = JsonContent.Create(new { management = "UNMANAGED", name = change.Name, enabled = true, vlanId = change.Id }) });
    }

    private static void CheckOnline(JsonElement device)
    {
        if (device.Text("state") != "ONLINE")
            throw new ChangeRefusedException("UniFi has no contact with this device.");
    }

    private static async Task<(string Site, JsonElement Device)> FindAsync(PinnedHttp http, string key, CancellationToken ct)
    {
        foreach (var item in await UniFiCollector.ListAsync(http, "/sites", ct))
        {
            var site = "/sites/" + Uri.EscapeDataString(item.Text("id") ?? "");
            foreach (var device in await UniFiCollector.ListAsync(http, site + "/devices", ct))
                if (device.Text("id") is not null && MacAddress.Parse(device.Text("macAddress")) is { } mac && UniFiCollector.Key(mac) == key)
                    return (site, device);
        }
        throw new ChangeRefusedException("UniFi doesn't know this device any more.");
    }

    private sealed class Applied(Func<CancellationToken, Task> undo) : IAppliedChange
    {
        public Task KeepAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UndoAsync(CancellationToken ct) => undo(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
