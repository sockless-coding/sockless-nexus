using System.Text.RegularExpressions;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>A name that every switch and controller accepts.</summary>
public static partial class VlanName
{
    public const string Rule = "The name starts with a letter and has at most 32 letters, digits, hyphens and underscores.";
    public static bool IsValid(string name) => Allowed().IsMatch(name);

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]{0,31}\z")]
    private static partial Regex Allowed();
}
