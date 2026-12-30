namespace Sockless.Nexus.Domain;

/// <summary>A corner of a room, as a part of the image like a pin: 0 to 1.</summary>
public readonly record struct Corner(double X, double Y);

/// <summary>What can be worked out from the corners of a room.</summary>
public static class Outline
{
    public static double Area(IReadOnlyList<Corner> corners) => Math.Abs(Sides(corners).Sum(s => s.From.X * s.To.Y - s.To.X * s.From.Y)) / 2;

    public static bool Contains(IReadOnlyList<Corner> corners, Corner at) =>
        Sides(corners).Count(s => s.From.Y > at.Y != s.To.Y > at.Y && at.X < (s.To.X - s.From.X) * (at.Y - s.From.Y) / (s.To.Y - s.From.Y) + s.From.X) % 2 == 1;

    /// <summary>Whether two sides that aren't next to each other meet. Then it isn't clear what is inside.</summary>
    public static bool CrossesItself(IReadOnlyList<Corner> corners)
    {
        List<(Corner From, Corner To)> sides = [.. Sides(corners)];
        for (var i = 0; i < sides.Count; i++)
            for (var j = i + 2; j < sides.Count; j++)
                if ((i > 0 || j < sides.Count - 1) && Meet(sides[i], sides[j]))
                    return true;
        return false;

        static bool Meet((Corner From, Corner To) a, (Corner From, Corner To) b)
        {
            var (from, to) = (Side(a, b.From), Side(a, b.To));
            if (from == 0 && to == 0) // all on one line
                return Math.Max(Math.Min(a.From.X, a.To.X), Math.Min(b.From.X, b.To.X)) <= Math.Min(Math.Max(a.From.X, a.To.X), Math.Max(b.From.X, b.To.X))
                    && Math.Max(Math.Min(a.From.Y, a.To.Y), Math.Min(b.From.Y, b.To.Y)) <= Math.Min(Math.Max(a.From.Y, a.To.Y), Math.Max(b.From.Y, b.To.Y));
            return from != to && Side(b, a.From) != Side(b, a.To);
        }

        static int Side((Corner From, Corner To) line, Corner at)
        {
            var turn = (line.To.X - line.From.X) * (at.Y - line.From.Y) - (line.To.Y - line.From.Y) * (at.X - line.From.X);
            return Math.Abs(turn) < 1e-12 ? 0 : Math.Sign(turn);
        }
    }

    /// <summary>The place inside it with the most room around it: far from the walls, and from what is there already.</summary>
    /// <param name="ratio">The width of the image divided by its height.</param>
    public static Corner FreeSpot(IReadOnlyList<Corner> corners, double ratio, IReadOnlyCollection<Corner> taken)
    {
        const int steps = 30;
        var (left, top) = (corners.Min(c => c.X), corners.Min(c => c.Y));
        var (width, height) = (corners.Max(c => c.X) - left, corners.Max(c => c.Y) - top);
        Corner best = new(corners.Average(c => c.X), corners.Average(c => c.Y));
        var most = 0.0;
        for (var row = 0; row < steps; row++)
            for (var column = 0; column < steps; column++)
            {
                Corner at = new(left + width * (column + 0.5) / steps, top + height * (row + 0.5) / steps);
                if (!Contains(corners, at))
                    continue;
                var space = Sides(corners).Select(s => Far(at, s.From, s.To)).Concat(taken.Select(t => Far(at, t, t))).Min();
                if (space > most + 1e-9)
                    (best, most) = (at, space);
            }
        return best;

        double Far(Corner at, Corner from, Corner to)
        {
            var (x, y, dx, dy) = ((at.X - from.X) * ratio, at.Y - from.Y, (to.X - from.X) * ratio, to.Y - from.Y);
            var length = dx * dx + dy * dy;
            var along = length == 0 ? 0 : Math.Clamp((x * dx + y * dy) / length, 0, 1);
            return Math.Sqrt(Math.Pow(x - along * dx, 2) + Math.Pow(y - along * dy, 2));
        }
    }

    private static IEnumerable<(Corner From, Corner To)> Sides(IReadOnlyList<Corner> corners) => corners.Select((c, i) => (c, corners[(i + 1) % corners.Count]));
}
