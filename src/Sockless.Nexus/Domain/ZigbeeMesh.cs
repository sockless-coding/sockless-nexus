namespace Sockless.Nexus.Domain;

/// <summary>What the routers of a Zigbee network last said about who they hear. Only read when a person asks for it.</summary>
public sealed class ZigbeeMesh
{
    public Guid SourceId { get; init; }
    public ZigbeeMeshFact Facts { get; set; } = new([], [], []);

    /// <summary>When the answers came. Null when there never were any.</summary>
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>Why the last try failed. What was known before is kept.</summary>
    public string? Problem { get; set; }
    public DateTimeOffset TriedAt { get; set; }
}

/// <param name="Links">Who hears whom.</param>
/// <param name="Routers">Everything that was asked, with the coordinator.</param>
/// <param name="Silent">Those of them that didn't answer.</param>
public sealed record ZigbeeMeshFact(List<ZigbeeLinkFact> Links, List<string> Routers, List<string> Silent)
{
    /// <summary>
    /// The one that a device without a role in passing things on goes through. When it moved, the old one may still list it, so the
    /// strongest counts. Null for a router: those have several ways, and choose one each time.
    /// </summary>
    public ZigbeeLinkFact? WayOf(string device) => Routers.Contains(device) ? null : Links.Where(l => l.Device == device).OrderByDescending(l => l.IsChild).ThenByDescending(l => l.Signal).ThenBy(l => l.Router, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>The other routers that a router hears, the strongest first.</summary>
    public IEnumerable<ZigbeeLinkFact> HeardBy(string router) => Links.Where(l => l.Router == router && Routers.Contains(l.Device)).OrderByDescending(l => l.Signal);
}

/// <param name="Device">The one that is heard.</param>
/// <param name="Router">The one that hears it, which can be the coordinator.</param>
/// <param name="Signal">From 0 to 255.</param>
/// <param name="IsChild">The device goes through this router, and is not only heard by it.</param>
public sealed record ZigbeeLinkFact(string Device, string Router, int Signal, bool IsChild);
