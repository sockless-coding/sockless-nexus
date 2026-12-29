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
