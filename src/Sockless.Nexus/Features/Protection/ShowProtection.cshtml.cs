using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Protection;

/// <summary>What changes must not touch, and why. Everyone may look; the handlers that change it check for more.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowProtectionModel(NexusDbContext db, TopologyReader reader) : PageModel
{
    public sealed record Row(Device Device, NetworkInterface Port, List<string> Reasons, Guid? EnteredId);

    public ProtectedPaths Paths { get; private set; } = null!;
    public List<(Domain.Protection Start, Device Device)> Starts { get; private set; } = [];
    public List<Row> Ports { get; private set; } = [];
    public List<Device> Devices { get; private set; } = [];
    public List<(Device Device, List<NetworkInterface> Ports)> Choices { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var all = await reader.ReadAsync(ct);
        Paths = await reader.ProtectAsync(all, ct);
        var entered = await db.Protections.AsNoTracking().ToListAsync(ct);
        Starts = [.. entered.Where(p => p.InterfaceId is null).OrderBy(p => !p.IsNexus).Select(p => (p, all.Devices[p.DeviceId]))];
        Ports = [.. from device in all.Devices.Values from port in device.Interfaces where Paths.Ports.ContainsKey(port.Id)
                    orderby device.Name, Labels.SortKey(port.Name) select new Row(device, port, Paths.Ports[port.Id], entered.Find(p => p.InterfaceId == port.Id)?.Id)];
        Devices = [.. all.Devices.Values.Where(d => d is { Status: not DeviceStatus.Retired, IsTransient: false }).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
        Choices = [.. Devices.Where(d => d.Kind is DeviceKind.Switch).Select(d => (d, d.Interfaces.Where(i => i.Kind == InterfaceKind.Physical && !entered.Exists(p => p.InterfaceId == i.Id)).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal).ToList())).Where(c => c.Item2.Count > 0)];
    }

    public Task<IActionResult> OnPostNexusAsync(Guid device, CancellationToken ct) => AddAsync(device, null, true, ct);
    public Task<IActionResult> OnPostAdminAsync(Guid device, CancellationToken ct) => AddAsync(device, null, false, ct);

    public async Task<IActionResult> OnPostPortAsync(Guid port, CancellationToken ct) =>
        await db.Interfaces.AsNoTracking().FirstOrDefaultAsync(i => i.Id == port, ct) is { } item ? await AddAsync(item.DeviceId, item, false, ct) : NotFound();

    public async Task<IActionResult> OnPostRemoveAsync(Guid id, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageProtection))
            return Forbid();
        if (await db.Protections.FirstOrDefaultAsync(p => p.Id == id, ct) is not { } protection)
            return NotFound();
        db.Protections.Remove(protection);
        db.Record(User, "protection.removed", await DescribeAsync(protection, ct), new { protection.IsNexus }, null);
        await db.SaveChangesAsync(ct);
        return Redirect("/protection");
    }

    private async Task<IActionResult> AddAsync(Guid deviceId, NetworkInterface? port, bool isNexus, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageProtection))
            return Forbid();
        if (!await db.Devices.AnyAsync(d => d.Id == deviceId, ct))
            return NotFound();
        if (await db.Protections.AnyAsync(p => p.DeviceId == deviceId && p.InterfaceId == (port == null ? null : port.Id) && p.IsNexus == isNexus, ct))
            return Redirect("/protection");
        if (isNexus)
            db.Protections.RemoveRange(await db.Protections.Where(p => p.IsNexus).ToListAsync(ct)); // it runs in one place
        var protection = new Domain.Protection { DeviceId = deviceId, InterfaceId = port?.Id, IsNexus = isNexus };
        db.Protections.Add(protection);
        db.Record(User, "protection.added", await DescribeAsync(protection, ct), null, new { protection.IsNexus });
        await db.SaveChangesAsync(ct);
        return Redirect("/protection");
    }

    private async Task<string> DescribeAsync(Domain.Protection protection, CancellationToken ct)
    {
        var device = (await db.Devices.AsNoTracking().SingleAsync(d => d.Id == protection.DeviceId, ct)).Name;
        return protection.InterfaceId is { } port ? $"{device}: {(await db.Interfaces.AsNoTracking().SingleAsync(i => i.Id == port, ct)).Name}" : device;
    }
}
