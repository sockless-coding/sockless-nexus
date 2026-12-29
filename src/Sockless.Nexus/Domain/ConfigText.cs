using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Sockless.Nexus.Domain;

/// <param name="Raw">With its secrets. Only for comparing, never for a page or a log.</param>
/// <param name="Shown">Without them.</param>
/// <param name="Path">The parts of the configuration that it is in.</param>
public sealed record ConfigLine(string Raw, string Shown, string Path);

public enum LineChange { Same, Removed, Added }

/// <summary>Lines that changed, with a few around them.</summary>
public sealed record ConfigHunk(string Path, List<(LineChange Change, string Text)> Lines);

/// <summary>
/// Splits a configuration into lines, and hides what looks like a secret. That goes by names and by what values look like, so it hides
/// too much rather than too little, but it can't know every package. That is why only an Admin sees the result.
/// </summary>
public static partial class ConfigText
{
    public const string Hidden = "(hidden)";
    private const int Around = 3;

    /// <summary>Beyond this many differences it says that all of it changed, instead of looking for what stayed.</summary>
    private const int MaxDifferences = 3000;

    /// <exception cref="FormatException">This is not a configuration.</exception>
    public static List<ConfigLine> Lines(ConfigFormat format, string text) => format == ConfigFormat.PfSense ? XmlLines(Parse(text)) : JunosLines(text);

    /// <summary>Who changed it last, in the words of the device.</summary>
    public static string? Note(ConfigFormat format, string text)
    {
        if (format != ConfigFormat.PfSense)
            return text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("## Last ", StringComparison.Ordinal)) is { } line ? Cut(line.TrimStart('#', ' ')) : null;
        return Parse(text).Element("revision")?.Element("description")?.Value.Trim() is { Length: > 0 } said ? Cut(said) : null;

