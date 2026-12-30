using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.FloorMaps;

/// <summary>Draws the outline of a room on a map, or changes it.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class DrawRoomModel(NexusDbContext db) : PageModel
{
    public const int MaxCorners = 100;

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Room { get; set; }

    /// <summary>A room that exists as a location. Null for a new one, with a name.</summary>
    [BindProperty] public Guid? LocationId { get; set; }
    [BindProperty] public string? Name { get; set; }

    /// <summary>One corner to a line: from the left and from the top, in percent.</summary>
    [BindProperty] public string? Corners { get; set; }

    public FloorMap Map { get; private set; } = null!;
    public string? RoomName { get; private set; }

    /// <summary>Rooms that aren't drawn on a map yet.</summary>
    public List<LocationTree.Node> Choices { get; private set; } = [];
    public List<RoomShape> Others { get; private set; } = [];
    private MapRoom? _room;
    private List<Location> _locations = [];
    private HashSet<Guid> _drawn = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        Corners = _room is null ? "" : string.Join('\n', _room.Corners.Select(c => $"{ShowFloorMapModel.Percent(c.X)} {ShowFloorMapModel.Percent(c.Y)}"));
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (!await LoadAsync(ct))
            return NotFound();
        var corners = Read(Corners, out var problem);
        if (corners is null)
            ModelState.AddModelError("", problem);
        var location = _room is null ? Choose() : null;
        if (!ModelState.IsValid || corners is null)
            return Page();

        var before = _room?.Snapshot();
        if (_room is null)
        {
            _room = new() { MapId = Id, LocationId = location!.Id };
            db.MapRooms.Add(_room);
        }
        _room.Corners = corners;
        db.Record(User, before is null ? "map.room-drawn" : "map.room-changed", $"{Map.Name}: {RoomName ?? location!.Name}", before, _room.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect($"/maps/{Id}?room={_room.Id}");
    }

    /// <summary>Only the outline. The room stays a location, with everything in it.</summary>
    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        ModelState.Clear();
        if (!await LoadAsync(ct) || _room is null)
            return NotFound();
        db.MapRooms.Remove(_room);
        db.Record(User, "map.room-removed", $"{Map.Name}: {RoomName}", _room.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        return Redirect($"/maps/{Id}");
    }

    private Location? Choose()
    {
        if (LocationId is { } chosen)
        {
            if (Choices.Find(c => c.Location.Id == chosen) is { } node)
                return node.Location;
            ModelState.AddModelError("", "This room is gone, or it is on a map already. Choose another one.");
            return null;
        }
        if (Name.OrNull()?.Trim() is not { } name)
        {
            ModelState.AddModelError("", "Choose a room, or enter the name of a new one.");
            return null;
        }
        if (name.Length > 100)
        {
            ModelState.AddModelError("", "Enter a name of at most 100 characters.");
            return null;
        }
        if (_locations.Find(l => l.Kind == LocationKind.Room && l.ParentId == Map.LocationId && l.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) is { } same)
        {
            if (!_drawn.Contains(same.Id))
                return same;
            ModelState.AddModelError("", $"{same.Name} is on a map already.");
            return null;
        }
        var location = new Location { Name = name, Kind = LocationKind.Room, ParentId = Map.LocationId };
        if (ModelState.IsValid)
        {
            db.Locations.Add(location);
            db.Record(User, "location.created", location.Name, null, location.Snapshot());
        }
        return location;
    }

    public static List<Corner>? Read(string? text, out string problem)
    {
        List<Corner> corners = [];
        problem = "";
        foreach (var (at, line) in (text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Index())
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || Part(parts[0].TrimEnd(',')) is not { } x || Part(parts[1]) is not { } y)
            {
                problem = $"Corner {at + 1}: enter two numbers from 0 to 100, such as \"12.5 40\".";
                return null;
            }
            Corner corner = new(x, y);
            if (corners.Count == 0 || corners[^1] != corner)
                corners.Add(corner);
        }
        if (corners.Count > 1 && corners[0] == corners[^1])
            corners.RemoveAt(corners.Count - 1); // closed by hand
        problem = corners.Count < 3 ? "Draw at least three corners."
            : corners.Count > MaxCorners ? $"Draw at most {MaxCorners} corners."
            : Outline.CrossesItself(corners) ? "The lines of the room cross each other. Move a corner, or change the order of the corners."
            : Outline.Area(corners) < 0.0001 ? "The room is too small to see."
            : "";
        return problem == "" ? corners : null;

        static double? Part(string number) => double.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var percent) && percent is >= 0 and <= 100 ? percent / 100 : null;
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.FloorMaps.Include(m => m.Rooms).FirstOrDefaultAsync(m => m.Id == Id, ct) is not { } map)
            return false;
        Map = map;
        _room = map.Rooms.Find(r => r.Id == Room);
        if (Room is not null && _room is null)
            return false;
        _locations = await db.Locations.AsNoTracking().ToListAsync(ct);
        _drawn = [.. await db.MapRooms.Select(r => r.LocationId).ToListAsync(ct)];
        var tree = new LocationTree(_locations);
        var within = map.LocationId is { } floor ? tree.Within(floor) : null;
        Choices = [.. tree.Nodes.Where(n => n.Location.Kind == LocationKind.Room && !_drawn.Contains(n.Location.Id) && within?.Contains(n.Location.Id) != false)];
        var names = _locations.ToDictionary(l => l.Id, l => l.Name);
        RoomName = _room is null ? null : names[_room.LocationId];
        Others = [.. map.Rooms.Where(r => r != _room).Select(r => new RoomShape(r, names[r.LocationId], (double)map.Width / map.Height))];
        return true;
    }
}
