namespace Sockless.Nexus.Protocol;

/// <summary>Which of two package versions is newer, by the rules of Debian: [epoch:]upstream[-revision], where a tilde comes before everything.</summary>
public sealed class DebianVersion : IComparer<string>
{
    public static readonly DebianVersion Order = new();

    public int Compare(string? x, string? y)
    {
        var (a, b) = (Split(x ?? ""), Split(y ?? ""));
        return ComparePart(a.Epoch, b.Epoch) is var epoch and not 0 ? epoch
            : ComparePart(a.Upstream, b.Upstream) is var upstream and not 0 ? upstream
            : ComparePart(a.Revision, b.Revision);
    }

    private static (string Epoch, string Upstream, string Revision) Split(string version)
    {
        var colon = version.IndexOf(':');
        var rest = version[(colon + 1)..];
        var dash = rest.LastIndexOf('-');
        return (colon < 0 ? "0" : version[..colon], dash < 0 ? rest : rest[..dash], dash < 0 ? "" : rest[(dash + 1)..]);
    }

    /// <summary>By turns a part without digits, letter by letter, and a number.</summary>
    private static int ComparePart(string a, string b)
    {
        var (i, j) = (0, 0);
        while (i < a.Length || j < b.Length)
        {
            while ((i < a.Length && !char.IsAsciiDigit(a[i])) || (j < b.Length && !char.IsAsciiDigit(b[j])))
            {
                var difference = Weight(a, i) - Weight(b, j);
                if (difference != 0)
                    return Math.Sign(difference);
                (i, j) = (i + 1, j + 1);
            }
            var (first, second) = (Number(a, ref i), Number(b, ref j));
            var order = first.Length != second.Length ? first.Length - second.Length : string.CompareOrdinal(first, second); // no limit to their length
            if (order != 0)
                return Math.Sign(order);
        }
        return 0;
    }

    /// <summary>The end and digits count as nothing, letters come before other signs, and a tilde before the end.</summary>
    private static int Weight(string text, int at) => at >= text.Length || char.IsAsciiDigit(text[at]) ? 0 : text[at] switch
    {
        '~' => -1,
        var c when char.IsAsciiLetter(c) => c,
        var c => c + 256,
    };

    private static string Number(string text, ref int at)
    {
        var start = at;
        while (at < text.Length && char.IsAsciiDigit(text[at]))
            at++;
        return text[start..at].TrimStart('0');
    }
}
