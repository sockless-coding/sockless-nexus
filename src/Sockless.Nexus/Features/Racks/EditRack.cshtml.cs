using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Racks;

[Authorize(Capabilities.EditInventory)]
public sealed class EditRackModel(NexusDbContext db) : PageModel
{
    public sealed class RackInput
    {
        [Required(ErrorMessage = "Enter a name."), StringLength(100)] public string Name { get; set; } = "";
        public Guid? LocationId { get; set; }
        [Range(1, Rack.MaxHeight, ErrorMessage = "Enter a number from 1 to 60.")] public int Height { get; set; } = 42;
        public bool CountsFromTop { get; set; }
        [StringLength(4000)] public string? Notes { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public RackInput Input { get; set; } = new();
    public List<LocationTree.Node> Locations { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } rack)
            return NotFound();
        Input = new() { Name = rack.Name, LocationId = rack.LocationId, Height = rack.Height, CountsFromTop = rack.CountsFromTop, Notes = rack.Notes };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (await LoadAsync(ct) is not { } rack)
            return NotFound();
        if (rack.Items.Where(i => i.Unit > 0).Select(i => i.Last).DefaultIfEmpty().Max() is var highest && highest > Input.Height)
            ModelState.AddModelError("Input.Height", $"There is something in unit {highest}. Move it first.");
        if (Input.CountsFromTop != rack.CountsFromTop && rack.Items.Exists(i => i.Unit > 0 && i.StandsOnId is not null))
            ModelState.AddModelError("", "Things in this rack stand on something, and counting the other way would turn them upside down. Set them to stand on nothing first.");
        if (Input.LocationId is { } location && Locations.TrueForAll(l => l.Location.Id != location))
            ModelState.AddModelError("", "This location is gone. Choose another one.");
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : rack.Snapshot();
        (rack.Name, rack.LocationId, rack.Height, rack.CountsFromTop, rack.Notes) = (Input.Name.Trim(), Input.LocationId, Input.Height, Input.CountsFromTop, Input.Notes.OrNull());
        if (Id is null)
            db.Racks.Add(rack);
        db.Record(User, Id is null ? "rack.created" : "rack.updated", rack.Name, before, rack.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/racks/{rack.Id}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        ModelState.Clear();
        if (Id is null || await LoadAsync(ct) is not { } rack)
            return NotFound();
        db.Racks.Remove(rack); // the devices in it stay
        db.Record(User, "rack.deleted", rack.Name, rack.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{rack.Name} was deleted. The devices that were in it are still there.");
        return Redirect("/racks");
    }

    private async Task<Rack?> LoadAsync(CancellationToken ct)
    {
        Locations = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Nodes;
        return Id is null ? new() : await db.Racks.Include(r => r.Items).FirstOrDefaultAsync(r => r.Id == Id, ct);
    }
}
