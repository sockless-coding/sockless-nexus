using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Racks;

/// <summary>Where something is in a rack. Two things in one place are refused.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class EditRackItemModel(NexusDbContext db) : PageModel
{
    public sealed class ItemInput
    {
        public Guid? DeviceId { get; set; }
        [StringLength(100)] public string? Label { get; set; }
        [Range(0, Rack.MaxHeight, ErrorMessage = "Enter a number from 0 to 60.")] public int Unit { get; set; } = 1;
        [Range(1, Rack.MaxHeight, ErrorMessage = "Enter a number from 1 to 60.")] public int Height { get; set; } = 1;
        public RackFace Face { get; set; }
        public bool IsHalfDepth { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid RackId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public ItemInput Input { get; set; } = new();
    public Rack Rack { get; private set; } = null!;
    public string ItemName { get; private set; } = "";

    /// <summary>What is in no rack yet, and this one itself.</summary>
    public List<Device> Devices { get; private set; } = [];
    private Dictionary<Guid, string> _names = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } item)
            return NotFound();
        if (Id is not null)
            Input = new() { DeviceId = item.DeviceId, Label = item.Label, Unit = item.Unit, Height = item.Height, Face = item.Face, IsHalfDepth = item.IsHalfDepth };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (await LoadAsync(ct) is not { } item)
            return NotFound();
        if (Input.DeviceId is null && Input.Label.OrNull() is null)
            ModelState.AddModelError("Input.Label", "Choose a device, or say what it is.");
        if (Input.DeviceId is { } device && Devices.TrueForAll(d => d.Id != device))
            ModelState.AddModelError("Input.DeviceId", "This device is in a rack already, or gone.");
        if (ModelState.IsValid && Rack.Problem(new() { Id = item.Id, Unit = Input.Unit, Height = Input.Height, Face = Input.Face, IsHalfDepth = Input.IsHalfDepth }, NameOf) is { } problem)
            ModelState.AddModelError("Input.Unit", problem);
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : item.Snapshot();
        (item.DeviceId, item.Label, item.Unit, item.Height, item.Face, item.IsHalfDepth) = (Input.DeviceId, Input.DeviceId is null ? Input.Label.OrNull() : null, Input.Unit, Input.Height, Input.Face, Input.IsHalfDepth);
        if (Id is null)
            Rack.Items.Add(item);
        db.Record(User, Id is null ? "rack.item-added" : "rack.item-moved", $"{Rack.Name}: {NameOf(item)}", before, item.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/racks/{RackId}");
    }

    public async Task<IActionResult> OnPostRemoveAsync(CancellationToken ct)
    {
        if (Id is null || await LoadAsync(ct) is not { } item)
            return NotFound();
        Rack.Items.Remove(item);
        db.Record(User, "rack.item-removed", $"{Rack.Name}: {NameOf(item)}", item.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        return Redirect($"/racks/{RackId}");
    }

    private string NameOf(RackItem item) => item.DeviceId is { } id ? _names.GetValueOrDefault(id, "a device") : item.Label ?? "";

    private async Task<RackItem?> LoadAsync(CancellationToken ct)
    {
        if (await db.Racks.Include(r => r.Items).FirstOrDefaultAsync(r => r.Id == RackId, ct) is not { } rack || (Id is null ? new() : rack.Items.Find(i => i.Id == Id)) is not { } item)
            return null;
        Rack = rack;
        var devices = await db.Devices.AsNoTracking().ToListAsync(ct);
        _names = devices.ToDictionary(d => d.Id, d => d.Name);
        var mounted = (await db.Racks.AsNoTracking().SelectMany(r => r.Items).Where(i => i.DeviceId != null).Select(i => i.DeviceId!.Value).ToListAsync(ct)).ToHashSet();
        Devices = [.. devices.Where(d => d.Id == item.DeviceId || (!mounted.Contains(d.Id) && d is { Status: not DeviceStatus.Retired, IsTransient: false, HostId: null })).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        ItemName = NameOf(item);
        return item;
    }
}
