using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Racks;

[Authorize(Capabilities.View)]
public sealed class ListRacksModel(NexusDbContext db) : PageModel
{
    public List<(Rack Rack, string? Location)> Rows { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var tree = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct));
        Rows = [.. (await db.Racks.AsNoTracking().Include(r => r.Items).ToListAsync(ct)).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).Select(r => (r, tree.Path(r.LocationId)))];
    }
}
