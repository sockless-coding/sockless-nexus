using System.Globalization;
using System.Text.Json;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Vulnerabilities;

/// <summary>
/// Which releases there are, and how long they get security updates. Debian keeps a table of its own and of Ubuntu, and Ubuntu lists
/// what its upgrade tool offers. Proxmox publishes nothing that a program can read, so that comes from endoflife.date.
/// </summary>
public sealed partial class VulnerabilityLists
{
    private const string Tables = "https://debian.pages.debian.net/distro-info-data/";

    /// <param name="system">One of <see cref="SystemRelease.Systems"/>.</param>
    public async Task<List<SystemRelease>> ReadReleasesAsync(string system, CancellationToken ct)
    {
        var found = system switch
        {
            SystemRelease.Debian => ReadTable(await TextAsync(Tables + "debian.csv", ct), system, null),
            SystemRelease.Ubuntu => ReadTable(await TextAsync(Tables + "ubuntu.csv", ct), system, ReadOffered(await TextAsync("https://changelogs.ubuntu.com/meta-release-lts", ct))),
            SystemRelease.ProxmoxBackup => ReadCycles(await TextAsync("https://endoflife.date/api/proxmox-backup-server.json", ct), system, "Proxmox Backup Server"),
            _ => ReadCycles(await TextAsync("https://endoflife.date/api/proxmox-ve.json", ct)),
        };
        // An empty answer must not wipe out what was known.
        return found.Count > 0 ? found : throw new InvalidDataException($"The list of releases of {system} is empty.");
    }

    private async Task<string> TextAsync(string address, CancellationToken ct)
    {
        await using var stream = await OpenAsync(address, ct);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    /// <param name="offered">Only for Ubuntu.</param>
    public static List<SystemRelease> ReadTable(string csv, string system, IReadOnlySet<string>? offered)
    {
        var lines = csv.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(',')).ToList();
        var columns = lines.Count == 0 ? [] : lines[0];
        int[] needed = [Array.IndexOf(columns, "version"), Array.IndexOf(columns, "series"), Array.IndexOf(columns, "release"), Array.IndexOf(columns, "eol")];
        if (needed.Contains(-1))
            throw new InvalidDataException("The table of releases has other columns than before.");
        var longer = Array.IndexOf(columns, "eol-lts"); // not in the one of Ubuntu
        List<SystemRelease> found = [];
        foreach (var line in lines.Skip(1))
        {
            // Lines end where nothing more is known.
            string Text(int column) => column >= 0 && column < line.Length ? line[column] : "";
            var (version, key) = (Text(needed[0]), Text(needed[1]));
            if (version == "" || key == "" || !key.All(char.IsAsciiLetterLower) || Day(Text(needed[2])) is not { } released)
                continue;
            found.Add(new()
            {
                System = system, Key = key, Label = $"{(system == SystemRelease.Debian ? "Debian" : "Ubuntu")} {version}", ReleasedOn = released, EndsOn = Day(Text(longer)) ?? Day(Text(needed[3])),
                IsLongTerm = offered is not null && version.EndsWith("LTS", StringComparison.Ordinal), IsOffered = offered?.Contains(key) == true,
            });
        }
        return [.. found.DistinctBy(r => r.Key)];
    }

    /// <summary>Blocks of lines such as "Dist: noble".</summary>
    public static HashSet<string> ReadOffered(string text) =>
        [.. text.Split('\n', StringSplitOptions.TrimEntries).Where(l => l.StartsWith("Dist:", StringComparison.Ordinal)).Select(l => l[5..].Trim())];

    public static List<SystemRelease> ReadCycles(string json, string system = SystemRelease.Proxmox, string label = "Proxmox VE")
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The list of releases of Proxmox has another form than before.");
        string Text(JsonElement cycle, string name) => cycle.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        return [.. from cycle in document.RootElement.EnumerateArray() where cycle.ValueKind == JsonValueKind.Object
                   let key = Text(cycle, "cycle") where key.Length is > 0 and < 4 && key.All(char.IsAsciiDigit)
                   let released = Day(Text(cycle, "releaseDate")) where released is not null
                   select new SystemRelease { System = system, Key = key, Label = $"{label} {key}", ReleasedOn = released.Value, EndsOn = Day(Text(cycle, "eol")) }]; // false as long as nobody said
    }

    private static DateOnly? Day(string text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
}
