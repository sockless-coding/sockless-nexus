using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Outages;

/// <summary>What else is gone when one device goes down, and in which order to shut it down. Only looks.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowOutageModel(NexusDbContext db, TopologyReader topology, ExposureReader exposures) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }

    public Device Device { get; private set; } = null!;
    public Outage Outage { get; private set; } = null!;

    /// <summary>Sites that lead to something that is gone.</summary>
    public List<ExposureReader.Entry> Sites { get; private set; } = [];
    public List<(Device Device, ContainerFact Container)> Containers { get; private set; } = [];

    /// <summary>What to shut down before, in groups. Only when there is an order to it.</summary>
    public List<List<Device>> Order { get; private set; } = [];

    /// <summary>What says that it is plugged in here, but isn't a known device.</summary>
    public List<string> Strangers { get; private set; } = [];
    public bool KnowsPower { get; private set; }
    public bool TakesNexus { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var read = await topology.ReadAsync(ct);
        if (!read.Devices.TryGetValue(Id, out var device) || device.Status == DeviceStatus.Retired)
            return NotFound();
        Device = device;
        var cables = await db.Cables.AsNoTracking().Where(c => c.Kind == CableKind.Power || c.FromInterfaceId != null || c.ToInterfaceId != null).ToListAsync(ct);
        KnowsPower = cables.Exists(c => c.Kind == CableKind.Power);
        var stopped = read.Records.Where(r => r is { MissingSince: null, Facts.IsRunning: false }).Select(r => r.DeviceId!.Value).ToHashSet();
        Outage = new(device, read.Devices.Values, read.Topology, cables, stopped);

        var off = Outage.Off.Select(l => l.Device.Id).Append(Id).ToHashSet();
        var published = await exposures.ReadAsync(read.Devices.Values, ct);
        Sites = [.. published.Sites.Where(s => s.Facts.IsEnabled).SelectMany(published.Entries).Where(e => e.Destination?.Device is { } to && Outage.IsGone(to.Id))];
        Containers = [.. from host in published.Hosts
                         where host.MissingSince is null
                         let runsOn = published.Exposures.DeviceOf(host)?.Device
                         where runsOn is not null && off.Contains(runsOn.Id)
                         from container in host.Facts.Containers
                         where container.IsRunning
                         orderby runsOn.Name, container.Name
                         select (runsOn, container)];
        Order = [.. Outage.Off.Select(l => (l.Device, l.Step)).Append((Device: device, Step: 0)).Where(x => IsShutDown(x.Device.Kind)).GroupBy(x => x.Step).OrderByDescending(g => g.Key).Select(g => g.Select(x => x.Device).ToList())];
        Strangers = [.. read.Topology.UnknownNeighbours.Where(n => device.Interfaces.Exists(i => i.Id == n.Key)).Select(n => $"{n.Value} on {device.Interfaces.Find(i => i.Id == n.Key)!.Name}").Order(StringComparer.CurrentCultureIgnoreCase)];
        var nexus = await db.Protections.AsNoTracking().Where(p => p.IsNexus).Select(p => p.DeviceId).ToListAsync(ct);
        TakesNexus = nexus.Exists(Outage.IsGone);
        return Page();
    }

    /// <summary>Something that a person shuts down, and that doesn't like to lose its power.</summary>
    private static bool IsShutDown(DeviceKind kind) => kind is DeviceKind.VirtualMachine or DeviceKind.Container or DeviceKind.Server or DeviceKind.Computer or DeviceKind.Storage or DeviceKind.Router;

    public static string Why(Loss loss) => loss.Kind switch
    {
        LossKind.Host => "Runs on",
        LossKind.Power => "Gets its power from",
        LossKind.PowerOverNetwork => "Gets its power over the network cable from",
        _ => "Only reaches the network through",
    };
}
