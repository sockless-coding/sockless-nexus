using System.Net.NetworkInformation;

namespace Sockless.Nexus.Domain;

/// <summary>How a device can be recognised, from everything that is known about it.</summary>
public sealed class Identity
{
    public Guid DeviceId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public HashSet<Guid> SystemIds { get; } = [];
    public HashSet<Serial> Serials { get; } = [];
    public HashSet<PhysicalAddress> GoodMacs { get; } = [];
    public HashSet<PhysicalAddress> WeakMacs { get; } = [];

    /// <summary>Sources that know it as a whole and still see it.</summary>
    public HashSet<Guid> WholeIn { get; } = [];

    /// <summary>Only network addresses were seen, and no person touched it. It may become part of a device that is known to have them.</summary>
    public bool IsSighting { get; set; }

    /// <summary>Only known by an address that phones make up.</summary>
    public bool IsTransient => IsSighting && GoodMacs.Count == 0 && SystemIds.Count == 0 && Serials.Count == 0;

    public static Identity Of(Device device, IEnumerable<SourceRecord> records)
    {
        var identity = new Identity { DeviceId = device.Id, CreatedAt = device.CreatedAt };
        var sighting = !device.IsTouched;
        foreach (var record in records)
        {
            identity.Add(record.Facts);
            if (record is { Facts.IsWhole: true, MissingSince: null })
                identity.WholeIn.Add(record.SourceId);
            sighting &= !record.Facts.IsWhole && !record.Pinned;
        }
        if (Serial.From(device.Entered.Manufacturer ?? device.Discovered.Manufacturer, device.Entered.SerialNumber) is { } serial)
            identity.Serials.Add(serial);
        foreach (var item in device.Interfaces.Where(i => i is { SourceId: null, Mac: not null } && !MacAddress.IsShared(i.Mac)))
        {
            identity.GoodMacs.Add(item.Mac!); // a person said so
            sighting = false;
        }
        identity.WeakMacs.ExceptWith(identity.GoodMacs);
        identity.IsSighting = sighting;
        return identity;
    }

    public static Identity Of(DeviceFact fact)
    {
        var identity = new Identity { IsSighting = !fact.IsWhole };
        identity.Add(fact);
        return identity;
    }

    private void Add(DeviceFact fact)
    {
        if (fact.SystemId is { } id && IsReal(id))
            SystemIds.Add(id);
        if (Serial.From(fact.Manufacturer, fact.SerialNumber) is { } serial)
            Serials.Add(serial);
        foreach (var item in fact.Interfaces)
            if (item.Mac is { } mac && !MacAddress.IsShared(mac))
                (item.MacIsAssigned || !MacAddress.IsLocal(mac) ? GoodMacs : WeakMacs).Add(mac);
        WeakMacs.ExceptWith(GoodMacs);
    }

    /// <summary>Boards without an id of their own report all zeros, all F, or a counting pattern.</summary>
    private static bool IsReal(Guid id) => id.ToString("N") is var text && text.Distinct().Count() > 2 && text != "03000200040005000006000700080009";

    public bool SharesStrongKey(Identity other) => SystemIds.Overlaps(other.SystemIds) || Serials.Any(a => other.Serials.Any(a.Matches));

    /// <summary>Both have a key of the same sort, and none in common.</summary>
    public bool Contradicts(Identity other) => !SharesStrongKey(other)
        && ((SystemIds.Count > 0 && other.SystemIds.Count > 0) || (Serials.Count > 0 && other.Serials.Count > 0));

    /// <summary>An address counts when one of the two knows it is real, or when both know nothing better.</summary>
    public bool SharesMac(Identity other) => GoodMacs.Overlaps(other.GoodMacs) || GoodMacs.Overlaps(other.WeakMacs) || WeakMacs.Overlaps(other.GoodMacs)
        || (IsTransient && other.IsTransient && WeakMacs.Overlaps(other.WeakMacs));
}

/// <summary>A serial number means little without its manufacturer, but manufacturers are written in many ways.</summary>
public sealed record Serial(string Number, string? Maker)
{
    private static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "To Be Filled By O.E.M.", "Default string", "System Serial Number", "Not Specified", "Not Applicable", "None", "Unknown", "Empty", "123456789", "0123456789", "1234567890", "Chassis Serial Number",
    };

    public static Serial? From(string? manufacturer, string? number)
    {
        number = number?.Trim().ToUpperInvariant() ?? "";
        return number.Length < 4 || Fillers.Contains(number) || number.Where(char.IsLetterOrDigit).Distinct().Count() < 2 ? null
            : new(number, manufacturer?.Trim().Split(' ', ',', '-')[0].ToUpperInvariant() is { Length: > 0 } maker ? maker : null);
    }

    public bool Matches(Serial other) => Number == other.Number && (Maker is null || other.Maker is null || Maker == other.Maker);
}

public closed record class MatchResult;
public sealed record class SameDevice(Guid DeviceId) : MatchResult;
public sealed record class NewDevice : MatchResult;

/// <summary>A person has to decide.</summary>
public sealed record class Unclear(string Reason, List<Guid> Candidates) : MatchResult;

/// <summary>The rules for "is this the same device". Names and IP addresses never decide anything here.</summary>
public static class Matching
{
    public static MatchResult Match(DeviceFact fact, Guid sourceId, IReadOnlyCollection<Identity> devices)
    {
        var wanted = Identity.Of(fact);
        var strong = devices.Where(wanted.SharesStrongKey).ToList();
        if (strong.Count > 1)
            return new Unclear("Several devices have its serial number or system id.", Ids(strong));

        var found = strong.Count == 1 ? strong : [.. devices.Where(d => d.SharesMac(wanted) && !d.Contradicts(wanted))];
        if (found.Count > 1 && found.Where(d => !d.IsSighting).ToList() is var known)
            found = known.Count > 0 ? known : fact.IsWhole ? [found.MinBy(d => (d.CreatedAt, d.DeviceId))!] : found;
        return found switch
        {
            [] => new NewDevice(),
            [var one] when fact.IsWhole && one.WholeIn.Contains(sourceId) => new Unclear("The same source also lists another device with the same identity. It may be a copy.", Ids(found)),
            [var one] => new SameDevice(one.DeviceId),
            _ => new Unclear("Several devices have its MAC address.", Ids(found)),
        };
    }

    /// <summary>
    /// Sightings that belong to a device which is now known to have their addresses. Without this, the outcome would depend on which
    /// source came first.
    /// </summary>
    public static List<Guid> Absorbed(Identity device, IReadOnlyCollection<Identity> devices) =>
        device.IsSighting ? [] : [.. devices.Where(d => d.DeviceId != device.DeviceId && d.IsSighting && d.SharesMac(device) && !d.Contradicts(device)
            && !devices.Any(other => other.DeviceId != device.DeviceId && !other.IsSighting && other.SharesMac(d))).Select(d => d.DeviceId)];

    private static List<Guid> Ids(IEnumerable<Identity> devices) => [.. devices.Select(d => d.DeviceId)];
}
