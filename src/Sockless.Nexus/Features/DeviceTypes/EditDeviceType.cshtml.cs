using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.DeviceTypes;

[Authorize(Capabilities.ManageTypes)]
public sealed class EditDeviceTypeModel(NexusDbContext db) : PageModel
{
    public sealed class TypeInput
    {
        [Required(ErrorMessage = "Enter a name."), StringLength(60)] public string Name { get; set; } = "";
        [Required(ErrorMessage = "Choose an icon.")] public string Icon { get; set; } = "cpu-chip";
        public bool IsSmartHome { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public TypeInput Input { get; set; } = new();

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await FindAsync(ct) is not { } type)
            return NotFound();
        Show(type);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (await FindAsync(ct) is not { } type)
            return NotFound();
        var name = Input.Name?.Trim() ?? "";
        if (!DeviceType.Icons.ContainsKey(Input.Icon ?? ""))
            ModelState.AddModelError("Input.Icon", "Choose an icon from the list.");
        // A file with devices has only the name, so it has to mean one thing.
        if (KindChoices.BuiltIn(name) is not null)
            ModelState.AddModelError("Input.Name", "Nexus already has a kind with this name.");
        else if ((await db.DeviceTypes.AsNoTracking().Where(t => t.Id != type.Id).Select(t => t.Name).ToListAsync(ct)).Contains(name, StringComparer.OrdinalIgnoreCase))
            ModelState.AddModelError("Input.Name", "There is already a type with this name.");
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : type.Snapshot();
        (type.Name, type.Icon, type.IsSmartHome) = (name, Input.Icon!, Input.IsSmartHome);
        if (Id is null)
            db.DeviceTypes.Add(type);
        db.Record(User, Id is null ? "device-type.created" : "device-type.updated", type.Name, before, type.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify($"{type.Name} was saved.");
        return Redirect("/devices/types");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        ModelState.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (Id is null || await FindAsync(ct) is not { } type)
            return NotFound();
        // Retired devices count too. Otherwise what a person said about them would be gone.
        if (await db.Devices.CountAsync(d => d.TypeId == type.Id, ct) is var used and > 0)
        {
            Show(type);
            ModelState.AddModelError("", $"{type.Name} is still in use by {used} {(used == 1 ? "device" : "devices")}, retired ones included. Give {(used == 1 ? "it" : "them")} another kind first.");
            return Page();
        }
        db.DeviceTypes.Remove(type);
        db.Record(User, "device-type.deleted", type.Name, type.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify($"{type.Name} was deleted.");
        return Redirect("/devices/types");
    }

    private void Show(DeviceType type) => Input = new() { Name = type.Name, Icon = type.Icon, IsSmartHome = Id is null || type.IsSmartHome };

    private async Task<DeviceType?> FindAsync(CancellationToken ct) => Id is null ? new() : await db.DeviceTypes.FirstOrDefaultAsync(t => t.Id == Id, ct);
}
