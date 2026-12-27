namespace Sockless.Nexus.Domain;

/// <summary>Stored by name.</summary>
public enum EventKind { Found, Missing, Returned, Address, Software, Renamed, Moved, Changed, Problem, Solved }

/// <summary>Something that happened on the network. What people do in Nexus is in the audit log instead.</summary>
public sealed class HistoryEvent
{
    public static readonly TimeSpan Kept = TimeSpan.FromDays(365);

    public long Id { get; private set; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    public EventKind Kind { get; init; }

    /// <summary>Null for what is about the whole lab, or when the device was deleted.</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>Its name at that time.</summary>
    public string Subject { get; init; } = "";
    public string Text { get; init; } = "";
}

/// <summary>What the history compares before and after a source was read.</summary>
public sealed record DeviceState(DeviceStatus Status, string? Name, string? Software, Guid? HostId, List<string> Addresses)
{
    /// <summary>Only IPv4: many devices take a new IPv6 address every day.</summary>
    public static DeviceState Of(Device device) => new(device.Status, device.Discovered.Name, device.Discovered.Software, device.DiscoveredParentId,
        [.. device.Interfaces.SelectMany(i => i.Addresses).Where(a => a is { SourceId: not null, Ip.AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork }).Select(a => a.Ip.ToString()).Distinct().Order(StringComparer.Ordinal)]);

    /// <summary>
    /// Only what was replaced by something else. That a source stops or starts to say something is not an event, because it often only
    /// means that it couldn't be read well.
    /// </summary>
    public static IEnumerable<HistoryEvent> Compare(Device device, DeviceState before, DeviceState after, Func<Guid, string> name, DateTimeOffset at)
    {
        if (before.Status == DeviceStatus.Active && after.Status == DeviceStatus.Missing)
            yield return Event(EventKind.Missing, "No source sees it any more");
        if (before.Status == DeviceStatus.Missing && after.Status == DeviceStatus.Active)
            yield return Event(EventKind.Returned, "It is back");
        if (before.Name is not null && after.Name is not null && before.Name != after.Name)
            yield return Event(EventKind.Renamed, $"Its name changed from {before.Name} to {after.Name}");
        if (before.Software is not null && after.Software is not null && before.Software != after.Software)
            yield return Event(EventKind.Software, $"Its software changed from {before.Software} to {after.Software}");
        if (before.HostId is { } from && after.HostId is { } to && from != to)
            yield return Event(EventKind.Moved, $"It moved from {name(from)} to {name(to)}");
        var (gone, added) = (before.Addresses.Except(after.Addresses).ToList(), after.Addresses.Except(before.Addresses).ToList());
        if (!device.IsTransient && gone.Count > 0 && added.Count > 0)
            yield return Event(EventKind.Address, $"Its address changed from {Some(gone)} to {Some(added)}");

        HistoryEvent Event(EventKind kind, string text) => new() { At = at, Kind = kind, DeviceId = device.Id, Subject = device.Name, Text = text };
        static string Some(List<string> all) => string.Join(", ", all.Take(4)) + (all.Count > 4 ? $" and {all.Count - 4} more" : "");
    }
}
