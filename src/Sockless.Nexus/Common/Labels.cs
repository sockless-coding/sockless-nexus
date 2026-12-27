using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Sockless.Nexus.Common;

public static partial class Labels
{
    /// <summary>"AccessPoint" becomes "Access point".</summary>
    public static string Label(this Enum value) => value.ToString() switch
    {
        "Ups" => "UPS",
        var text => string.Concat(text[..1], WordStart().Replace(text[1..], " $0").ToLowerInvariant()),
    };

    public static List<SelectListItem> Options<T>() where T : struct, Enum => [.. Enum.GetValues<T>().Select(v => new SelectListItem(v.Label(), v.ToString()))];

    public static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm");

    /// <summary>Null for text without content, so that "nothing entered" has one meaning.</summary>
    public static string? OrNull(this string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    [GeneratedRegex("[A-Z]")]
    private static partial Regex WordStart();
}
