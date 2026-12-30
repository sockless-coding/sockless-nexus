using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>For a preview: what else stops, further away than what is on the port or in the machine itself.</summary>
public static class OutageLines
{
    private const int Shown = 10;

    public static List<string> For(ChangeRequest request, Device device, Source source, OutageReader.Result read)
    {
        return request switch
        {
            SetGuestPower { Running: false } => Stop(device, read, isShort: false),
            SetMachinePower { To: MachinePower.Off } => Stop(device, read, isShort: false),
            SetMachinePower { To: MachinePower.Reset } => Stop(device, read, isShort: true),
            RestartAccessPoint => Stop(device, read, isShort: true),
            SetPortEnabled { Enabled: false } change => Port(change.Port, isShort: false),
            PowerCyclePort change => Port(change.Port, isShort: true),
            _ => [],
        };

        List<string> Port(string name, bool isShort) => device.Interfaces.Find(i => i.Name == name && i.SourceId == source.Id) is { } port ? Describe(read.Without(device, port.Id), [], read, isShort) : [];
    }

    /// <param name="isShort">It comes back by itself.</param>
    public static List<string> Stop(Device device, OutageReader.Result read, bool isShort)
    {
        // The preview names these already.
        var named = read.Network.Devices.Values.Where(d => d.HostId == device.Id).Select(d => d.Id)
            .Concat(read.Network.Topology.Of(device.Id).Where(c => c.Uplink.DeviceId == device.Id && device.Kind == DeviceKind.AccessPoint).Select(c => c.Device.DeviceId)).ToHashSet();
        return Describe(read.Without(device), named, read, isShort);
    }

    private static List<string> Describe(Outage outage, HashSet<Guid> named, OutageReader.Result read, bool isShort)
    {
        var until = isShort ? " until it is back" : "";
        List<string> lines = [];
        Add("Off", outage.Off.Select(l => l.Device).Where(d => !named.Contains(d.Id)).Select(d => d.Name));
        Add("Without network", outage.CutOff.Select(l => l.Device).Where(d => !named.Contains(d.Id)).Select(d => d.Name));
        Add("Sites that stop", read.SitesOf(outage).Select(e => e.Site).DistinctBy(s => s.Id).Select(s => s.Facts.Address));
        return lines;

        void Add(string what, IEnumerable<string> names)
        {
            var all = names.ToList();
            if (all.Count > 0)
                lines.Add($"{what}{until}: {string.Join(", ", all.Take(Shown))}{(all.Count > Shown ? $" and {all.Count - Shown} more" : "")}.");
        }
    }
}
