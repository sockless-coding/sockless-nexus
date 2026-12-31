using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Racks;

/// <summary>Both sides of a rack, and the same as a table. Everyone may look; moving checks for more.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowRackModel(NexusDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Rack Rack { get; private set; } = null!;
    public string? LocationPath { get; private set; }
    private Dictionary<Guid, Device> _devices = [];
    private Cabling _cabling = null!;

    /// <summary>From the top down, as in the drawing.</summary>
    public IEnumerable<RackItem> Items => Rack.Items.OrderBy(i => i.Unit == 0).ThenBy(i => Rack.CountsFromTop ? i.Unit : -i.Unit).ThenBy(i => i.Face).ThenBy(NameOf, StringComparer.CurrentCultureIgnoreCase);
    public Device? DeviceOf(RackItem item) => item.DeviceId is { } id ? _devices.GetValueOrDefault(id) : null;
    public RackItem? CarrierOf(RackItem item) => Rack.Items.Find(i => i.Id == item.StandsOnId);
    public string NameOf(RackItem item) => DeviceOf(item)?.Name ?? item.Label ?? "";
    public IEnumerable<string> AddressesOf(RackItem item) => DeviceOf(item)?.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip).Distinct().OrderBy(Network.SortKey).Take(3).Select(ip => ip.ToString()) ?? [];
    public IEnumerable<string> PowerOf(RackItem item) => item.DeviceId is { } id ? _cabling.Supply(id).Where(s => s.Depth == 0).Select(s => _devices[s.Cable.ToId].Name + (s.Cable.Socket is { } socket ? ", " + socket : "")) : [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    /// <summary>From dragging or the arrow keys. The form of the item does the same.</summary>
    public async Task<IActionResult> OnPostMoveAsync(Guid mounted, int unit, RackFace face, int? left, CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (!await LoadAsync(ct) || Rack.Items.Find(i => i.Id == mounted) is not { } moved)
            return NotFound();
        var before = moved.Snapshot();
        var carried = Rack.CarriedBy(moved).ConvertAll(i => (Item: i, Before: i.Snapshot()));
        var place = moved.Place with { Unit = unit, Face = face, Left = left ?? moved.Left };
        if (!Rack.StandsAt(moved, place))
            place = place with { StandsOnId = null }; // dragged off the shelf
        var problem = unit < 1 || !Enum.IsDefined(face) ? "This is not a place in the rack." : Rack.Put(moved, place, NameOf);
        if (problem is not null)
        {
            ModelState.AddModelError("", $"{NameOf(moved)} can't go there. {problem}");
            return Page();
        }
        db.Record(User, "rack.item-moved", $"{Rack.Name}: {NameOf(moved)}", before, moved.Snapshot());
        foreach (var (other, was) in carried.Where(c => !c.Before.Equals(c.Item.Snapshot())))
            db.Record(User, "rack.item-moved", $"{Rack.Name}: {NameOf(other)}", was, other.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/racks/{Id}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Racks.Include(r => r.Items).FirstOrDefaultAsync(r => r.Id == Id, ct) is not { } rack)
            return false;
        Rack = rack;
        LocationPath = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Path(rack.LocationId);
        _devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToDictionaryAsync(d => d.Id, ct);
        _cabling = new(_devices, await db.Cables.AsNoTracking().ToListAsync(ct));
        return true;
    }
}
