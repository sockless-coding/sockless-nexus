using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.FloorMaps;

/// <summary>A room as it is drawn on a map.</summary>
/// <param name="Url">Where pressing it leads. Null when it is only there to be seen.</param>
public sealed record RoomShape(MapRoom Room, string Name, double Ratio, string? Url = null, bool IsSelected = false)
{
    private readonly Corner _middle = Outline.FreeSpot(Room.Corners, Ratio, []);

    public string Points => string.Join(' ', Room.Corners.Select(c => $"{ShowFloorMapModel.Percent(c.X)},{ShowFloorMapModel.Percent(c.Y)}"));

    /// <summary>For its name.</summary>
    public string X => ShowFloorMapModel.Percent(_middle.X);
    public string Y => ShowFloorMapModel.Percent(_middle.Y);
}
