using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>A person says which ports of a switch lead to the internet, and deletes what was only seen there. Changes nothing on the switch.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class EditInternetPortsModel(NexusDbContext db) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Device Device { get; private set; } = null!;
    public List<NetworkInterface> Choices { get; private set; } = [];

    /// <summary>Devices that are only known by an address on such a port, and that no person touched.</summary>
    public List<Device> Strangers { get; private set; } = [];
    private List<SourceRecord> _records = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(List<Guid> ports, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (!await LoadAsync(ct) || ports.Exists(p => !Choices.Exists(c => c.Id == p)))
            return NotFound();
        string[] before = Marked();
        foreach (var port in Choices)
            port.LeadsToInternet = ports.Contains(port.Id);
        string[] after = Marked();
        if (!before.SequenceEqual(after))
            db.Record(User, "ports.internet", Device.Name, new { Ports = before }, new { Ports = after });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify(after.Length == 0 ? "No port leads to the internet." : $"Leads to the internet: {string.Join(", ", after)}.");
        return Redirect($"/devices/{Id}/internet");

        string[] Marked() => [.. Choices.Where(c => c.LeadsToInternet).Select(c => c.Name)];
    }

    public async Task<IActionResult> OnPostDeleteAsync(List<Guid> devices, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (!await LoadAsync(ct))
            return NotFound();
        // Only what was on the page, and only when it is still so.
        var gone = Strangers.Where(d => devices.Contains(d.Id)).ToList();
        foreach (var device in gone)
        {
            db.Records.RemoveRange(_records.Where(r => r.DeviceId == device.Id)); // or they would wait in the review list
            db.Devices.Remove(device);
            db.Record(User, "device.deleted", device.Name, device.Snapshot(), null);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify(gone.Count == 1 ? $"{gone[0].Name} was deleted." : $"{gone.Count} devices were deleted.");
        return Redirect($"/devices/{Id}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var all = await db.Devices.Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        if (all.Find(d => d.Id == Id) is not { Kind: DeviceKind.Switch } device)
            return false;
        Device = device;
        Choices = [.. device.Interfaces.Where(i => i.Kind == InterfaceKind.Physical || i.LeadsToInternet).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal)];
        _records = await db.Records.Where(r => r.DeviceId != null).ToListAsync(ct);
        var byDevice = _records.ToLookup(r => r.DeviceId);
        // Of this switch only: another one has a page of its own.
        var outside = Domain.Topology.Outside([device], _records);
        Strangers = [.. all.Where(d => outside.Count > 0 && byDevice[d.Id].Any() && Identity.Of(d, byDevice[d.Id]) is { IsSighting: true } && d.Interfaces.Exists(i => i.Mac is not null)
            && d.Interfaces.All(i => i.Mac is null || outside.Contains(i.Mac))).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        return true;
    }
}
