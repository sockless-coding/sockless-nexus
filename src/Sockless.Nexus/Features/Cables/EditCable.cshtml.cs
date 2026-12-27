using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Cables;

/// <summary>A network or power cable, seen from one of its ends.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class EditCableModel(NexusDbContext db) : PageModel
{
    public sealed class CableInput
    {
        public Guid? Port { get; set; }

        /// <summary>A device, or a device and its port: "id/id".</summary>
        [Required(ErrorMessage = "Choose where it goes.")] public string Other { get; set; } = "";
        [StringLength(50)] public string? Socket { get; set; }
        [StringLength(100)] public string? Label { get; set; }
        [StringLength(200)] public string? Notes { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }

    /// <summary>For a new one.</summary>
    [BindProperty(SupportsGet = true)] public CableKind Kind { get; set; }
    [BindProperty] public CableInput Input { get; set; } = new();
    public Device Device { get; private set; } = null!;
    public IEnumerable<NetworkInterface> Ports => PortsOf(Device);
    public List<(Device Device, List<NetworkInterface> Ports)> Others { get; private set; } = [];
    private Dictionary<Guid, Device> _devices = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } cable)
            return NotFound();
        if (Id is not null)
        {
            var (own, other) = cable.FromId == DeviceId ? (cable.From, cable.To) : (cable.To, cable.From);
            Input = new() { Port = own.InterfaceId, Other = other.DeviceId + (other.InterfaceId is { } port ? $"/{port}" : ""), Socket = cable.Socket, Label = cable.Label, Notes = cable.Notes };
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (await LoadAsync(ct) is not { } cable)
            return NotFound();
        var cables = await db.Cables.AsNoTracking().Where(c => c.Kind == CableKind.Network && c.Id != cable.Id).ToListAsync(ct);
        var own = new LinkEnd(DeviceId, Kind == CableKind.Power ? null : Input.Port);
        var other = Parse(Input.Other);
        if (Problem(own) is { } wrong)
            ModelState.AddModelError("Input.Port", wrong);
        if (other is null && ModelState.IsValid)
            ModelState.AddModelError("Input.Other", "This device or port is gone. Choose another one.");
        else if (other is not null && Problem(other) is { } taken)
            ModelState.AddModelError("Input.Other", taken);
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : cable.Snapshot();
        // Which end is which only counts for power, and there the page is that of the device that gets it.
        if (Id is null || cable.FromId == DeviceId)
            (cable.FromId, cable.FromInterfaceId, cable.ToId, cable.ToInterfaceId) = (own.DeviceId, own.InterfaceId, other!.DeviceId, other.InterfaceId);
        else
            (cable.ToId, cable.ToInterfaceId, cable.FromId, cable.FromInterfaceId) = (own.DeviceId, own.InterfaceId, other!.DeviceId, other.InterfaceId);
        (cable.Socket, cable.Label, cable.Notes) = (Kind == CableKind.Power ? Input.Socket.OrNull() : null, Input.Label.OrNull(), Input.Notes.OrNull());
        if (Id is null)
            db.Cables.Add(cable);
        db.Record(User, Id is null ? "cable.created" : "cable.updated", Describe(cable), before, cable.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/devices/{DeviceId}");

        string? Problem(LinkEnd end)
        {
            if (end.InterfaceId is not { } port)
                return null;
            var device = _devices[end.DeviceId];
            if (PortsOf(device).All(p => p.Id != port))
                return "This port is gone. Choose another one.";
            var room = Cabling.Room(device.Kind);
            return cables.Count(c => c.From == end || c.To == end) < room ? null : room == 1 ? "There is a cable in this port already." : "This port has a cable on both sides already.";
        }
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        ModelState.Clear();
        if (Id is null || await LoadAsync(ct) is not { } cable)
            return NotFound();
        db.Cables.Remove(cable);
        db.Record(User, "cable.deleted", Describe(cable), cable.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify("The cable was deleted.");
        return Redirect($"/devices/{DeviceId}");
    }

    private string Describe(Cable cable) => $"{_devices[cable.FromId].Name} to {_devices[cable.ToId].Name}";

    private LinkEnd? Parse(string? text)
    {
        var parts = (text ?? "").Split('/');
        if (!Guid.TryParse(parts[0], out var device) || !Others.Exists(o => o.Device.Id == device))
            return null;
        return parts.Length == 1 || Kind == CableKind.Power ? new(device, null) : Guid.TryParse(parts[1], out var port) ? new(device, port) : null;
    }

    private static IEnumerable<NetworkInterface> PortsOf(Device device) => device.Interfaces.Where(i => i.Kind == InterfaceKind.Physical).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal);

    private async Task<Cable?> LoadAsync(CancellationToken ct)
    {
        _devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ToDictionaryAsync(d => d.Id, ct);
        if (!_devices.TryGetValue(DeviceId, out var device) || !Enum.IsDefined(Kind))
            return null;
        Device = device;
        var cable = Id is null ? new() { Kind = Kind, FromId = DeviceId } : await db.Cables.FirstOrDefaultAsync(c => c.Id == Id && (c.FromId == DeviceId || (c.ToId == DeviceId && c.Kind == CableKind.Network)), ct);
        if (cable is null)
            return null;
        Kind = cable.Kind;
        Others = [.. _devices.Values.Where(d => d.Id != DeviceId && (d is { Status: not DeviceStatus.Retired, IsTransient: false, HostId: null } || d.Id == cable.FromId || d.Id == cable.ToId))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).Select(d => (d, PortsOf(d).ToList()))];
        return cable;
    }
}
