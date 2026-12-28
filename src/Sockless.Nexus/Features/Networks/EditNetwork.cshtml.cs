using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Networks;

[Authorize(Capabilities.EditInventory)]
public sealed class EditNetworkModel(NexusDbContext db) : PageModel
{
    public sealed class NetworkInput
    {
        [Required(ErrorMessage = "Enter a name."), StringLength(100)] public string Name { get; set; } = "";
        [StringLength(60)] public string? Prefix { get; set; }
        [Range(1, 4094, ErrorMessage = "A VLAN has a number from 1 to 4094.")] public int? VlanId { get; set; }
        [StringLength(50)] public string? Gateway { get; set; }
        [StringLength(20000)] public string? Notes { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public NetworkInput Input { get; set; } = new();
    public bool IsDiscovered { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (Id is null)
            return Page();
        if (await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == Id, ct) is not { } network)
            return NotFound();
        IsDiscovered = network.SourceId is not null;
        Input = new() { Name = network.Name, Prefix = network.Prefix?.ToString(), VlanId = network.VlanId, Gateway = network.Gateway?.ToString(), Notes = network.Notes };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        var network = Id is null ? new Network() : await db.Networks.FirstOrDefaultAsync(n => n.Id == Id, ct);
        if (network is null)
            return NotFound();

        var prefix = Network.ParsePrefix(Input.Prefix);
        var gateway = Network.ParseAddress(Input.Gateway);
        if (Input.Prefix.OrNull() is null ? Input.VlanId is null : prefix is null)
            ModelState.AddModelError("Input.Prefix", "Enter a range such as 192.0.2.0/24, or at least a VLAN.");
        else if (prefix is null && await db.Networks.FirstOrDefaultAsync(n => n.VlanId == Input.VlanId && n.Id != network.Id && (n.Prefix != null || n.SourceId == null), ct) is { } vlan)
            ModelState.AddModelError("Input.VlanId", $"{vlan.Name} already has this VLAN. Enter a range, if this is another network in it.");
        else if (prefix is { } wanted && await db.Networks.FirstOrDefaultAsync(n => n.Prefix == wanted && n.Id != network.Id, ct) is { } same)
            ModelState.AddModelError("Input.Prefix", $"{same.Name} already has this range.");
        if ((await db.Ranges.Where(r => r.NetworkId == network.Id && r.SourceId == null).ToListAsync(ct)).Find(r => prefix is not { } around || !around.Contains(r.First) || !around.Contains(r.Last)) is { } outside)
            ModelState.AddModelError("Input.Prefix", $"{outside.Text} is set apart in it, and would be outside.");
        if (Input.Gateway.OrNull() is not null && (gateway is null || prefix is not { } range || !range.Contains(gateway)))
            ModelState.AddModelError("Input.Gateway", "Enter an address inside the range.");
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : network.Snapshot();
        (network.Name, network.Prefix, network.VlanId, network.Gateway, network.Notes) = (Input.Name.Trim(), prefix, Input.VlanId, gateway, Input.Notes.OrNull());
        network.SourceId = null; // from now on it belongs to people
        if (Id is null)
            db.Networks.Add(network);
        // What a source only knew as a VLAN is this one.
        db.Networks.RemoveRange(await db.Networks.Where(n => n.VlanId != null && n.VlanId == Input.VlanId && n.Prefix == null && n.SourceId != null && n.Id != network.Id).ToListAsync(ct));
        db.Record(User, Id is null ? "network.created" : "network.updated", network.Name, before, network.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/networks/{network.Id}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (await db.Networks.FirstOrDefaultAsync(n => n.Id == Id, ct) is not { } network)
            return NotFound();
        db.Networks.Remove(network);
        db.Record(User, "network.deleted", network.Name, network.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{network.Name} was deleted.");
        return Redirect("/networks");
    }
}
