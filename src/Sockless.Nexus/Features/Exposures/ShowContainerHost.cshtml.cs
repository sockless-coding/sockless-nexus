using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Exposures;

/// <summary>A container engine and its containers. Who may edit the inventory says which device it is.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowContainerHostModel(NexusDbContext db, ExposureReader reader) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    [BindProperty] public Guid? DeviceId { get; set; }

    public ContainerHost Host { get; private set; } = null!;
    public Source Source { get; private set; } = null!;
    public (Device Device, bool IsByAddress)? Device { get; private set; }

    /// <summary>What can have a container engine, and whatever was chosen.</summary>
    public List<Device> Choices { get; private set; } = [];

    /// <summary>The sites that lead to a container, by its name.</summary>
    public ILookup<string, Site> Sites { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        DeviceId = Host.DeviceId;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.EditInventory))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        var chosen = Choices.Find(d => d.Id == DeviceId);
        if (DeviceId is not null && chosen is null)
            ModelState.AddModelError(nameof(DeviceId), "Choose a device from the list.");
        if (!ModelState.IsValid)
            return Page();

        var host = await db.ContainerHosts.SingleAsync(h => h.Id == Id, ct);
        if (host.DeviceId != chosen?.Id)
        {
            db.Record(User, "container-host.device", Host.Facts.Name, new { Device = Choices.Find(d => d.Id == host.DeviceId)?.Name }, new { Device = chosen?.Name });
            host.DeviceId = chosen?.Id;
            await db.SaveChangesAsync(ct);
        }
        return Redirect($"/exposures/hosts/{Id}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        var read = await reader.ReadAsync(devices, ct);
        if (read.Hosts.Find(h => h.Id == Id) is not { } host)
            return false;
        Host = host;
        Source = await db.Sources.AsNoTracking().SingleAsync(s => s.Id == host.SourceId, ct);
        Device = read.Exposures.DeviceOf(host);
        Choices = [.. devices.Where(d => d.Id == host.DeviceId || (d is { IsTransient: false, Status: not DeviceStatus.Retired }
            && d.Kind is DeviceKind.Server or DeviceKind.VirtualMachine or DeviceKind.Container or DeviceKind.Computer or DeviceKind.Storage or DeviceKind.Router or DeviceKind.Other)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        Sites = read.Sites.SelectMany(read.Entries).Where(e => e.Destination is { Container: not null } to && to.Host!.Id == Id).ToLookup(e => e.Destination!.Container!.Name, e => e.Site);
        return true;
    }
}
