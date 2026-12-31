using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Electricity;

/// <summary>For each phase of the mains: how much it gives now, and what is on it.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowPhasesModel(NexusDbContext db) : PageModel
{
    /// <summary>The rest is one press away.</summary>
    public const int Shown = 10;

    /// <param name="IsLate">Its source can't be read at the moment, or is off.</param>
    public sealed record Meter(Device Device, MeterFact Facts, DateTimeOffset At, bool IsLate);

    /// <param name="Outlets">Only counted, because what is plugged in says more.</param>
    public sealed record Row(Phases Phase, List<Device> Devices, int Outlets);

    public List<Meter> Meters { get; private set; } = [];
    public List<Row> Rows { get; private set; } = [];
    public bool IsEmpty => Meters.Count == 0 && Rows.TrueForAll(r => r.Devices.Count + r.Outlets == 0);

    public async Task OnGetAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ToDictionaryAsync(d => d.Id, ct);
        var read = await db.Records.AsNoTracking().Where(r => r.DeviceId != null).Join(db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.SmartMeter), r => r.SourceId, s => s.Id, (r, s) => new { Record = r, Source = s }).ToListAsync(ct);
        Meters = [.. read.Where(x => x.Record is { MissingSince: null, Facts.Meter: not null } && devices[x.Record.DeviceId!.Value].Status != DeviceStatus.Retired)
            .Select(x => new Meter(devices[x.Record.DeviceId!.Value], x.Record.Facts.Meter!, x.Record.LastSeenAt, !x.Source.Enabled || x.Source.Failures > 0)).OrderBy(m => m.Device.Name, StringComparer.CurrentCultureIgnoreCase)];

        var cabling = new Cabling(devices, await db.Cables.AsNoTracking().ToListAsync(ct));
        var used = devices.Values.Where(d => d.Status != DeviceStatus.Retired).Select(d => (Device: d, Phases: cabling.PhasesOf(d.Id))).ToList();
        Rows = [.. new[] { Phases.L1, Phases.L2, Phases.L3 }.Select(phase =>
        {
            var on = used.Where(x => x.Phases.HasFlag(phase)).Select(x => x.Device).ToLookup(d => d.Kind == DeviceKind.PowerOutlet);
            return new Row(phase, [.. on[false].OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)], on[true].Count());
        })];
    }
}
