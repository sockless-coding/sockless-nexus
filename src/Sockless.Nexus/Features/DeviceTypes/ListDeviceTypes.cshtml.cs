using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.DeviceTypes;

/// <summary>The types of devices that an Admin added to those that Nexus knows.</summary>
[Authorize(Capabilities.ManageTypes)]
public sealed class ListDeviceTypesModel(NexusDbContext db) : PageModel
{
    public List<(DeviceType Type, int Devices)> Rows { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var used = await db.Devices.Where(d => d.TypeId != null && d.Status != DeviceStatus.Retired).GroupBy(d => d.TypeId!.Value).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        Rows = [.. (await db.DeviceTypes.AsNoTracking().ToListAsync(ct)).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).Select(t => (t, used.GetValueOrDefault(t.Id)))];
    }
}
