using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Overview;

/// <summary>What needs attention. Everyone may look; saying that a device is known needs more.</summary>
[Authorize(Capabilities.View)]
public sealed class OverviewModel(NexusDbContext db) : PageModel
{
    private const int Shown = 10;

    /// <param name="IsAway">A machine whose agent is silent, as it often is.</param>
    public sealed record SourceRow(Source Source, DateTimeOffset? LastAt, bool IsAway);

    public int Devices { get; private set; }
    public int Missing { get; private set; }
    /// <summary>Virtual machines and containers of which their host says whether they are running.</summary>
    public int Machines { get; private set; }
    public int Running { get; private set; }
    public int Networks { get; private set; }
    /// <summary>Without virtual machines, containers and the smart home.</summary>
    public int Physical { get; private set; }
    public int ToReview { get; private set; }

    /// <summary>The latest first. New devices have a list of their own.</summary>
    public List<Alert> Problems { get; private set; } = [];
    public int AllProblems { get; private set; }
    public List<Device> New { get; private set; } = [];
    public int AllNew { get; private set; }
    public List<SourceRow> Sources { get; private set; } = [];
    public List<HistoryEvent> Events { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        // What the pages behind these numbers show. The kind comes from two places, so the database can't count it.
        var all = await db.Devices.Where(d => d.Status != DeviceStatus.Retired && !d.IsTransient).ToListAsync(ct);
        (Devices, Missing) = (all.Count, all.Count(d => d.Status == DeviceStatus.Missing));
        Physical = all.Count(d => !d.IsVirtual && !d.IsSmartHome && d.Kind != DeviceKind.PowerOutlet);
        var machines = all.Where(d => d is { IsVirtual: true, Kind: not DeviceKind.Container, Status: DeviceStatus.Active, IsRunning: not null }).ToList();
        (Machines, Running) = (machines.Count, machines.Count(d => d.IsRunning == true));
        Networks = await db.Networks.CountAsync(ct);
        ToReview = await db.Records.CountAsync(r => r.DeviceId == null && r.MissingSince == null, ct);

        var problems = db.Alerts.Where(a => a.OpenedAt != null && a.Kind != AlertKind.NewDevice && a.Kind != AlertKind.NewPrivateDevice);
        (Problems, AllProblems) = (await problems.OrderByDescending(a => a.OpenedAt).Take(Shown).ToListAsync(ct), await problems.CountAsync(ct));
        var fresh = db.Devices.Where(Device.IsNew(DateTimeOffset.UtcNow));
        (New, AllNew) = (await fresh.Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().OrderBy(d => d.IsTransient).ThenByDescending(d => d.NewSince).Take(Shown).ToListAsync(ct), await fresh.CountAsync(ct));
        if (User.Can(Capabilities.RunCollections))
        {
            var agents = await db.ReadPresenceAsync(ct);
            Sources = [.. (await db.Sources.Where(s => s.Enabled).Select(s => new { Source = s, At = db.Runs.Where(r => r.SourceId == s.Id && r.Outcome != RunOutcome.Failed).Max(r => (DateTimeOffset?)r.EndedAt) }).ToListAsync(ct))
                .OrderBy(s => s.Source.Name, StringComparer.CurrentCultureIgnoreCase).Select(s => new SourceRow(s.Source, s.At, agents.GetValueOrDefault(s.Source.Id)?.At(DateTimeOffset.UtcNow) == Silence.Expected))];
        }
        Events = await db.Events.OrderByDescending(e => e.Id).Take(Shown).ToListAsync(ct);
    }

    /// <summary>Only the devices that were on the page. Others may have come since.</summary>
    public async Task<IActionResult> OnPostKnownAsync(List<Guid> ids, CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        foreach (var device in await db.Devices.Where(d => ids.Contains(d.Id) && d.NewSince != null).ToListAsync(ct))
        {
            device.NewSince = null;
            db.Record(User, "device.known", device.Name, null, null);
        }
        await db.SaveChangesAsync(ct);
        return Redirect("/overview");
    }
}
