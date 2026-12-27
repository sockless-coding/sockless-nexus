namespace Sockless.Nexus.Domain;

public enum RackFace { Front, Rear }

public sealed class Rack
{
    public const int MaxHeight = 60;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public Guid? LocationId { get; set; }

    /// <summary>In units (U).</summary>
    public int Height { get; set; } = 42;

    /// <summary>Unit 1 is at the top. Most racks count from the bottom.</summary>
    public bool CountsFromTop { get; set; }
    public string? Notes { get; set; }
    public List<RackItem> Items { get; private set; } = [];

    public object Snapshot() => new { Name, LocationId, Height, CountsFromTop, Notes };

    /// <summary>Why something can't be where it is. Null when all is well.</summary>
    /// <param name="nameOf">What to call another item in the message.</param>
    public string? Problem(RackItem item, Func<RackItem, string> nameOf)
    {
        if (item.Unit == 0)
            return null; // beside the units, such as a power strip on its side
        if (item.Unit < 1 || item.Height < 1 || item.Last > Height)
            return $"It doesn't fit. This rack has units 1 to {Height}.";
        return Items.Find(other => other.Id != item.Id && other.Collides(item)) is { } taken
            ? $"{(taken.Height == 1 ? $"Unit {taken.Unit} is" : $"Units {taken.Unit} to {taken.Last} are")} taken by {nameOf(taken)}{(taken.Face == item.Face ? "" : $", which is mounted at the {taken.Face.ToString().ToLowerInvariant()}")}." : null;
    }

    /// <summary>Of the units, how many have something in them on either side.</summary>
    public int Used => Enumerable.Range(1, Height).Count(u => Items.Exists(i => i.Unit > 0 && i.Unit <= u && u <= i.Last));
}

/// <summary>A device, or something that is none, such as a shelf or a blank.</summary>
public sealed class RackItem
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid RackId { get; set; }

    /// <summary>A device is in one place only.</summary>
    public Guid? DeviceId { get; set; }
    public string? Label { get; set; }

    /// <summary>The lowest number of the units it takes. 0: in the rack, but in none of its units.</summary>
    public int Unit { get; set; }
    public int Height { get; set; } = 1;
    public RackFace Face { get; set; }

    /// <summary>Leaves room for something else on the other side.</summary>
    public bool IsHalfDepth { get; set; }
    public int Last => Unit + Height - 1;

    public bool Collides(RackItem other) => Unit > 0 && other.Unit > 0 && Unit <= other.Last && other.Unit <= Last && (Face == other.Face || !IsHalfDepth || !other.IsHalfDepth);

    public object Snapshot() => new { DeviceId, Label, Unit, Height, Face = Face.ToString(), IsHalfDepth };
}
