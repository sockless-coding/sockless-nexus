using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.History;

/// <summary>What happened on the network, to one device or to all of them.</summary>
[Authorize(Capabilities.View)]
public sealed class ListHistoryModel(NexusDbContext db) : PageModel
{
    private const int PageSize = 100;

    [BindProperty(SupportsGet = true)] public Guid? Device { get; set; }
    [BindProperty(SupportsGet = true)] public EventKind? Kind { get; set; }
    public string? DeviceName { get; private set; }
    public List<HistoryEvent> Events { get; private set; } = [];
    public long? Older { get; private set; }

    public async Task<IActionResult> OnGetAsync(long? before, CancellationToken ct)
    {
        if (Device is not null)
        {
            if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == Device, ct) is not { } device)
                return NotFound();
            DeviceName = device.Name;
        }
        Events = await db.Events.AsNoTracking().Where(e => (before == null || e.Id < before) && (Device == null || e.DeviceId == Device) && (Kind == null || e.Kind == Kind))
            .OrderByDescending(e => e.Id).Take(PageSize + 1).ToListAsync(ct);
        if (Events.Count > PageSize)
        {
            Events.RemoveAt(PageSize);
            Older = Events[^1].Id;
        }
        return Page();
    }
}
