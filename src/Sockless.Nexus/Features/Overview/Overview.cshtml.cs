using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Overview;

[Authorize(Capabilities.View)]
public sealed class OverviewModel(NexusDbContext db) : PageModel
{
    public int Devices { get; private set; }
    public int Missing { get; private set; }
    public int Networks { get; private set; }
    public int ToReview { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        Devices = await db.Devices.CountAsync(d => d.Status != DeviceStatus.Retired && !d.IsTransient, ct);
        Missing = await db.Devices.CountAsync(d => d.Status == DeviceStatus.Missing && !d.IsTransient, ct);
        Networks = await db.Networks.CountAsync(ct);
        ToReview = await db.Records.CountAsync(r => r.DeviceId == null && r.MissingSince == null, ct);
    }
}
