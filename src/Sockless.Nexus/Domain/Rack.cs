namespace Sockless.Nexus.Domain;

public enum RackFace { Front, Rear }

public sealed class Rack
{
    public const int MaxHeight = 60;

    /// <summary>Between the posts of a 19-inch rack, in millimetres.</summary>
    public const int InnerWidth = 450;

    /// <summary>One unit, in millimetres.</summary>
    public const decimal UnitMm = 44.45m;

    /// <summary>
    /// The units that something of this height takes. Up to a quarter of a unit more doesn't take the next one:
    /// a device of 183 mm counts as 4 units, although those are 178 mm.
    /// </summary>
    public static int UnitsFor(decimal millimetres) => Math.Max(1, (int)Math.Ceiling(millimetres / UnitMm - 0.25m));

    /// <summary>The lowest number of the units that something takes when it stands on the bottom of a shelf. -1 when it doesn't fit.</summary>
    public int UnitOn(RackItem shelf, int height) => (CountsFromTop ? shelf.Last - height + 1 : shelf.Unit) is > 0 and var unit ? unit : -1;

    /// <summary>Whether something else fits behind it. What stands on a shelf of half depth doesn't reach further back than that shelf.</summary>
    public bool LeavesRoomBehind(RackItem item) =>
        item.IsHalfDepth || (Items.Find(i => i.Id == item.StandsOnId) is { DeviceId: null } shelf && LeavesRoomBehind(shelf));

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

    /// <summary>
    /// Puts something in its place, and what stands on it with it. Nothing changes when one of them doesn't fit.
    /// </summary>
    /// <param name="item">Something in this rack, or something new that is not in it yet.</param>
    /// <param name="nameOf">What to call an item in the message.</param>
    /// <returns>Why it can't be there. Null when it is.</returns>
    public string? Put(RackItem item, RackPlace place, Func<RackItem, string> nameOf)
    {
        var carried = CarriedBy(item);
        if (place.StandsOnId == item.Id || carried.Exists(i => i.Id == place.StandsOnId))
            return "It can't stand on itself, or on something that stands on it.";
        var before = carried.Prepend(item).Select(i => (Item: i, i.Place)).ToList();
        var from = item.Place;
        item.Place = place;
        if (from.Unit > 0 && place.Unit > 0)
            Follow(item, from, BottomOf(place) - BottomOf(from), TopOf(place) - TopOf(from));
        foreach (var other in carried)
        {
            if (from.Width == place.Width)
                other.Left += place.Left - from.Left;
            if (from.Face != place.Face)
                other.Face = other.Face == RackFace.Front ? RackFace.Rear : RackFace.Front;
        }

        var problem = Problem(item, nameOf)
            ?? carried.Select(other => Problem(other, nameOf) is { } why ? $"{nameOf(other)} stands on it, and can't come along. {why}" : null).FirstOrDefault(why => why is not null);
        if (problem is not null)
            before.ForEach(b => b.Item.Place = b.Place);
        return problem;

        // What stands on top follows the top, and what stands within a shelf follows its bottom.
        void Follow(RackItem carrier, RackPlace was, int bottom, int top)
        {
            foreach (var other in Items.Where(i => i.Unit > 0 && i.StandsOnId == carrier.Id && i.Id != carrier.Id).ToList())
            {
                var (old, up) = (other.Place, BottomOf(other.Place) > TopOf(was) ? top : bottom);
                other.Unit += CountsFromTop ? -up : up;
                Follow(other, old, up, up);
            }
        }
    }

    /// <summary>Everything that stands on something, also what stands on that.</summary>
    public List<RackItem> CarriedBy(RackItem item)
    {
        List<RackItem> found = [];
        for (HashSet<Guid> below = [item.Id]; Items.Where(i => i.Id != item.Id && i.StandsOnId is { } id && below.Contains(id) && !found.Contains(i)).ToList() is { Count: > 0 } next; below = [.. next.Select(i => i.Id)])
            found.AddRange(next);
        return found;
    }

    /// <summary>Whether something would still stand on what carries it, in another place.</summary>
    public bool StandsAt(RackItem item, RackPlace place) =>
        Items.Find(i => i.Id == item.StandsOnId) is { Unit: > 0 } carrier && Carries(carrier, place) && carrier.Place.IsAbove(place);

    /// <summary>How many units are below it, whichever way they are numbered.</summary>
    public int BottomOf(RackPlace place) => CountsFromTop ? Height - place.Last : place.Unit - 1;
    private int TopOf(RackPlace place) => BottomOf(place) + place.Height - 1;

