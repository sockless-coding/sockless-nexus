using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Zigbee;

public enum ZigbeeView { Devices, Networks, Radios }
public enum ZigbeeFilter { Offline, BatteryNearlyEmpty, UpdateWaiting, DidntFinishJoining }

/// <summary>The devices in Zigbee networks, the networks, and the radios for Zigbee and Thread. One of them at a time.</summary>
[Authorize(Capabilities.View)]
public sealed class ListZigbeeModel(NexusDbContext db) : PageModel
{
    public sealed record Row(Device Device, ZigbeeFact Facts, Source Source)
    {
        public bool NeedsAttention => Facts.IsOffline || Facts.NeedsBattery();
    }

    /// <param name="Hub">Null while it waits in the review list.</param>
    public sealed record NetworkRow(Source Source, Device? Hub, ZigbeeNetworkFact Facts, int Devices, int Offline);
    public sealed record HubRow(Device Device, List<RadioFact> Radios);

    [BindProperty(SupportsGet = true)] public ZigbeeView View { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public ZigbeeFilter? Only { get; set; }

    public List<Row> Rows { get; private set; } = [];

    /// <summary>All devices, also those that a filter leaves out.</summary>
    public int Total { get; private set; }
    public List<NetworkRow> Networks { get; private set; } = [];
    public List<HubRow> Hubs { get; private set; } = [];
    public List<Source> Late { get; private set; } = [];
    public bool HasSource { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var sources = await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Zigbee2Mqtt || s.Kind == SourceKind.Slzb).ToDictionaryAsync(s => s.Id, ct);
        HasSource = sources.Values.Any(s => s.Kind == SourceKind.Zigbee2Mqtt);
        Late = [.. sources.Values.Where(s => !s.Enabled || s.Failures > 0 || s.IsUntrusted).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];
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
        Hubs = [.. from record in records
                   where record.Facts.Radios.Count > 0
                   let device = DeviceOf(record)
                   where device is not null
                   orderby device.Name
                   select new HubRow(device, record.Facts.Radios)];
        if (!Enum.IsDefined(View) || (View == ZigbeeView.Networks && Networks.Count == 0) || (View == ZigbeeView.Radios && Hubs.Count == 0))
            View = ZigbeeView.Devices;
    }

    /// <summary>Every word has to be found somewhere.</summary>
    private static bool Matches(Row row, string? query) => (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
        ((string?[])[row.Device.Name, row.Device.Manufacturer, row.Device.Model, row.Device.Software, row.Facts.What, row.Facts.Description, row.Facts.Address, row.Source.Name, .. row.Device.Tags])
            .Any(text => text?.Contains(word, StringComparison.CurrentCultureIgnoreCase) == true));
}
