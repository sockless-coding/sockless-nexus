using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Outages;

/// <summary>The devices that others need, the ones that take the most with them first.</summary>
[Authorize(Capabilities.View)]
public sealed class ListWeakPointsModel(OutageReader reader) : PageModel
{
    public sealed record Row(Device Device, int Off, int CutOff, int Sites, bool TakesRouter, bool TakesNexus);

    public List<Row> Rows { get; private set; } = [];
    public bool KnowsPower { get; private set; }

    /// <summary>In use, without a known place in the network.</summary>
    public int Unplaced { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var read = await reader.ReadAsync(ct);
        KnowsPower = read.KnowsPower;
        var needed = Outage.Needed(read.Network.Devices.Values, read.Network.Topology, read.Cables);
        foreach (var device in read.Network.Devices.Values.Where(d => d is { Status: DeviceStatus.Active, IsTransient: false } && needed.Contains(d.Id) && !read.Stopped.Contains(d.Id)))
        {
            ct.ThrowIfCancellationRequested();
            var outage = read.Without(device);
            var row = new Row(device, outage.Off.Count, outage.CutOff.Count, read.SitesOf(outage).Select(e => e.Site.Id).Distinct().Count(), outage.Routers.Count > 0, read.TakesNexus(outage));
            if (row.Off + row.CutOff > 0 || row.TakesRouter)
                Rows.Add(row);
        }
        Rows = [.. Rows.OrderByDescending(r => r.TakesRouter).ThenByDescending(r => r.Off + r.CutOff).ThenByDescending(r => r.Sites).ThenBy(r => r.Device.Name, StringComparer.CurrentCultureIgnoreCase)];
        Unplaced = read.Network.Devices.Values.Count(d => d is { Status: DeviceStatus.Active, IsTransient: false, HostId: null } && !Cabling.IsPassive(d.Kind) && d.Kind != DeviceKind.PowerStrip && !read.Stopped.Contains(d.Id) && !read.Network.Topology.Of(d.Id).Any());
    }
}
