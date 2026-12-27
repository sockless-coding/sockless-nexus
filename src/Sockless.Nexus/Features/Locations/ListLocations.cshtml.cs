using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Locations;

[Authorize(Capabilities.View)]
public sealed class ListLocationsModel(NexusDbContext db) : PageModel
{
    private List<Guid> _devices = [];
    public LocationTree Tree { get; private set; } = new([]);

    public async Task OnGetAsync(CancellationToken ct)
    {
        Tree = new(await db.Locations.AsNoTracking().ToListAsync(ct));
        _devices = await db.Devices.Where(d => d.LocationId != null && d.Status != DeviceStatus.Retired).Select(d => d.LocationId!.Value).ToListAsync(ct);
    }

    /// <summary>Including the devices in the rooms of a floor, and so on.</summary>
    public int Count(Guid id)
    {
        var within = Tree.Within(id);
        return _devices.Count(within.Contains);
    }
}
