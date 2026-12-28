using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Networks;

/// <summary>Keeps addresses for something. What a source discovered, such as a DHCP pool, can't be edited here.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class EditRangeModel(NexusDbContext db) : PageModel
{
    public sealed class RangeInput
    {
        [Required(ErrorMessage = "Enter an address."), StringLength(50)] public string First { get; set; } = "";
        [StringLength(50)] public string? Last { get; set; }
        [EnumDataType(typeof(RangeKind))] public RangeKind Kind { get; set; }
        [StringLength(100)] public string? Name { get; set; }
        [StringLength(20000)] public string? Notes { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid NetworkId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public RangeInput Input { get; set; } = new();
    public Network Network { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(string? first, CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        if (Id is null)
        {
            Input.First = Network.ParseAddress(first)?.ToString() ?? "";
            return Page();
        }
        if (await FindAsync(ct) is not { } range)
            return NotFound();
        Input = new() { First = range.First.ToString(), Last = range.First.Equals(range.Last) ? null : range.Last.ToString(), Kind = range.Kind, Name = range.Name, Notes = range.Notes };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (!await LoadAsync(ct))
            return NotFound();
        var existing = Id is null ? null : await FindAsync(ct);
        if (Id is not null && existing is null)
            return NotFound();

        var first = Network.ParseAddress(Input.First);
        var last = Input.Last.OrNull() is null ? first : Network.ParseAddress(Input.Last);
        if (Input.First.OrNull() is not null && (first is null || !Network.Contains(first)))
            ModelState.AddModelError("Input.First", $"Enter an address in {Network.Prefix}.");
        if (first is not null && (last is null || !Network.Contains(last) || Network.SortKey(last) < Network.SortKey(first)))
            ModelState.AddModelError("Input.Last", $"Enter an address in {Network.Prefix} that comes after the first one.");
        if (!ModelState.IsValid)
            return Page();

        var wanted = new AddressRange { NetworkId = NetworkId, First = first!, Last = last!, Kind = Input.Kind, Name = Input.Name.OrNull(), Notes = Input.Notes.OrNull() };
        if ((await db.Ranges.AsNoTracking().Where(r => r.NetworkId == NetworkId && r.SourceId == null && r.Id != Id).ToListAsync(ct)).Find(wanted.Overlaps) is { } other)
        {
            ModelState.AddModelError("Input.First", $"{other.Text} is already set apart{(other.Name is null ? "" : $" for {other.Name}")}.");
            return Page();
        }

        var before = existing?.Snapshot();
        if (existing is null)
            db.Ranges.Add(wanted);
        else
            (existing.First, existing.Last, existing.Kind, existing.Name, existing.Notes) = (wanted.First, wanted.Last, wanted.Kind, wanted.Name, wanted.Notes);
        db.Record(User, existing is null ? "range.created" : "range.updated", $"{Network.Name}, {wanted.Text}", before, wanted.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/networks/{NetworkId}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct) || await FindAsync(ct) is not { } range)
            return NotFound();
        db.Ranges.Remove(range);
        db.Record(User, "range.deleted", $"{Network.Name}, {range.Text}", range.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{range.Text} is no longer set apart.");
        return Redirect($"/networks/{NetworkId}");
    }

    private Task<AddressRange?> FindAsync(CancellationToken ct) => db.Ranges.FirstOrDefaultAsync(r => r.Id == Id && r.NetworkId == NetworkId && r.SourceId == null, ct);

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == NetworkId && n.Prefix != null, ct) is not { } network)
            return false;
        Network = network;
        return true;
    }
}
