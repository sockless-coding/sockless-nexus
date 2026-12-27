using System.Net;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>What may not be changed, because Nexus or an Admin could lose the way to it, and who feels a change.</summary>
public static class ChangeRules
{
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(2);

    /// <returns>What is affected, for the preview.</returns>
    /// <exception cref="ChangeRefusedException" />
    public static List<string> Check(ChangeRequest request, Device device, Source source, CollectionRun? last, TopologyReader.Result all, ProtectedPaths paths, DateTimeOffset now) => request switch
    {
        PortChange change => CheckPort(change, device, source, last, all, paths, now),
        SetReservation change => CheckReservation(change, device, paths),
    };

    private static List<string> CheckPort(PortChange change, Device device, Source source, CollectionRun? last, TopologyReader.Result all, ProtectedPaths paths, DateTimeOffset now)
    {
        if (device.Interfaces.Find(i => i.Name == change.Port && i.SourceId == source.Id) is not { Kind: InterfaceKind.Physical } port)
            throw new ChangeRefusedException($"{source.Name} doesn't know a port {change.Port} on {device.Name}.");
        var affected = all.Topology.On(device.Id, port.Id).Select(c => $"{change.Port}: {all.Devices[c.OtherEnd(device.Id).DeviceId].Name} is {(c.IsDirect ? "connected" : "somewhere behind it")}.").ToList();
        if (all.Topology.UnknownNeighbours.TryGetValue(port.Id, out var unknown))
            affected.Add($"{change.Port}: something that calls itself {unknown} is connected.");
        if (affected.Count == 0)
            affected.Add(port.IsUp == true ? $"{change.Port}: something is connected, but Nexus doesn't know what." : $"{change.Port}: nothing is known to be connected.");
        if (!change.IsRisky)
            return affected;

        if (paths.Ports.TryGetValue(port.Id, out var reasons))
            throw new ChangeRefusedException($"{change.Port} is protected. {string.Join(". ", reasons)}.");
        // As long as part of the way is unknown, any port could be on it.
        if (paths.Gaps.Count > 0)
            throw new ChangeRefusedException($"Nexus doesn't know well enough which ports must stay as they are. {string.Join(" ", paths.Gaps)} See Protected paths.");
        if (last is null or { Outcome: RunOutcome.Failed } || last.EndedAt < now - Fresh)
            throw new ChangeRefusedException($"What Nexus knows about {device.Name} is too old to say which ports must stay as they are. Collect from {source.Name} first.");
        return affected;
    }

    private static List<string> CheckReservation(SetReservation change, Device device, ProtectedPaths paths)
    {
        var mac = MacAddress.Parse(change.Mac);
        if (mac is null || !device.Interfaces.Exists(i => mac.Equals(i.Mac)))
            throw new ChangeRefusedException($"{device.Name} doesn't have this MAC address.");
        var keeps = change.Value is not null && IPAddress.TryParse(change.Value.Ip, out var ip) && device.Interfaces.Exists(i => mac.Equals(i.Mac) && i.Addresses.Exists(a => a.Ip.Equals(ip)));
        if (keeps)
            return [$"{device.Name} keeps its address."];
        if (!paths.KnowsNexus)
            throw new ChangeRefusedException("It is not known where Nexus runs, so this could be its own address. Enter it under Protected paths.");
        if (paths.Devices.TryGetValue(device.Id, out var reason))
            throw new ChangeRefusedException($"{device.Name} is protected: {reason} Its address can't be changed from here.");
        return [change.Value is null ? $"{device.Name} may get another address when it asks for one again." : $"{device.Name} moves to {change.Value.Ip} when it asks for an address again. Until then it keeps the one it has."];
    }

    public static string Describe(this ChangeRequest request, Device device) => request switch
    {
        SetReservation { Value: { } value } => $"Reserve {value.Ip} for {device.Name}",
        SetReservation => $"Remove the reservation of {device.Name}",
        SetPortDescription change => $"Change the description of {change.Port}",
        SetPortEnabled change => $"Turn {(change.Enabled ? "on" : "off")} {change.Port}",
        SetPortVlans change => $"Change the VLANs of {change.Port}",
    };
}
