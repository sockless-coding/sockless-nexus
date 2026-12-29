using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Exposures;

/// <summary>
/// Where everything goes on the exposure map: who gets in, the address, what answers and what that runs on, from the left to the
/// right. Whole numbers, so that the culture can't break the SVG.
/// </summary>
public sealed class ExposureMap
{
    public const int BoxHeight = 48;
    private const int Gap = 12, Between = 80, Margin = 24, Top = 48;

    public sealed record Column(string Title, int X, int Width);

    /// <param name="Full">All of it in words, because the box cuts off what doesn't fit.</param>
    /// <param name="IsWrong">It is missing or doesn't run.</param>
    public sealed record Box(string Id, Column Column, string Name, string Text, string Full, string? Icon, string? Href, bool IsUnknown, bool IsWrong)
    {
        public int Y { get; set; }
        public int Middle => Y + BoxHeight / 2;
    }

    /// <param name="IsByAddress">Only an address says so, which can be out of date.</param>
    public sealed record Line(Box From, Box To, bool IsByAddress)
    {
        public string Path
        {
            get
            {
                var (x1, x2) = (From.Column.X + From.Column.Width, To.Column.X);
                return $"M{x1} {From.Middle}C{x1 + Between / 2} {From.Middle} {x2 - Between / 2} {To.Middle} {x2} {To.Middle}";
            }
        }
    }

    private static readonly Column Who = new("Who gets in", Margin, 168);
    private static readonly Column Address = new("Address", Who.X + Who.Width + Between, 264);
    private static readonly Column Answers = new("What answers", Address.X + Address.Width + Between, 232);
    private static readonly Column RunsOn = new("Runs on", Answers.X + Answers.Width + Between, 200);

    private readonly Dictionary<object, Box> _boxes = [];

    public static IReadOnlyList<Column> Columns { get; } = [Who, Address, Answers, RunsOn];
    public IReadOnlyCollection<Box> Boxes => _boxes.Values;
    public List<Line> Lines { get; } = [];
    public int Width => RunsOn.X + RunsOn.Width + Margin;
    public int Height { get; }

    public ExposureMap(IEnumerable<ExposureReader.Entry> entries)
    {
        // What leads to the same place is together, so that fewer lines cross.
        var sorted = entries.OrderBy(AudienceOf).ThenBy(e => e.Destination?.Device?.Name ?? e.Destination?.Host?.Facts.Name ?? "\uffff", StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.Destination?.Container?.Name ?? e.Destination?.Url ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Site.Facts.Address, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Path, StringComparer.Ordinal);
        var y = Top;
        foreach (var group in sorted.GroupBy(AudienceOf))
        {
            var (name, text, icon) = group.Key switch
            {
                Audience.Internet => ("The internet", "Can reach these", "globe-alt"),
                Audience.LocalNetwork => ("Local network", "Only from there", "home"),
                _ => ("Nobody", "Turned off", "lock-closed"),
            };
            var who = Add(group.Key, Who, name, text, icon);
            who.Y = y;
            foreach (var entry in group)
            {
                var address = AddressOf(entry);
                address.Y = y;
                y += BoxHeight + Gap;
                Connect(who, address);
                Follow(entry, address);
            }
            y += Gap;
        }
        Height = Math.Max(y - Gap * 2, Math.Max(Settle(Answers), Settle(RunsOn))) + Margin;
    }

    /// <summary>SVG doesn't cut off text by itself.</summary>
    public static string Short(string text, int length) => text.Length <= length ? text : text[..(length - 1)].TrimEnd() + "…";

    private enum Audience { Internet, LocalNetwork, Nobody }

    /// <summary>Of this path, not of the whole site: a part of an open site can be closed.</summary>
    private static Audience AudienceOf(ExposureReader.Entry entry) => !entry.Site.Facts.IsEnabled ? Audience.Nobody : entry.Access.IsOpen ? Audience.Internet : Audience.LocalNetwork;

