using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using static Sockless.Nexus.Features.Reports.ReportParts;

namespace Sockless.Nexus.Features.Reports;

/// <summary>What can go wrong, brought together from the pages that each show a part of it. Everything in it is how it is now.</summary>
public sealed class RiskReport(NexusDbContext db, BackupReader backups, OutageReader outages, IOptions<NexusOptions> options)
{
    /// <summary>What the lists of vulnerabilities say about one machine. Only what an update solves.</summary>
    private sealed record Holes(Guid Source, string Name, Guid? DeviceId, List<Finding> Found)
    {
        public int Exploited => Found.Where(f => f.IsExploited).Select(f => f.Cve).Distinct().Count();
        public int All => Found.Select(f => f.Cve).Distinct().Count();
        public int Of(Severity severity) => Found.Where(f => f.Severity == severity).Select(f => f.Cve).Distinct().Count();
    }

    /// <summary>The caller saves it.</summary>
    public async Task<Report> MakeAsync(DateTimeOffset now, string? by, CancellationToken ct)
    {
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.OpenedAt != null).OrderBy(a => a.FirstSeen).ToListAsync(ct);
        var read = await outages.ReadAsync(ct);
        var (holes, machines) = await HolesAsync(ct);
        return new()
        {
            Kind = ReportKind.Risks, From = now, To = now, MadeAt = now, By = by,
            Sections =
            [
                await ExposedAsync(read, holes, ct),
                machines,
                await ImagesAsync(read, ct),
                await BackupsAsync(backups, alerts, ct),
                Now("support", "Support and warranties that end", "None that Nexus knows of.", [.. alerts.Where(a => a.Kind is AlertKind.EndOfSupport or AlertKind.Warranty).Select(Row)]),
                WeakPoints(read, ct),
            ],
        };
    }

    private async Task<(List<Holes>, ReportSection)> HolesAsync(CancellationToken ct)
    {
        const string id = "vulnerabilities", title = "Machines with known vulnerabilities";
        if (!options.Value.VulnerabilityFeeds)
            return ([], Now(id, title, "Not known, because Nexus was set up not to read lists of vulnerabilities.", [], null));
        var read = await db.VulnerabilityFeeds.Where(f => f.ReadAt != null).Select(f => f.Name).ToListAsync(ct);
        var machines = await db.Machines.AsNoTracking().Join(db.Sources.Where(s => s.Enabled), m => m.SourceId, s => s.Id, (m, s) => new { Machine = m, s.Name }).ToListAsync(ct);
        var (compared, others) = (machines.Where(m => Vulnerabilities.FeedOf(m.Machine) is { } feed && read.Contains(feed)).ToList(), machines.Where(m => Vulnerabilities.FeedOf(m.Machine) is not { } feed || !read.Contains(feed)).Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase).ToList());
        var note = others.Count == 0 ? null : $"Not compared, because Nexus has no list for them yet: {Some(others, 10)}.";
        if (compared.Count == 0)
            return ([], Now(id, title, "Not known, because Nexus can't compare any machine with a list.", [], null) with { Note = note });

        var found = (await db.Findings.AsNoTracking().Where(f => f.Fixed != null).ToListAsync(ct)).ToLookup(f => f.SourceId);
        var devices = (await db.Records.Where(r => r.Key == "host" && r.DeviceId != null).Select(r => new { r.SourceId, r.DeviceId }).ToListAsync(ct)).ToLookup(r => r.SourceId, r => r.DeviceId);
        List<Holes> holes = [.. compared.Where(m => found.Contains(m.Machine.SourceId)).Select(m => new Holes(m.Machine.SourceId, m.Name, devices[m.Machine.SourceId].FirstOrDefault(), [.. found[m.Machine.SourceId]]))
            .OrderByDescending(h => h.Exploited).ThenByDescending(h => h.Of(Severity.Critical)).ThenByDescending(h => h.Of(Severity.High)).ThenByDescending(h => h.All).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)];
        return (holes, Now(id, title, "None that an update would solve.", [.. holes.Select(h => new ReportRow(h.Name, Words(h), null) { Link = $"/software/vulnerabilities?machine={h.Source}" })]) with { Note = note });

        static string Words(Holes holes)
        {
            List<string> parts = [];
            if (holes.Exploited > 0)
                parts.Add($"{holes.Exploited} used in attacks");
            foreach (var severity in (Severity[])[Severity.Critical, Severity.High])
                if (holes.Of(severity) is > 0 and var count)
                    parts.Add($"{count} {severity.Label().ToLowerInvariant()}");
            var worst = holes.Found.OrderByDescending(f => f.IsExploited).ThenByDescending(f => f.Severity).ThenByDescending(f => Labels.SortKey(f.Cve), StringComparer.Ordinal).First();
            return $"{holes.All} that an update solves{(parts.Count > 0 ? $", of which {string.Join(", ", parts)}" : "")}. Look at {worst.Cve} in {worst.Package} first.";
        }
    }

    /// <summary>What people outside can reach, those without a sign-in first. It says so when the machine behind it has known vulnerabilities.</summary>
    private async Task<ReportSection> ExposedAsync(OutageReader.Result read, List<Holes> holes, CancellationToken ct)
    {
        const string id = "exposed", title = "Reachable from the internet";
        if (!await db.Sources.AnyAsync(s => s.Kind == SourceKind.Gate, ct))
            return Now(id, title, "Not known, because Nexus doesn't read Sockless Gate.", [], null);
        var byDevice = holes.Where(h => h.DeviceId is not null).ToLookup(h => h.DeviceId!.Value);
        var rows = from site in read.Published.Sites
                   where site.Facts.IsEnabled
                   from entry in read.Published.Entries(site)
                   where entry.Access.IsOpen && entry.Destination is not null
                   let device = entry.Destination!.Device
                   let behind = device is null ? null : byDevice[device.Id].FirstOrDefault()
                   orderby entry.SignIn is not null, behind?.Exploited descending, behind?.All descending
                   select new ReportRow($"{site.Facts.Address}{entry.Path}", Words(entry, behind), null) { Link = $"/exposures/{site.Id}" };
        return Now(id, title, "Nothing that Sockless Gate publishes.", [.. rows]) with { Note = "Only what Sockless Gate publishes. Ports that the router forwards by itself are not in here." };

        static string Words(ExposureReader.Entry entry, Holes? behind)
        {
            var destination = entry.Destination!;
            var where = (destination.Container, destination.Device) switch
            {
                ({ } container, { } device) => $"{container.Name} on {device.Name}",
                ({ } container, null) => container.Name,
                (null, { } device) => device.Name,
                _ => "something that Nexus doesn't know",
            };
            return $"Who gets in: {entry.Access.Name.OrNull() ?? "not known"}, {(entry.SignIn is { } service ? $"after a sign-in with {service}" : "without a sign-in in front")}. Leads to {where}.{(behind is null ? "" : $" {behind.Name} has {behind.All} known {(behind.All == 1 ? "vulnerability" : "vulnerabilities")}{(behind.Exploited > 0 ? $", {behind.Exploited} used in attacks" : "")}.")}";
        }
    }

    /// <summary>Only of containers that run.</summary>
    private async Task<ReportSection> ImagesAsync(OutageReader.Result read, CancellationToken ct)
    {
        const string id = "images", title = "Container images with known vulnerabilities";
        var scans = (await db.ImageScans.AsNoTracking().ToListAsync(ct)).ToDictionary(s => (s.SourceId, s.ImageId));
        if (scans.Count == 0)
            return Now(id, title, "Not known, because Nexus has no scans from Sockless Port.", [], null);
        var used = (from host in read.Published.Hosts
                    where host.MissingSince is null
                    from container in host.Facts.Containers
                    where container.IsRunning
                    group container.Name by (host.SourceId, Id: container.ImageId ?? "") into image
                    select (Scan: scans.GetValueOrDefault(image.Key), Containers: image.Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList())).ToList();
        var unscanned = used.Where(u => u.Scan is null).SelectMany(u => u.Containers).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList();
        var rows = from image in used
                   where image.Scan is not null
                   let facts = image.Scan.Facts
                   let found = facts.Findings.DistinctBy(f => f.Id).ToList()
                   where found.Count > 0 || facts.IsEndOfLife
                   let critical = found.Count(f => f.Severity == Severity.Critical)
                   orderby critical descending, found.Count descending
                   select new ReportRow(facts.Name ?? image.Containers[0], $"{(found.Count == 0 ? "None that a newer image solves" : $"{found.Count} that a newer image may solve{(critical > 0 ? $", of which {critical} critical" : "")}")}.{(facts.IsEndOfLife ? " Its system gets no fixes any more." : "")} Used by {Some(image.Containers, 5)}.", facts.ScannedAt) { Link = $"/software/images/{image.Scan.Id}" };
        return Now(id, title, "None that a newer image would solve.", [.. rows]) with { Note = unscanned.Count == 0 ? null : $"Not scanned: {Some(unscanned, 10)}." };
    }

    private static ReportSection WeakPoints(OutageReader.Result read, CancellationToken ct)
    {
        List<string> notes = [read.KnowsPower ? "Power only counts where it was entered, or where a switch gives it." : "No power cables have been entered, so a UPS or power strip that everything hangs from is not in here."];
        if (read.Unplaced is > 0 and var unplaced)
            notes.Add($"{(unplaced == 1 ? "1 device has" : $"{unplaced} devices have")} no known place in the network, and what they need is not counted.");
        return Now("weak", "Devices that others need", "Nothing depends on anything, as far as Nexus knows.",
            [.. read.WeakPoints(ct).Select(w => new ReportRow(w.Device.Name, Loses(w, 3), null) { DeviceId = w.Device.Id, Link = $"/devices/{w.Device.Id}/outage" })]) with { Note = string.Join(" ", notes) };
    }

    /// <summary>What is gone without it.</summary>
    /// <param name="names">How many to call by name.</param>
    public static string Loses(OutageReader.WeakPoint point, int names)
    {
        List<string> parts = [];
        if (point.Outage.Off.Count > 0)
            parts.Add($"Goes off with it: {Some(point.Outage.Off.Select(l => l.Device.Name), names)}.");
        if (point.Outage.CutOff.Count > 0)
            parts.Add($"Loses the network: {Some(point.Outage.CutOff.Select(l => l.Device.Name), names)}.");
        if (point.TakesRouter)
            parts.Add("Without it, there is no router, so no internet.");
        if (point.Sites > 0)
            parts.Add(point.Sites == 1 ? "1 site stops." : $"{point.Sites} sites stop.");
        if (point.TakesNexus)
            parts.Add("Nexus itself is gone too.");
        return string.Join(" ", parts);
    }
}