        static string Cut(string text) => string.Concat(text.Where(c => !char.IsControl(c)).Take(300));
    }

    private static XElement Parse(string text)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader).Root!;
        }
        catch (XmlException e)
        {
            // Without the cause: its message can have a piece of the text in it.
            throw new FormatException($"It is not XML, from line {e.LineNumber}.");
        }
    }

    private static List<ConfigLine> XmlLines(XElement root)
    {
        List<ConfigLine> lines = [];
        foreach (var element in root.Elements().Where(e => e.Name.LocalName != "revision")) // only says when it was saved
            Add(element, 0, "", false);
        return lines;

        void Add(XElement element, int depth, string path, bool isSecret)
        {
            var (name, indent) = (element.Name.LocalName, new string(' ', depth * 2));
            isSecret |= SecretName().IsMatch(name);
            var raw = string.Concat(element.Attributes().Select(a => $" {a.Name.LocalName}={a.Value}"));
            var shown = string.Concat(element.Attributes().Select(a => $" {a.Name.LocalName}={Hidden}"));
            if (!element.HasElements)
            {
                var value = element.Value.Trim().ReplaceLineEndings(" ⏎ ");
                lines.Add(value == "" ? new($"{indent}<{name}{raw}/>", $"{indent}<{name}{shown}/>", path)
                    : new($"{indent}<{name}{raw}>{value}</{name}>", $"{indent}<{name}{shown}>{(isSecret || LooksSecret(value) ? Hidden : value)}</{name}>", path));
                return;
            }
            lines.Add(new($"{indent}<{name}{raw}>", $"{indent}<{name}{shown}>", path));
            foreach (var child in element.Elements())
                Add(child, depth + 1, path == "" ? name : $"{path} › {name}", isSecret);
            lines.Add(new($"{indent}</{name}>", $"{indent}</{name}>", path));
        }
    }

    private static List<ConfigLine> JunosLines(string text)
    {
        List<ConfigLine> lines = [];
        List<string> within = [];
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Trim() != "" && !l.TrimStart().StartsWith("## Last ", StringComparison.Ordinal)))
        {
            var (shown, trimmed) = (HideInJunos(line), line.Trim());
            if (trimmed.StartsWith('}') && within.Count > 0)
                within.RemoveAt(within.Count - 1);
            lines.Add(new(line, shown, string.Join(" › ", within)));
            if (trimmed.EndsWith('{'))
                within.Add(shown.Trim().TrimEnd('{').Trim());
        }
        return lines;
    }

    private static string HideInJunos(string line)
    {
        var match = SecretStatement().Match(line);
        if (match.Success && match.Groups["value"].Value.Trim() is not ("" or "{"))
            return match.Groups["before"].Value + Hidden + (line.EndsWith('{') ? " {" : ";");
        // Junos says itself where a secret is.
        if (line.Contains("SECRET-DATA", StringComparison.Ordinal))
            return line[..(line.Length - line.TrimStart().Length)] + line.Trim().Split(' ')[0] + " " + Hidden + ";";
        return JunosToken().Replace(line, m => LooksSecret(m.Value.Trim('"')) ? Hidden : m.Value);
    }

    private static bool LooksSecret(string value) => SecretValue().IsMatch(value) || (Token().IsMatch(value) && value.Any(char.IsAsciiDigit) && value.Any(char.IsAsciiLetter));

    /// <returns>Null when they are the same.</returns>
    public static (int Added, int Removed)? Count(List<ConfigLine> before, List<ConfigLine> after)
    {
        var all = Compare(before, after);
        var (added, removed) = (all.Count(l => l.Change == LineChange.Added), all.Count(l => l.Change == LineChange.Removed));
        return added + removed == 0 ? null : (added, removed);
    }

    public static List<ConfigHunk> Hunks(List<ConfigLine> before, List<ConfigLine> after)
    {
        var all = Compare(before, after);
        List<ConfigHunk> hunks = [];
        var end = 0; // up to where the lines are in a hunk already
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Change == LineChange.Same)
                continue;
            var from = Math.Max(end, i - Around);
            if (hunks.Count == 0 || from > end || end == 0)
                hunks.Add(new(all[i].Line.Path, []));
            var to = Math.Min(all.Count, i + Around + 1);
            for (var at = from; at < to; at++)
                hunks[^1].Lines.Add((all[at].Change, all[at].Line.Shown));
            end = to;
        }
        return hunks;
    }

    /// <summary>The shortest way from one to the other, by Myers.</summary>
    private static List<(LineChange Change, ConfigLine Line)> Compare(List<ConfigLine> before, List<ConfigLine> after)
    {
        var start = 0;
        while (start < before.Count && start < after.Count && before[start].Raw == after[start].Raw)
            start++;
        var end = 0;
        while (end < before.Count - start && end < after.Count - start && before[^(end + 1)].Raw == after[^(end + 1)].Raw)
            end++;
        var (a, b) = (before[start..(before.Count - end)], after[start..(after.Count - end)]);
        return [.. after[..start].Select(l => (LineChange.Same, l)), .. Middle(a, b), .. after[(after.Count - end)..].Select(l => (LineChange.Same, l))];
    }

    private static List<(LineChange, ConfigLine)> Middle(List<ConfigLine> a, List<ConfigLine> b)
    {
        var limit = Math.Min(a.Count + b.Count, MaxDifferences);
        var furthest = new int[(2 * limit) + 3];
        var middle = limit + 1;
        List<int[]> steps = [];
        for (var d = 0; d <= limit; d++)
        {
            steps.Add(furthest[(middle - d - 1)..(middle + d + 2)]);
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && furthest[middle + k - 1] < furthest[middle + k + 1]) ? furthest[middle + k + 1] : furthest[middle + k - 1] + 1;
                while (x < a.Count && x - k < b.Count && a[x].Raw == b[x - k].Raw)
                    x++;
                furthest[middle + k] = x;
                if (x >= a.Count && x - k >= b.Count)
                    return Back(d);
            }
        }
        return [.. a.Select(l => (LineChange.Removed, l)), .. b.Select(l => (LineChange.Added, l))];

        List<(LineChange, ConfigLine)> Back(int d)
        {
            List<(LineChange, ConfigLine)> way = [];
            var (x, y) = (a.Count, b.Count);
            for (; d >= 0; d--)
            {
                int Furthest(int diagonal) => steps[d][diagonal + d + 1];
                var k = x - y;
                var previous = k == -d || (k != d && Furthest(k - 1) < Furthest(k + 1)) ? k + 1 : k - 1;
                var fromX = d == 0 ? 0 : Furthest(previous);
                var fromY = d == 0 ? 0 : fromX - previous;
                while (x > fromX && y > fromY)
                    way.Add((LineChange.Same, b[(x--, --y).Item2]));
                if (d > 0)
                    way.Add(x == fromX ? (LineChange.Added, b[--y]) : (LineChange.Removed, a[--x]));
            }
            way.Reverse();
            return way;
        }
    }

    [GeneratedRegex("pass|pwd|hash|secret|key|psk|prv|crt|cert|tls|token|community|credential|private|shared|^pin$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    /// <summary>A hash of a password, a key in a file, an address with a password, or a text that speaks of one.</summary>
    [GeneratedRegex(@"\$[0-9a-z]{1,3}\$|-----BEGIN|://[^/\s]*@|password|passwd|secret|passphrase", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretValue();

    /// <summary>Long, and without a space or dot: a key, or something in base64 that could hold one.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9+/=_\-]{20,}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"^(?<before>.*?(?:^|\s)[\w-]*(?:password|passphrase|secret|community|-key|psk)[\w-]*\s+)(?<value>.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretStatement();

    [GeneratedRegex("\"[^\"]*\"|[^\\s;\"]+", RegexOptions.CultureInvariant)]
    private static partial Regex JunosToken();
}
