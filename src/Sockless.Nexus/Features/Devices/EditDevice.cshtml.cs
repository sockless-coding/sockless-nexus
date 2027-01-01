using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>Adds a device, or changes what people entered about it. What sources discovered is only shown.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class EditDeviceModel(NexusDbContext db) : PageModel
{
    public sealed class DeviceInput
    {
        [StringLength(200)] public string? Name { get; set; }

        /// <summary>One that Nexus knows, or the id of a type of our own.</summary>
        [StringLength(100)] public string? Kind { get; set; }
        [StringLength(200)] public string? Manufacturer { get; set; }
        [StringLength(200)] public string? Model { get; set; }
        [StringLength(200)] public string? SerialNumber { get; set; }
        [StringLength(200)] public string? Software { get; set; }
        public Guid? LocationId { get; set; }
        public Guid? ParentId { get; set; }
        public Phases Phases { get; set; }
        [StringLength(200)] public string? Owner { get; set; }
        [StringLength(1000)] public string? Tags { get; set; }
        public DateOnly? PurchasedOn { get; set; }
        public DateOnly? WarrantyEndsOn { get; set; }
        public DateOnly? SupportEndsOn { get; set; }
        [StringLength(20000)] public string? Notes { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public DeviceInput Input { get; set; } = new();

    public DeviceFacts Discovered { get; private set; } = new();
    public KindChoices Kinds { get; private set; } = new([]);
    public string DisplayName { get; private set; } = "";
    public LocationTree Tree { get; private set; } = new([]);
    public List<Device> Others { get; private set; } = [];
    public bool HasDiscovered => Discovered.Name is not null || Discovered.Kind is not null || Discovered.Model is not null;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } device)
            return NotFound();
        var entered = device.Entered;
        Input = new()
        {
            Name = entered.Name, Kind = KindChoices.ValueOf(device), Manufacturer = entered.Manufacturer, Model = entered.Model, SerialNumber = entered.SerialNumber, Software = entered.Software,
            LocationId = device.LocationId, ParentId = device.ParentId, Owner = device.Owner, Tags = string.Join(", ", device.Tags),
            PurchasedOn = device.PurchasedOn, WarrantyEndsOn = device.WarrantyEndsOn, SupportEndsOn = device.SupportEndsOn, Notes = device.Notes, Phases = device.Phases,
        };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } device)
            return NotFound();
        if (Input.Name.OrNull() is null && Discovered.Name is null)
            ModelState.AddModelError("Input.Name", "Enter a name.");
        if (Input.ParentId is { } parent && RunsOn(parent, device.Id))
            ModelState.AddModelError("Input.ParentId", "That would make the device run on itself.");
        var kind = Input.Kind.OrNull() is { } text ? Kinds.Read(text) : new(null, null);
        if (kind is null)
            ModelState.AddModelError("Input.Kind", "Choose a kind from the list.");
        if (!ModelState.IsValid || kind is null)
            return Page();

        var before = Id is null ? null : device.Snapshot();
        device.Choose(kind.Kind, kind.Type);
        (device.Entered.Name, device.Entered.Manufacturer) = (Input.Name.OrNull(), Input.Manufacturer.OrNull());
        (device.Entered.Model, device.Entered.SerialNumber, device.Entered.Software) = (Input.Model.OrNull(), Input.SerialNumber.OrNull(), Input.Software.OrNull());
        (device.LocationId, device.ParentId, device.Owner, device.Notes) = (Input.LocationId, Input.ParentId, Input.Owner.OrNull(), Input.Notes.OrNull());
        (device.PurchasedOn, device.WarrantyEndsOn, device.Tags) = (Input.PurchasedOn, Input.WarrantyEndsOn, ParseTags(Input.Tags));
        (device.Phases, device.SupportEndsOn) = (Input.Phases, Input.SupportEndsOn);
        device.NewSince = null; // whoever writes something about it knows it
        if (Id is null)
            db.Devices.Add(device);
        db.Record(User, Id is null ? "device.created" : "device.updated", device.Name, before, device.Snapshot());
        await db.SaveChangesAsync(ct);
        this.Notify($"{device.Name} was saved.");
        return Redirect($"/devices/{device.Id}");
    }

    public static List<string> ParseTags(string? text) =>
        [.. (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    private async Task<Device?> LoadAsync(CancellationToken ct)
    {
        Kinds = new(await db.DeviceTypes.ToListAsync(ct)); // tracked, because a device gets one of them
        Tree = new(await db.Locations.AsNoTracking().ToListAsync(ct));
        Others = [.. (await db.Devices.AsNoTracking().Where(d => d.Id != Id && d.Status != DeviceStatus.Retired).ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        var device = Id is null ? new Device() : await db.Devices.FirstOrDefaultAsync(d => d.Id == Id, ct);
        (Discovered, DisplayName) = (device?.Discovered ?? new(), device?.Name ?? "");
        return device;
    }

    private bool RunsOn(Guid start, Guid target)
    {
        var parents = Others.ToDictionary(d => d.Id, d => d.ParentId);
        HashSet<Guid> seen = [];
        for (Guid? at = start; at is { } id && seen.Add(id); at = parents.GetValueOrDefault(id))
            if (id == target)
                return true;
        return false;
    }
}
