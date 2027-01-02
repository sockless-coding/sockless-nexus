using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Loads what is needed to say what stops without a device.</summary>
public sealed class OutageReader(NexusDbContext db, TopologyReader topology, ExposureReader exposures)
{
    /// <param name="Stopped">Virtual machines that are shut down already.</param>
    /// <param name="Nexus">Where Nexus itself runs, when an Admin said so.</param>
    /// <param name="Sites">What is published, with the device behind it.</param>
    public sealed record Result(TopologyReader.Result Network, List<Cable> Cables, HashSet<Guid> Stopped, List<Guid> Nexus, ExposureReader.Result Published, List<ExposureReader.Entry> Sites)
    {
        public bool KnowsPower => Cables.Exists(c => c.Kind == CableKind.Power);
        public Outage Without(Device device, Guid? port = null) => new(device, Network.Devices.Values, Network.Topology, Cables, Stopped, port);
        public IEnumerable<ExposureReader.Entry> SitesOf(Outage outage) => Sites.Where(e => outage.IsGone(e.Destination!.Device!.Id));
        public bool TakesNexus(Outage outage) => Nexus.Exists(outage.IsGone);

        /// <summary>In use, without a known place in the network. What they need isn't counted.</summary>
        public int Unplaced => Network.Devices.Values.Count(d => d is { Status: DeviceStatus.Active, IsTransient: false, HostId: null } && !Cabling.NeedsNoNetwork(d.Kind) && !Stopped.Contains(d.Id) && !Network.Topology.Of(d.Id).Any());

        /// <summary>The devices that others need: those that take a router first, then those that take the most.</summary>
        public List<WeakPoint> WeakPoints(CancellationToken ct)
        {
            List<WeakPoint> found = [];
            var needed = Outage.Needed(Network.Devices.Values, Network.Topology, Cables);
            foreach (var device in Network.Devices.Values.Where(d => d is { Status: DeviceStatus.Active, IsTransient: false } && needed.Contains(d.Id) && !Stopped.Contains(d.Id)))
            {
                ct.ThrowIfCancellationRequested();
                var outage = Without(device);
                if (outage.Off.Count + outage.CutOff.Count > 0 || outage.Routers.Count > 0)
                    found.Add(new(device, outage, SitesOf(outage).Select(e => e.Site.Id).Distinct().Count(), TakesNexus(outage)));
            }
            return [.. found.OrderByDescending(w => w.TakesRouter).ThenByDescending(w => w.Outage.Off.Count + w.Outage.CutOff.Count).ThenByDescending(w => w.Sites).ThenBy(w => w.Device.Name, StringComparer.CurrentCultureIgnoreCase)];
        }
    }

    /// <param name="Sites">How many sites stop.</param>
    public sealed record WeakPoint(Device Device, Outage Outage, int Sites, bool TakesNexus)
    {
        public bool TakesRouter => Outage.Routers.Count > 0;
    }

    public async Task<Result> ReadAsync(CancellationToken ct)
    {
        var read = await topology.ReadAsync(ct);
        var published = await exposures.ReadAsync(read.Devices.Values, ct);
        return new(read, await db.Cables.AsNoTracking().ToListAsync(ct),
            [.. read.Records.Where(r => r is { MissingSince: null, Facts.IsRunning: false }).Select(r => r.DeviceId!.Value)],
            await db.Protections.AsNoTracking().Where(p => p.IsNexus).Select(p => p.DeviceId).ToListAsync(ct),
            published, [.. published.Sites.Where(s => s.Facts.IsEnabled).SelectMany(published.Entries).Where(e => e.Destination?.Device is not null)]);
    }
}
