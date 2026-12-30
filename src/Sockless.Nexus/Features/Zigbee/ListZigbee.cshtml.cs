using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Zigbee;

public enum ZigbeeView { Devices, Networks, Mesh, Thread, Radios }
public enum ZigbeeFilter { Offline, BatteryNearlyEmpty, UpdateWaiting, DidntFinishJoining }

/// <summary>
/// The devices in Zigbee networks, the networks, who goes through which router, the devices that use Thread, and the radios for both. One of
/// them at a time. Everyone may look; questioning a network needs more.
/// </summary>
[Authorize(Capabilities.View)]
public sealed class ListZigbeeModel(NexusDbContext db, MeshReader reader) : PageModel
{
    public sealed record Row(Device Device, ZigbeeFact Facts, Source Source)
    {
        public bool NeedsAttention => Facts.IsOffline || Facts.NeedsBattery();
    }

    /// <param name="Hub">Null while it waits in the review list.</param>
    public sealed record NetworkRow(Source Source, Device? Hub, ZigbeeNetworkFact Facts, int Devices, int Offline);
    public sealed record ThreadRow(Device Device, ThreadFact Facts, Source Source);
    public sealed record HubRow(Device Device, List<RadioFact> Radios);

    /// <param name="Id">Null for one that Nexus doesn't know, which then goes by its address.</param>
    public sealed record MeshEnd(string Name, Guid? Id);
    public sealed record MeshHub(MeshEnd Router, bool IsCoordinator, bool IsSilent, List<(MeshEnd End, int Signal)> Devices, List<(MeshEnd End, int Signal)> Hears);

    /// <param name="Since">When it is being questioned now.</param>
    public sealed record MeshRow(Source Source, DateTimeOffset? Since, DateTimeOffset? ReadAt, string? Problem, DateTimeOffset? TriedAt, List<MeshHub> Hubs, List<MeshEnd> Unheard);

    [BindProperty(SupportsGet = true)] public ZigbeeView View { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public ZigbeeFilter? Only { get; set; }

    public List<Row> Rows { get; private set; } = [];

    /// <summary>All devices, also those that a filter leaves out.</summary>
    public int Total { get; private set; }
    public List<NetworkRow> Networks { get; private set; } = [];
    public List<ThreadRow> Threads { get; private set; } = [];
    public List<HubRow> Hubs { get; private set; } = [];
    public List<MeshRow> Meshes { get; private set; } = [];
    public bool CanAsk => User.Can(Capabilities.RunCollections);
    public List<Source> Late { get; private set; } = [];
    public bool HasSource { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var sources = await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Zigbee2Mqtt || s.Kind == SourceKind.Slzb || s.Kind == SourceKind.HomeAssistant).ToDictionaryAsync(s => s.Id, ct);
        HasSource = sources.Values.Any(s => s.Kind == SourceKind.Zigbee2Mqtt);
        var ids = sources.Keys.ToList();
        var records = await db.Records.AsNoTracking().Where(r => ids.Contains(r.SourceId) && r.MissingSince == null).ToListAsync(ct);
        var devices = await db.Devices.AsNoTracking().Where(d => db.Records.Any(r => r.DeviceId == d.Id && ids.Contains(r.SourceId))).ToDictionaryAsync(d => d.Id, ct);
        Device? DeviceOf(SourceRecord record) => record.DeviceId is { } id && devices.TryGetValue(id, out var device) && device.Status != DeviceStatus.Retired ? device : null;

        List<Row> all = [.. from record in records
                            where record.Facts.Zigbee is not null
                            let device = DeviceOf(record)
                            where device is not null
                            select new Row(device, record.Facts.Zigbee!, sources[record.SourceId])];
        Total = all.Count;
        Rows = [.. all.Where(r => Only switch
            {
                ZigbeeFilter.Offline => r.Facts.IsOffline,
                ZigbeeFilter.BatteryNearlyEmpty => r.Facts.NeedsBattery(),
                ZigbeeFilter.UpdateWaiting => r.Facts.HasUpdate,
                ZigbeeFilter.DidntFinishJoining => r.Facts.IsIncomplete,
                _ => true,
            }).Where(r => Matches(r, Q)).OrderBy(r => !r.NeedsAttention).ThenBy(r => Labels.SortKey(r.Device.Name), StringComparer.CurrentCulture)];
        Networks = [.. from record in records
                       where record.Facts.ZigbeeNetwork is not null
                       let own = all.Where(r => r.Source.Id == record.SourceId).ToList()
                       let row = new NetworkRow(sources[record.SourceId], DeviceOf(record), record.Facts.ZigbeeNetwork!, own.Count, own.Count(r => r.Facts.IsOffline))
                       orderby row.Source.Name
                       select row];
        Threads = [.. from record in records
                      where record.Facts.Thread is not null
                      let device = DeviceOf(record)
                      where device is not null
                      orderby record.Facts.Thread!.IsOnline != false, Labels.SortKey(device.Name)
                      select new ThreadRow(device, record.Facts.Thread!, sources[record.SourceId])];
        // A Home Assistant without Thread devices has nothing to do with this page.
        Late = [.. sources.Values.Where(s => (!s.Enabled || s.Failures > 0 || s.IsUntrusted) && (s.Kind != SourceKind.HomeAssistant || Threads.Exists(t => t.Source.Id == s.Id))).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];
        Hubs = [.. from record in records
                   where record.Facts.Radios.Count > 0
                   let device = DeviceOf(record)
                   where device is not null
                   orderby device.Name
                   select new HubRow(device, record.Facts.Radios)];
        if (View == ZigbeeView.Mesh)
        {
            // First who is being asked, then the answers. The other way round, one that comes in between would be missed, and the page wouldn't look again.
            var running = Networks.ToDictionary(n => n.Source.Id, n => reader.RunningSince(n.Source.Id));
            var known = await db.ZigbeeMeshes.AsNoTracking().ToDictionaryAsync(m => m.SourceId, ct);
            Meshes = [.. Networks.Select(n => Mesh(n.Source, running[n.Source.Id], known.GetValueOrDefault(n.Source.Id), records.Where(r => r.SourceId == n.Source.Id).ToDictionary(r => r.Key), DeviceOf))];
        }
        if (!Enum.IsDefined(View) || (View is ZigbeeView.Networks or ZigbeeView.Mesh && Networks.Count == 0) || (View == ZigbeeView.Thread && Threads.Count == 0) || (View == ZigbeeView.Radios && Hubs.Count == 0))
            View = ZigbeeView.Devices;
        if (View == ZigbeeView.Devices && Total + Networks.Count == 0 && Threads.Count > 0)
            View = ZigbeeView.Thread;
    }

