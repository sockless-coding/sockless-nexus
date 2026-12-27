namespace Sockless.Nexus.Domain;

public enum LocationKind { Site, Building, Floor, Room }

public sealed class Location
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public LocationKind Kind { get; set; }
    public Guid? ParentId { get; set; }

    public object Snapshot() => new { Name, Kind = Kind.ToString(), ParentId };
}

/// <summary>All locations, in the order of the tree and with their full names, such as "Home / Upstairs / Office".</summary>
public sealed class LocationTree
{
    public sealed record Node(Location Location, string Path, int Depth);

    private readonly Dictionary<Guid, Node> _byId = [];
    public List<Node> Nodes { get; } = [];

    public LocationTree(IReadOnlyCollection<Location> all)
    {
        var children = all.ToLookup(l => l.ParentId);
        Add(null, "", 0);

        void Add(Guid? parent, string prefix, int depth)
        {
            foreach (var location in children[parent].OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var node = new Node(location, prefix + location.Name, depth);
                Nodes.Add(node);
                _byId.Add(location.Id, node);
                Add(location.Id, node.Path + " / ", depth + 1);
            }
        }
    }

    public string? Path(Guid? id) => id is { } key && _byId.TryGetValue(key, out var node) ? node.Path : null;

    /// <summary>The location itself and everything in it.</summary>
    public HashSet<Guid> Within(Guid id)
    {
        HashSet<Guid> found = [id];
        foreach (var node in Nodes) // parents come before their children
            if (node.Location.ParentId is { } parent && found.Contains(parent))
                found.Add(node.Location.Id);
        return found;
    }
}
