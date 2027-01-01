namespace Sockless.Nexus.Domain;

/// <summary>A release of an operating system, from the list of who makes it. Only those that are out, or have a date for it.</summary>
public sealed class SystemRelease
{
    public const string Debian = "debian", Ubuntu = "ubuntu", Proxmox = "proxmox", ProxmoxBackup = "proxmox-backup";

    /// <summary>All of them are always read, so that it shows nothing about what is here.</summary>
    public static readonly string[] Systems = [Debian, Ubuntu, Proxmox, ProxmoxBackup];

    /// <summary>The name in <see cref="VulnerabilityFeed"/>, which remembers when each list was read.</summary>
    public static string FeedOf(string system) => $"releases:{system}";

    public string System { get; init; } = "";

    /// <summary>The code name, such as bookworm. For Proxmox the number, such as 9.</summary>
    public string Key { get; init; } = "";

    /// <summary>For people, such as Debian 13.</summary>
    public string Label { get; init; } = "";
    public DateOnly ReleasedOn { get; init; }

    /// <summary>The last day of free security updates, with the long term support of Debian in it. Null when nobody said yet.</summary>
    public DateOnly? EndsOn { get; init; }

    /// <summary>Only for Ubuntu: one with long support, which only goes to the next one of these.</summary>
    public bool IsLongTerm { get; init; }

    /// <summary>Only for Ubuntu: its own upgrade tool offers it to the one with long support before it. That takes until some months after the release.</summary>
    public bool IsOffered { get; init; }
}

/// <summary>Where a machine stands.</summary>
/// <param name="Next">The release to go to. Never one further: none of these systems supports skipping one.</param>
/// <param name="Today">When this was worked out.</param>
public sealed record ReleaseState(SystemRelease Current, SystemRelease? Next, DateOnly Today)
{
    /// <summary>Going to another release takes some planning.</summary>
    private const int NearDays = 90;

    public bool HasEnded => Current.EndsOn < Today;
    public bool EndsSoon => !HasEnded && Current.EndsOn <= Today.AddDays(NearDays);

    /// <summary>How its makers say that it has to be done.</summary>
    public string? Guide => Next?.System switch
    {
        SystemRelease.Debian => $"https://www.debian.org/releases/{Next.Key}/releasenotes",
        SystemRelease.Ubuntu => "https://ubuntu.com/server/docs/how-to/software/upgrade-your-release/",
        SystemRelease.Proxmox => $"https://pve.proxmox.com/wiki/Upgrade_from_{Current.Key}_to_{Next.Key}",
        SystemRelease.ProxmoxBackup => $"https://pbs.proxmox.com/wiki/Upgrade_from_{Current.Key}_to_{Next.Key}",
        _ => null,
    };
}

public static class SystemReleases
{
    /// <summary>Packages that make a Debian into something else, which has releases of its own.</summary>
    public const string ProxmoxVe = "pve-manager", ProxmoxBackup = "proxmox-backup-server";
    public static readonly string[] Makers = [ProxmoxVe, ProxmoxBackup, "pmg-api"];

    /// <param name="makers">Those of <see cref="Makers"/> that are installed, with their versions.</param>
    /// <returns>Null when Nexus knows nothing about the release, such as one that isn't out yet.</returns>
    public static ReleaseState? Of(MachineSoftware machine, IReadOnlyDictionary<string, string> makers, IEnumerable<SystemRelease> all, DateOnly today)
    {
        // Proxmox says that it is Debian, but upgrading it like one breaks it.
        var (system, key) = makers.TryGetValue(ProxmoxVe, out var version) ? (SystemRelease.Proxmox, version.Split('.')[0])
            : makers.TryGetValue(ProxmoxBackup, out version) ? (SystemRelease.ProxmoxBackup, version.Split('.')[0]) : makers.Count > 0 ? ("", "") : (machine.System, machine.Release);
        return Of(system, key, all, today);
    }

    /// <param name="key">As in <see cref="SystemRelease.Key"/>.</param>
    public static ReleaseState? Of(string system, string key, IEnumerable<SystemRelease> all, DateOnly today)
    {
        var releases = all.Where(r => r.System == system && r.ReleasedOn <= today).OrderBy(r => r.ReleasedOn).ToList();
        if (releases.Find(r => r.Key == key) is not { } current)
            return null;
        var later = releases.Where(r => r.ReleasedOn > current.ReleasedOn);
        var next = system != SystemRelease.Ubuntu ? later.FirstOrDefault()
            : current.IsLongTerm ? later.FirstOrDefault(r => r.IsLongTerm) is { IsOffered: true } offered ? offered : null
            : later.FirstOrDefault(r => r.EndsOn is null || r.EndsOn >= today); // one without long support can be over before the next is installed
        return new(current, next, today);
    }
}
