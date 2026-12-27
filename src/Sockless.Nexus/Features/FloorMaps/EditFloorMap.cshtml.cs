using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.FloorMaps;

[Authorize(Capabilities.EditInventory)]
public sealed class EditFloorMapModel(NexusDbContext db) : PageModel
{
    public sealed class MapInput
    {
        [Required(ErrorMessage = "Enter a name."), StringLength(100)] public string Name { get; set; } = "";
        public Guid? LocationId { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public MapInput Input { get; set; } = new();
    public List<LocationTree.Node> Locations { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } map)
            return NotFound();
        Input = new() { Name = map.Name, LocationId = map.LocationId };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(IFormFile? image, CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } map)
            return NotFound();
        MapImage? picture = null;
        if (image is { Length: > MapImage.MaxBytes })
            ModelState.AddModelError("image", "Choose a picture of at most 15 MB.");
        else if (image is { Length: > 0 })
        {
            using var file = new MemoryStream();
            await image.CopyToAsync(file, ct);
            picture = MapImage.Read(file.ToArray(), out var problem);
            if (picture is null)
                ModelState.AddModelError("image", problem);
        }
        else if (Id is null)
            ModelState.AddModelError("image", "Choose a picture of the floor.");
        if (Input.LocationId is { } location && Locations.TrueForAll(l => l.Location.Id != location))
            ModelState.AddModelError("", "This location is gone. Choose another one.");
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : map.Snapshot();
        (map.Name, map.LocationId) = (Input.Name.Trim(), Input.LocationId);
        if (Id is null)
            db.FloorMaps.Add(map);
        if (picture is not null)
        {
            (map.Width, map.Height, map.ImageHash) = (picture.Width, picture.Height, picture.Hash);
            if (await db.FloorImages.FindAsync([map.Id], ct) is { } stored)
                stored.Content = picture.Content;
            else
                db.FloorImages.Add(new() { MapId = map.Id, Content = picture.Content });
        }
        db.Record(User, Id is null ? "map.created" : "map.updated", map.Name, before, map.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/maps/{map.Id}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        ModelState.Clear();
        if (Id is null || await LoadAsync(ct) is not { } map)
            return NotFound();
        db.FloorMaps.Remove(map); // with its pins, not with what they stand for
        db.Record(User, "map.deleted", map.Name, map.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{map.Name} was deleted. The devices that were on it are still there.");
        return Redirect("/maps");
    }

    private async Task<FloorMap?> LoadAsync(CancellationToken ct)
    {
        Locations = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Nodes;
        return Id is null ? new() : await db.FloorMaps.FirstOrDefaultAsync(m => m.Id == Id, ct);
    }
}
