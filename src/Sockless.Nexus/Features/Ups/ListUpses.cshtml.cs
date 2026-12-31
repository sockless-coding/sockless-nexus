using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Ups;

/// <summary>All UPSs side by side.</summary>
[Authorize(Capabilities.View)]
public sealed class ListUpsesModel(NexusDbContext db) : PageModel
{
    /// <param name="IsMissing">Its machine no longer has it, or is not there.</param>
    /// <param name="ReadBy">The machine that it is connected to.</param>
    public sealed record Row(Device Device, UpsFact Facts, DateTimeOffset At, bool IsMissing, Device? ReadBy, BatteryRule? Rule);

    public List<Row> Rows { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var records = (await db.Records.AsNoTracking().Where(r => r.Key.StartsWith("ups/") && r.DeviceId != null).ToListAsync(ct)).Where(r => r.Facts.Ups is not null)
            .GroupBy(r => r.DeviceId!.Value).Select(g => g.OrderBy(r => r.MissingSince is not null).ThenByDescending(r => r.LastSeenAt).First()).ToList();
        var sources = records.Select(r => r.SourceId).ToList();
        var readers = await db.Records.AsNoTracking().Where(r => r.Key == "host" && r.DeviceId != null && sources.Contains(r.SourceId)).ToDictionaryAsync(r => r.SourceId, r => r.DeviceId!.Value, ct);
        var ids = records.Select(r => r.DeviceId!.Value).Concat(readers.Values).ToList();
        var devices = await db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        var rules = await db.BatteryRules.AsNoTracking().ToDictionaryAsync(r => r.DeviceId, ct);
        Rows = [.. from record in records
                   let device = devices[record.DeviceId!.Value]
                   where device.Status != DeviceStatus.Retired
                   orderby device.Name
                   select new Row(device, record.Facts.Ups!, record.LastSeenAt, record.MissingSince is not null, readers.TryGetValue(record.SourceId, out var reader) ? devices[reader] : null, rules.GetValueOrDefault(device.Id))];
    }
}
