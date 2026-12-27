using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Changes;

/// <summary>What Nexus changed, on one device or on all of them.</summary>
[Authorize(Capabilities.View)]
public sealed class ListChangesModel(NexusDbContext db) : PageModel
{
    private const int Shown = 100;
    public List<Change> Changes { get; private set; } = [];
    public Device? Device { get; private set; }

    public async Task OnGetAsync(Guid? device, CancellationToken ct)
    {
        Device = device is null ? null : await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == device, ct);
        Changes = await db.Changes.AsNoTracking().Where(c => c.Outcome != ChangeOutcome.Proposed && (device == null || c.DeviceId == device)).OrderByDescending(c => c.StartedAt).Take(Shown).ToListAsync(ct);
    }
}