    private Box AddressOf(ExposureReader.Entry entry)
    {
        var facts = entry.Site.Facts;
        // The end tells paths of the same site apart, so the address gives way first.
        var path = Short(entry.Path ?? "", 18);
        var name = Short(facts.Address, 30 - path.Length) + path;
        var access = entry.Access.Name.OrNull() ?? "Access not known";
        var text = $"{(facts.InMaintenance ? "Maintenance, " : "")}{access}, {(entry.SignIn is { } service ? "sign-in with " + service : "no sign-in")}";
        return Add((entry.Site.Id, entry.Path), Address, name, text, null, $"/exposures/{entry.Site.Id}", full: $"{facts.Address}{entry.Path}, {text}");
    }

    private void Follow(ExposureReader.Entry entry, Box address)
    {
        if (entry.Destination is not { } to)
        {
            var target = entry.Site.Facts.RedirectsTo ?? "Nowhere";
            Connect(address, Add(("redirect", target), Answers, target.Replace("https://", "", StringComparison.Ordinal).TrimEnd('/'), "Sends visitors on", "arrows-right-left", full: $"{target}, sends visitors on"));
            return;
        }

        Box answer;
        if (to is { Container: { } container, Host: { } host })
        {
            var state = !container.IsRunning ? (container.State is { } word ? Labels.Sentence(word) : "Not running") : container.IsUnhealthy ? "Unhealthy" : "Running";
            var text = $"{state}{(to.Copies > 1 ? $", {to.Copies} of the same" : "")}, {container.Image ?? "container"}";
            answer = Add((host.Id, container.Name), Answers, container.Name, text, "cube", $"/exposures/hosts/{host.Id}", isWrong: !container.IsRunning);
        }
        else
        {
            var target = Uri.TryCreate(to.Url, UriKind.Absolute, out var uri) && uri.Host != "" ? uri.Authority : to.Url;
            var text = to.IsKnown ? "No known container" : "Not known";
            answer = Add(("other", target), Answers, target, text, "question-mark-circle", isUnknown: true, full: $"{target}, {text.ToLowerInvariant()}. {to.How}");
        }
        Connect(address, answer);

        if (to.Device is { } device)
        {
            var isMissing = device.Status == DeviceStatus.Missing;
            Connect(answer, Add(device.Id, RunsOn, device.Name, (isMissing ? "Missing, " : "") + device.Kind.Label(), device.Kind.Icon(), $"/devices/{device.Id}", isWrong: isMissing), to.IsByAddress);
        }
        else if (to.Host is { } unknown)
            Connect(answer, Add(unknown.Id, RunsOn, unknown.Facts.Name, "Device not known", "question-mark-circle", $"/exposures/hosts/{unknown.Id}", isUnknown: true));
    }

    private Box Add(object key, Column column, string name, string text, string? icon, string? href = null, bool isUnknown = false, bool isWrong = false, string? full = null)
    {
        if (!_boxes.TryGetValue(key, out var box))
            _boxes[key] = box = new($"n{_boxes.Count}", column, name, text, full ?? $"{name}, {text}", icon, href, isUnknown, isWrong);
        return box;
    }

    private void Connect(Box from, Box to, bool isByAddress = false)
    {
        if (!Lines.Exists(l => l.From == from && l.To == to))
            Lines.Add(new(from, to, isByAddress));
    }

    /// <summary>Puts every box of a column next to the middle of what leads to it, or below the one before it. Returns where the last one ends.</summary>
    private int Settle(Column column)
    {
        var bottom = Top - Gap;
        foreach (var (box, wanted) in Boxes.Where(b => b.Column == column).Select(b => (Box: b, Wanted: (int)Lines.Where(l => l.To == b).Average(l => l.From.Y))).OrderBy(x => x.Wanted).ToList())
        {
            box.Y = Math.Max(bottom + Gap, wanted);
            bottom = box.Y + BoxHeight;
        }
        return bottom;
    }
}