    /// <summary>Things stand within a shelf or on top of it, but only on top of a device.</summary>
    private bool Carries(RackItem carrier, RackPlace place) =>
        BottomOf(place) >= (carrier.DeviceId is null ? BottomOf(carrier.Place) : TopOf(carrier.Place) + 1) && BottomOf(place) <= TopOf(carrier.Place) + 1;

    /// <summary>A shelf shares its units with what stands on it.</summary>
    private bool IsWithin(RackItem item, RackItem shelf) => item.StandsOnId == shelf.Id && shelf.DeviceId is null && Carries(shelf, item.Place);

    /// <summary>Why something can't be where it is. Null when all is well.</summary>
    /// <param name="nameOf">What to call another item in the message.</param>
    public string? Problem(RackItem item, Func<RackItem, string> nameOf)
    {
        if (item.Unit == 0 && item.StandsOnId is null)
            return null; // beside the units, such as a power strip on its side
        if (item.Unit < 0 || item.Height < 1 || (item.Unit > 0 && item.Last > Height))
            return $"It doesn't fit. This rack has units 1 to {Height}.";
        if (item.Left < 0 || item.Width < 1 || item.Left + item.Width > InnerWidth)
            return $"It doesn't fit. There is room for {InnerWidth} mm from side to side.";

        if (item.StandsOnId is { } standsOn)
        {
            if (Items.Find(i => i.Id == standsOn) is not { } carrier)
                return "What it stands on is no longer in this rack.";
            if (item.Unit > 0 && (carrier.Unit == 0 || !Carries(carrier, item.Place)))
                return carrier.Unit == 0 ? $"{nameOf(carrier)} is in none of the units, so what stands on it isn't either."
                    : $"What stands on {nameOf(carrier)} has its bottom {(carrier.DeviceId is null ? "in one of its units, or " : "")}right above it. Or it takes no unit, with 0.";
            if (!carrier.Place.IsAbove(item.Place))
                return $"{nameOf(carrier)} isn't below it there.";
            if (item.Unit == 0)
                return Items.Find(other => other.Id != item.Id && other.Unit == 0 && other.StandsOnId == standsOn && other.Face == item.Face && other.Place.IsAbove(item.Place)) is { } there
                    ? $"{nameOf(there)} is there already." : null;
        }
        return Items.Find(other => other.Id != item.Id && other.Overlaps(item) && (other.Face == item.Face || !LeavesRoomBehind(other) || !LeavesRoomBehind(item)) && !IsWithin(item, other) && !IsWithin(other, item)) is { } taken
            ? $"{(taken.Height == 1 ? $"Unit {taken.Unit} is" : $"Units {taken.Unit} to {taken.Last} are")} taken by {nameOf(taken)}{(taken.Face == item.Face ? "" : $", which is mounted at the {taken.Face.ToString().ToLowerInvariant()}")}." : null;
    }

    /// <summary>Of the units, how many have something in them on either side.</summary>
    public int Used => Enumerable.Range(1, Height).Count(u => Items.Exists(i => i.Unit > 0 && i.Unit <= u && u <= i.Last));
}

/// <summary>Where something is in a rack.</summary>
public sealed record RackPlace(int Unit, int Height, RackFace Face, bool IsHalfDepth, int Left, int Width, Guid? StandsOnId, decimal? HeightMm = null)
{
    public int Last => Unit + Height - 1;

    /// <summary>Whether two things share some of the width.</summary>
    public bool IsAbove(RackPlace other) => Left < other.Left + other.Width && other.Left < Left + Width;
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

    /// <summary>Millimetres from the left, always as seen from the front of the rack.</summary>
    public int Left { get; set; }

    /// <summary>In millimetres. Several narrow things can be side by side.</summary>
    public int Width { get; set; } = Rack.InnerWidth;

    /// <summary>Its real height, when a person entered it. The units follow from it.</summary>
    public decimal? HeightMm { get; set; }

    /// <summary>What carries it, such as a shelf. With unit 0 it lies on top of that without taking a unit.</summary>
    public Guid? StandsOnId { get; set; }
    public int Last => Unit + Height - 1;

    public RackPlace Place
    {
        get => new(Unit, Height, Face, IsHalfDepth, Left, Width, StandsOnId, HeightMm);
        set => (Unit, Height, Face, IsHalfDepth, Left, Width, StandsOnId, HeightMm) = (value.Unit, value.Height, value.Face, value.IsHalfDepth, value.Left, value.Width, value.StandsOnId, value.HeightMm);
    }

    public bool Overlaps(RackItem other) => Unit > 0 && other.Unit > 0 && Unit <= other.Last && other.Unit <= Last && Place.IsAbove(other.Place);

    public object Snapshot() => new { DeviceId, Label, Unit, Height, Face = Face.ToString(), IsHalfDepth, Left, Width, StandsOnId, HeightMm };
}
