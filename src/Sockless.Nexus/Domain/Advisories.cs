using System.Text.RegularExpressions;

namespace Sockless.Nexus.Domain;

/// <summary>Whether an advisory may be about something here. Only a hint: a title doesn't say which versions it is about.</summary>
public static class Advisories
{
    private const int MinName = 4;

    /// <summary>The first word, because the rest is mostly "Inc." or "Networks".</summary>
    public static List<string> MakersOf(IEnumerable<string?> manufacturers) =>
        [.. manufacturers.Select(m => m?.Split([' ', ',', '.'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()).OfType<string>().Where(m => m.Length >= MinName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>As a word of its own. In Swedish, "of Cisco" is "Ciscos".</summary>
    public static bool Names(string title, string maker) => Regex.IsMatch(title, $@"\b{Regex.Escape(maker)}s?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
