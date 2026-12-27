using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Locations;

[Authorize(Capabilities.EditInventory)]
public sealed class EditLocationModel(NexusDbContext db) : PageModel
{
    public sealed class LocationInput
    {
        [Required(ErrorMessage = "Enter a name."), StringLength(100)] public string Name { get; set; } = "";
        public LocationKind Kind { get; set; }
        public Guid? ParentId { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public LocationInput Input { get; set; } = new();

    /// <summary>Everywhere it could be: not in itself or in something inside it.</summary>
    public List<LocationTree.Node> Parents { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } location)
            return NotFound();
        Input = new() { Name = location.Name, Kind = location.Kind, ParentId = location.ParentId };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (await LoadAsync(ct) is not { } location)
            return NotFound();
        if (Input.ParentId is { } parent && Parents.All(p => p.Location.Id != parent))
            ModelState.AddModelError("Input.ParentId", "It can't be in itself, or in something that is in it.");
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : location.Snapshot();
        (location.Name, location.Kind, location.ParentId) = (Input.Name.Trim(), Input.Kind, Input.ParentId);
        if (Id is null)
            db.Locations.Add(location);
        db.Record(User, Id is null ? "location.created" : "location.updated", location.Name, before, location.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect("/locations");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        ModelState.Clear();
        if (Id is null || await LoadAsync(ct) is not { } location)
            return NotFound();
        Input = new() { Name = location.Name, Kind = location.Kind, ParentId = location.ParentId };
        db.Locations.Remove(location);
        db.Record(User, "location.deleted", location.Name, location.Snapshot(), null);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.ForeignKeyViolation or Npgsql.PostgresErrorCodes.RestrictViolation })
        {
            ModelState.AddModelError("", $"{location.Name} is still in use. Move what is in it first.");
            return Page();
        }
        this.Notify($"{location.Name} was deleted.");
        return Redirect("/locations");
    }

    private async Task<Location?> LoadAsync(CancellationToken ct)
    {
        // Not tracked: EF would move the children of a deleted location to the top, instead of the database refusing it.
        var tree = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct));
        var own = Id is { } id ? tree.Within(id) : [];
        Parents = [.. tree.Nodes.Where(n => !own.Contains(n.Location.Id))];
        return Id is null ? new() : await db.Locations.FirstOrDefaultAsync(l => l.Id == Id, ct);
    }
}
