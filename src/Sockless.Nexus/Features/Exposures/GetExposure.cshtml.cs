using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Exposures;

/// <summary>One site, with the whole way from a visitor to what answers.</summary>
[Authorize(Capabilities.View)]
public sealed class GetExposureModel(NexusDbContext db, ExposureReader reader, TopologyReader topology) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }

    public Site Site { get; private set; } = null!;
    public Source Source { get; private set; } = null!;
    public List<ExposureReader.Entry> Entries { get; private set; } = [];
    private TopologyReader.Result _topology = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        _topology = await topology.ReadAsync(ct);
        var read = await reader.ReadAsync(_topology.Devices.Values, ct);
        if (read.Sites.Find(s => s.Id == Id) is not { } site)
            return NotFound();
        Site = site;
        Source = await db.Sources.AsNoTracking().SingleAsync(s => s.Id == site.SourceId, ct);
        Entries = read.Entries(site);
        return Page();
    }

    /// <summary>The machines that a device runs on, the nearest first.</summary>
    public IEnumerable<Device> Below(Device device)
    {
        for (var i = 0; i < 10 && device.HostId is { } id && _topology.Devices.TryGetValue(id, out var host); i++)
            yield return device = host;
    }

    /// <summary>What the device is plugged into, up to the router. Null when that isn't known.</summary>
    public List<(Device Device, string? Port)>? Cabling(Device device)
    {
        var at = _topology.Topology.HostOf(device.Id);
        if (_topology.Topology.Root is not { } root || _topology.Topology.Path(at, root) is not { Count: > 0 } path)
            return null;
        List<(Device, string?)> way = [];
        foreach (var connection in path)
        {
            var next = connection.OtherEnd(at);
            var there = _topology.Devices[at = next.DeviceId];
            way.Add((there, connection.IsWireless ? "wireless" : there.Interfaces.Find(i => i.Id == next.InterfaceId)?.Name));
        }
        return way;
    }
}