    /// <summary>Has every router asked who it hears. The page shows the answers when they are there.</summary>
    public async Task<IActionResult> OnPostAskAsync(Guid source, CancellationToken ct)
    {
        if (!CanAsk)
            return Forbid();
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == source && s.Enabled && s.Kind == SourceKind.Zigbee2Mqtt, ct) is not { } network)
            return NotFound();
        if (reader.Start(network))
        {
            db.Record(User, "zigbee.questioned", network.Name, null, null);
            await db.SaveChangesAsync(ct);
        }
        return Redirect("/zigbee?view=mesh");
    }

    private MeshRow Mesh(Source source, DateTimeOffset? since, ZigbeeMesh? mesh, Dictionary<string, SourceRecord> records, Func<SourceRecord, Device?> deviceOf)
    {
        var facts = mesh?.Facts ?? new([], [], []);
        MeshEnd End(string address) => records.TryGetValue(address, out var record) && deviceOf(record) is { } device ? new(device.Name, device.Id) : new(address, null);
        bool IsCoordinator(string address) => records.TryGetValue(address, out var record) && record.Facts.ZigbeeNetwork is not null;

        var ways = facts.Links.Select(l => l.Device).Concat(records.Values.Where(r => r.Facts.Zigbee is { IsDisabled: false, Role: not ZigbeeRole.GreenPower }).Select(r => r.Key)).Distinct().Where(a => !facts.Routers.Contains(a) && !IsCoordinator(a))
            .Select(a => (Address: a, Way: facts.WayOf(a))).ToList();
        var through = ways.Where(w => w.Way is not null).ToLookup(w => w.Way!.Router, w => w.Way!);
        List<(MeshEnd End, int Signal)> Named(IEnumerable<ZigbeeLinkFact> links) => [.. links.Select(l => (End(l.Device), l.Signal))];
        var hubs = facts.Routers.Select(r => new MeshHub(End(r), IsCoordinator(r), facts.Silent.Contains(r), [.. Named(through[r]).OrderBy(d => Labels.SortKey(d.End.Name), StringComparer.CurrentCulture)], Named(facts.HeardBy(r))));
        return new(source, since, mesh?.ReadAt, mesh?.Problem, mesh?.TriedAt, [.. hubs.OrderBy(h => !h.IsCoordinator).ThenBy(h => Labels.SortKey(h.Router.Name), StringComparer.CurrentCulture)],
            [.. ways.Where(w => w.Way is null).Select(w => End(w.Address)).OrderBy(e => Labels.SortKey(e.Name), StringComparer.CurrentCulture)]);
    }

    /// <summary>Every word has to be found somewhere.</summary>
    private static bool Matches(Row row, string? query) => (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
        ((string?[])[row.Device.Name, row.Device.Manufacturer, row.Device.Model, row.Device.Software, row.Facts.What, row.Facts.Description, row.Facts.Address, row.Source.Name, .. row.Device.Tags])
            .Any(text => text?.Contains(word, StringComparison.CurrentCultureIgnoreCase) == true));
}
