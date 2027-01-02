namespace Sockless.Nexus.Domain;

/// <summary>In which order to shut down everything, as far as Nexus knows what needs what.</summary>
public static class ShutdownOrder
{
    /// <summary>Something that a person shuts down, and that doesn't like to lose its power.</summary>
    public static bool IsShutDown(DeviceKind kind) => kind is DeviceKind.VirtualMachine or DeviceKind.Container or DeviceKind.Server or DeviceKind.Computer or DeviceKind.Storage or DeviceKind.Router;

    /// <summary>
    /// What runs on something goes before it. Storage goes after the machines that may use it, and routers last, because people need the
    /// network to shut down the rest. So a machine with the router on it goes even later.
    /// </summary>
    /// <returns>What can go at the same time, the first first.</returns>
    public static List<List<Device>> Of(IReadOnlyCollection<Device> devices)
    {
        var guests = devices.ToLookup(d => d.HostId);
        return [.. devices.Where(d => IsShutDown(d.Kind)).GroupBy(d => Place(d, [])).OrderBy(g => g.Key.Turn).ThenBy(g => g.Key.Height)
            .Select(g => g.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList())];

        // Entered by people, so they can say that two machines run on each other.
        (int Turn, int Height) Place(Device device, HashSet<Guid> above)
        {
            var turn = device.Kind switch { DeviceKind.Router => 3, DeviceKind.Storage => 2, _ => device.IsVirtual ? 0 : 1 };
            if (!above.Add(device.Id))
                return (turn, 0);
            var on = guests[device.Id].Where(g => !above.Contains(g.Id)).Select(g => Place(g, [.. above])).ToList();
            return on.Count == 0 ? (turn, 0) : (Math.Max(turn, on.Max(g => g.Turn)), on.Max(g => g.Height) + 1);
        }
    }
}
