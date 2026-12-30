using System.Net;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>What may not be changed, because Nexus or an Admin could lose the way to it, and who feels a change.</summary>
public static class ChangeRules
{
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(2);

    /// <exception cref="ChangeRefusedException" />
    public static async Task CheckAccountAsync(NexusDbContext db, NexusOptions options, ClaimsPrincipal user, CancellationToken ct)
    {
        var name = user.Identity!.Name;
        if (!user.Can(Capabilities.ChangeDevices) || await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserName == name, ct) is not { } account)
            throw new ChangeRefusedException("You may not change devices.");
        if (account.IsExternal)
            throw new ChangeRefusedException("Use a local Admin account to change devices. Nexus can't check the password and second step of an account from your provider.");
        if (options.ChangesNeedTwoFactor && !account.TwoFactorEnabled)
            throw new ChangeRefusedException("Turn on two-factor sign-in for your account first. Whoever changes devices needs it.");
    }

    /// <returns>What is affected, for the preview.</returns>
    /// <exception cref="ChangeRefusedException" />
    public static List<string> Check(ChangeRequest request, Device device, Source source, CollectionRun? last, TopologyReader.Result all, ProtectedPaths paths, bool isUndo, DateTimeOffset now) => request switch
    {
        PortChange change => CheckPort(change, device, source, last, all, paths, now),
        RestartAccessPoint => CheckRestart(device, source, last, all, paths, now),
        GuestChange change => CheckGuest(change, device, source, last, all, paths, now),
        SetVlan change => CheckVlan(change, device, paths, isUndo),
        SetReservation change => CheckReservation(change, device, paths),
        SwitchPower => [], // see CheckSwitch
        SetMachinePower change => CheckMachine(change, device, source, last, all, paths, now),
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

        if (paths.Ports.TryGetValue(port.Id, out var reasons) && !(change is PowerCyclePort && paths.LeadsOnlyToAccessPoint(port.Id)))
            throw new ChangeRefusedException($"{change.Port} is protected. {string.Join(". ", reasons)}.");
        // As long as part of the way is unknown, any port could be on it.
        if (paths.Gaps.Count > 0)
            throw new ChangeRefusedException($"Nexus doesn't know well enough which ports must stay as they are. {string.Join(" ", paths.Gaps)} See Protected paths.");
        CheckAge(source, last, now);
        return affected;
    }

    private static void CheckAge(Source source, CollectionRun? last, DateTimeOffset now)
    {
        if (last is null or { Outcome: RunOutcome.Failed } || last.EndedAt < now - Fresh)
            throw new ChangeRefusedException($"What Nexus knows is too old to say what must stay as it is. Collect from {source.Name} first.");
    }

    /// <summary>Its own way doesn't matter, because it comes back by itself. What hangs behind it does.</summary>
    private static List<string> CheckRestart(Device device, Source source, CollectionRun? last, TopologyReader.Result all, ProtectedPaths paths, DateTimeOffset now)
    {
        if (device.Kind != DeviceKind.AccessPoint)
            throw new ChangeRefusedException($"{device.Name} is not an access point.");
        CheckBetween(device, paths);
        CheckAge(source, last, now);
        var on = all.Topology.Of(device.Id).Where(c => c.Uplink.DeviceId == device.Id).Select(c => all.Devices[c.Device.DeviceId].Name).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        return [on.Count == 0 ? "No device is known to be connected to it." : $"These lose their connection for a few minutes, or go to another access point: {string.Join(", ", on)}."];
    }

    private static List<string> CheckGuest(GuestChange change, Device device, Source source, CollectionRun? last, TopologyReader.Result all, ProtectedPaths paths, DateTimeOffset now)
    {
        if (change is not SetGuestPower { Running: false })
            return ["Nobody loses a connection."];
        CheckAge(source, last, now);
        return CheckStop(device, all, paths);
    }

    private static List<string> CheckMachine(SetMachinePower change, Device device, Source source, CollectionRun? last, TopologyReader.Result all, ProtectedPaths paths, DateTimeOffset now)
    {
        if (change.To == MachinePower.On)
            return [$"{device.Name}, and whatever starts with it."];
        CheckAge(source, last, now);
        return CheckStop(device, all, paths);
    }

    /// <summary>A machine that goes off, or restarts, takes with it what runs in it.</summary>
    /// <exception cref="ChangeRefusedException">Nexus or an Admin needs it.</exception>
    public static List<string> CheckStop(Device device, TopologyReader.Result all, ProtectedPaths paths)
    {
        foreach (var (id, reason) in paths.Devices)
        {
            if (paths.AnswerWhenOff.Contains(id))
                continue;
            // Also when it is a container inside of this machine.
            var at = all.Devices.GetValueOrDefault(id);
            for (var i = 0; i < 10 && at is not null && at.Id != device.Id; i++)
                at = at.HostId is { } host ? all.Devices.GetValueOrDefault(host) : null;
            if (at is not null)
                throw new ChangeRefusedException($"{device.Name} is protected: {reason}{(id == device.Id ? "" : $" That is about {all.Devices[id].Name}, which runs in it.")}");
        }
        CheckBetween(device, paths);
        var inside = all.Devices.Values.Where(d => d.HostId == device.Id).Select(d => d.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        return [$"{device.Name} and everything that uses it.", .. inside.Select(name => $"{name} runs in it and stops too.")];
    }

    private static void CheckBetween(Device device, ProtectedPaths paths)
    {
        if (!paths.KnowsNexus)
            throw new ChangeRefusedException("It is not known where Nexus runs, so it could depend on this. Enter it under Protected paths.");
        if (paths.Between.TryGetValue(device.Id, out var way))
            throw new ChangeRefusedException($"{device.Name} is protected: it is {way}.");
        if (paths.UnknownWays.Count > 0)
            throw new ChangeRefusedException($"{device.Name} could be on the way to something that Nexus needs. {string.Join(" ", paths.UnknownWays)} See Protected paths.");
    }

    private static List<string> CheckVlan(SetVlan change, Device device, ProtectedPaths paths, bool isUndo)
    {
        if (change.Name is not null)
            return ["Nobody yet. A VLAN does nothing until ports or wireless networks use it."];
        if (!isUndo)
            throw new ChangeRefusedException("Nexus only removes a VLAN that it added itself.");
        if (paths.Vlans.TryGetValue(change.Id, out var reasons))
            throw new ChangeRefusedException($"VLAN {change.Id} is protected. {string.Join(". ", reasons)}.");
        return [$"Whatever uses VLAN {change.Id} on {device.Name}. When something there still does, it is refused."];
    }

    /// <summary>
    /// Whether something hangs on it that isn't a lamp or the like. Then it can't be switched with one press, also when nobody marked it.
    /// </summary>
    public static bool NeedsConfirmation(SwitchLink link, OutageReader.Result read) =>
        link.IsImportant || new Cabling(read.Network.Devices, read.Cables).Supplies(link.DeviceId).Any(c => read.Network.Devices.GetValueOrDefault(c.FromId)?.IsSmartHome != true);

    /// <summary>What loses its power, for the preview.</summary>
    /// <exception cref="ChangeRefusedException">Nexus or an Admin needs it.</exception>
    public static List<string> CheckSwitch(SwitchPower change, Device device, OutageReader.Result read, ProtectedPaths paths)
    {
        if (change.On)
            return [$"{device.Name} and what gets its power from it."];
        var outage = read.Without(device);
        var gone = read.Network.Devices.Values.Where(d => d.Id != device.Id && outage.IsGone(d.Id)).ToList();
        if (gone.Count == 0)
            return [$"{device.Name}. Nexus doesn't know of anything that gets its power from it. If there is something, enter its power cable first."];
        if (!paths.KnowsNexus)
            throw new ChangeRefusedException("It is not known where Nexus runs, so it could depend on this. Enter it under Protected paths.");
        foreach (var other in gone)
            if (paths.Devices.TryGetValue(other.Id, out var reason))
                throw new ChangeRefusedException($"{device.Name} is protected, because {other.Name} depends on it: {reason}");
            else if (paths.Between.TryGetValue(other.Id, out var way))
                throw new ChangeRefusedException($"{device.Name} is protected, because {other.Name} depends on it, and that is {way}.");
        if (paths.UnknownWays.Count > 0 && gone.Exists(d => d.Kind is DeviceKind.Router or DeviceKind.Switch or DeviceKind.AccessPoint))
            throw new ChangeRefusedException($"What depends on {device.Name} could be on the way to something that Nexus needs. {string.Join(" ", paths.UnknownWays)} See Protected paths.");
        return [$"{device.Name} and what gets its power from it.", .. OutageLines.Stop(device, read, isShort: false)];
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
        PowerCyclePort change => $"Turn the power of {change.Port} off and on",
        RestartAccessPoint => $"Restart {device.Name}",
        SetVlan { Name: { } name } change => $"Add VLAN {change.Id}, {name}",
        SetVlan change => $"Remove VLAN {change.Id}",
        SetGuestPower change => $"{(change.Running ? "Start" : "Shut down")} {device.Name}",
        SetGuestName { Name: { } name } => $"Rename {device.Name} to {name}",
        SetGuestName => $"Remove the name of {device.Name}",
        SetGuestTags => $"Change the tags of {device.Name}",
        SetMachinePower { To: MachinePower.On } => $"Turn on {device.Name}",
        SetMachinePower { To: MachinePower.Off } => $"Cut the power of {device.Name}",
        SetMachinePower => $"Reset {device.Name}",
        SwitchPower change => $"Turn {(change.On ? "on" : "off")} {device.Name}{(change.Part is null ? "" : $", {change.Part}")}",
    };
}
