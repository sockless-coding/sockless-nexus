using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Outages;

/// <summary>What else is gone when one device goes down, and in which order to shut it down. Only looks.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowOutageModel(OutageReader reader) : PageModel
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

    /// <summary>How many seconds each UPS lasts, by its own estimate.</summary>
    private Dictionary<Guid, int> _runtimes = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var read = await reader.ReadAsync(ct);
        if (!read.Network.Devices.TryGetValue(Id, out var device) || device.Status == DeviceStatus.Retired)
            return NotFound();
        Device = device;
        KnowsPower = read.KnowsPower;
        Outage = read.Without(device);
        Sites = [.. read.SitesOf(Outage)];
        TakesNexus = read.TakesNexus(Outage);
        _runtimes = read.Network.Records.Where(r => r is { MissingSince: null, DeviceId: not null, Facts.Ups.RuntimeSeconds: not null }).GroupBy(r => r.DeviceId!.Value).ToDictionary(g => g.Key, g => g.MaxBy(r => r.LastSeenAt)!.Facts.Ups!.RuntimeSeconds!.Value);

        var off = Outage.Off.Select(l => l.Device.Id).Append(Id).ToHashSet();
        Containers = [.. from host in read.Published.Hosts
                         where host.MissingSince is null
                         let runsOn = read.Published.Exposures.DeviceOf(host)?.Device
                         where runsOn is not null && off.Contains(runsOn.Id)
                         from container in host.Facts.Containers
                         where container.IsRunning
                         orderby runsOn.Name, container.Name
                         select (runsOn, container)];
        Order = [.. Outage.Off.Select(l => (l.Device, l.Step)).Append((Device: device, Step: 0)).Where(x => IsShutDown(x.Device.Kind)).GroupBy(x => x.Step).OrderByDescending(g => g.Key).Select(g => g.Select(x => x.Device).ToList())];
        Strangers = [.. read.Network.Topology.UnknownNeighbours.Where(n => device.Interfaces.Exists(i => i.Id == n.Key)).Select(n => $"{n.Value} on {device.Interfaces.Find(i => i.Id == n.Key)!.Name}").Order(StringComparer.CurrentCultureIgnoreCase)];
        return Page();
    }

    /// <summary>Something that a person shuts down, and that doesn't like to lose its power.</summary>
    private static bool IsShutDown(DeviceKind kind) => kind is DeviceKind.VirtualMachine or DeviceKind.Container or DeviceKind.Server or DeviceKind.Computer or DeviceKind.Storage or DeviceKind.Router;

    /// <summary>With how long that takes, when every UPS behind it says so. The one that lasts longest decides.</summary>
    public string AfterBattery(Loss loss)
    {
        if (!loss.AfterBattery)
            return "";
        var left = loss.Batteries.Select(id => _runtimes.TryGetValue(id, out var seconds) ? seconds : (int?)null).ToList();
        return $", when the battery of the UPS is empty{(left.Contains(null) ? "" : $", which takes about {Labels.Lasts(left.Max()!.Value)} at its present load")}";
    }

    public static string Why(Loss loss) => loss.Kind switch
    {
        LossKind.Host => "Runs on",
        LossKind.Power => "Gets its power from",
        LossKind.PowerOverNetwork => "Gets its power over the network cable from",
        _ => "Only reaches the network through",
    };
}
