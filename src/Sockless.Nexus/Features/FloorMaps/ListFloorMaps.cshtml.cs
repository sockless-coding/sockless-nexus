using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.FloorMaps;

/// <summary>All maps, and what is on one and what isn't.</summary>
[Authorize(Capabilities.View)]
public sealed class ListFloorMapsModel(NexusDbContext db) : PageModel
{
    public sealed record Thing(string Name, string Kind, string Url, string? Location, Rack? Rack, FloorMap? Map, MapPin? Pin);

    public List<(FloorMap Map, string? Location)> Maps { get; private set; } = [];
    public List<Thing> Things { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var tree = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct));
        var maps = await db.FloorMaps.AsNoTracking().Include(m => m.Pins).ToListAsync(ct);
        var racks = await db.Racks.AsNoTracking().Include(r => r.Items).ToListAsync(ct);
        var places = new Places(maps, racks);
        Maps = [.. maps.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).Select(m => (m, tree.Path(m.LocationId)))];
        Things = [.. racks.Select(r => Of(r.Id, r.Name, "Rack", $"/racks/{r.Id}", r.LocationId))
            .Concat((await db.Devices.AsNoTracking().ToListAsync(ct)).Where(d => Places.HasPlace(d) || places.Find(d.Id) is not null).Select(d => Of(d.Id, d.Name, d.Kind.Label(), $"/devices/{d.Id}", d.LocationId)))
            .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)];

        Thing Of(Guid id, string name, string kind, string url, Guid? location) => new(name, kind, url, tree.Path(location), places.RackOf(id), places.Find(id)?.Map, places.Find(id)?.Pin);
    }
}
