using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reconciliation;

/// <summary>Makes two devices one, or takes one source's record out of a device again.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class MergeDeviceModel(NexusDbContext db, Reconciler reconciler) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Device Device { get; private set; } = null!;
    public List<Device> Others { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(Guid? other, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (other is null || await reconciler.MergeAsync(Id, other.Value, ct) is not var (target, gone))
        {
            if (!await LoadAsync(ct))
                return NotFound();
            ModelState.AddModelError("", "Choose another device.");
            return Page();
        }
        db.Record(User, "device.merged", target.Name, gone.Snapshot(), target.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify($"{gone.Name} is now part of {target.Name}.");
        return Redirect($"/devices/{Id}");
    }

    public async Task<IActionResult> OnPostSplitAsync(Guid record, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        // The last record can't leave: that would only make an empty device.
        if (await db.Records.CountAsync(r => r.DeviceId == Id, ct) < 2 || !await db.Records.AnyAsync(r => r.Id == record && r.DeviceId == Id, ct) || await reconciler.AssignAsync(record, null, ct) is not { } device)
            return NotFound();
        db.Record(User, "device.split", device.Name, null, new { From = Id, record });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/devices/{device.Id}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var all = await db.Devices.AsNoTracking().ToListAsync(ct);
        Others = [.. all.Where(d => d.Id != Id).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        return all.Find(d => d.Id == Id) is { } device && (Device = device) is not null;
    }
}
