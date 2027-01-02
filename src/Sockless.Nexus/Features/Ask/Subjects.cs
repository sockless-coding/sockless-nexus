using System.Security.Claims;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Ask;

/// <param name="Title">What it is, for people.</param>
/// <param name="Sends">What the model gets to see of it, for people.</param>
/// <param name="Link">The page about it, if there is one that this person may open.</param>
/// <param name="Facts">For the model.</param>
public sealed record Subject(string Title, string Sends, string? Link, string Facts);

/// <summary>Things on other pages that a person can have explained. Each asks for the same role as the page that shows it.</summary>
public sealed class Subjects(NexusDbContext db, SecretVault vault, Lookups lookups)
{
    private const int MaxFacts = 9000, MaxLog = 80;

    /// <returns>Null when there is no such thing, or this person may not see it.</returns>
    public async Task<Subject?> FindAsync(ClaimsPrincipal user, QuestionAbout about, string? id, CancellationToken ct)
    {
        var found = about switch
        {
            QuestionAbout.Alert when Guid.TryParse(id, out var alert) => await AlertAsync(user, alert, ct),
            QuestionAbout.Configuration when Guid.TryParse(id, out var backup) && user.Can(Capabilities.ManageSources) => await ConfigurationAsync(backup, ct),
            QuestionAbout.Job when Guid.TryParse(id, out var job) && user.Can(Capabilities.RunCollections) => await JobAsync(job, ct),
            QuestionAbout.Advisory when id is not null && user.Can(Capabilities.RunCollections) => await AdvisoryAsync(id, ct),
            _ => null,
        };
        return found is { Facts.Length: > MaxFacts } ? found with { Facts = found.Facts[..MaxFacts] + "\n(The rest was left out.)" } : found;
    }

    private async Task<Subject?> AlertAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (await db.Alerts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.OpenedAt != null, ct) is not { } alert)
            return null;
        var text = new StringBuilder($"A problem that Nexus found.\nKind: {alert.Kind.Label()}\nTitle: {LanguageModel.Line(alert.Title)}\nMessage: {LanguageModel.Line(alert.Message, 1000)}\nSince: {Labels.Time(alert.FirstSeen)} UTC. It is now {Labels.Time(DateTimeOffset.UtcNow)}.\n");
        // For most kinds it is a device, and for an agent its source.
        var device = await db.Records.Where(r => r.SourceId == alert.SubjectId && r.Key == "host").Select(r => r.DeviceId).FirstOrDefaultAsync(ct) ?? alert.SubjectId;
        if (await lookups.AboutAsync(device, ct) is { } known)
        {
            text.Append($"\nThe device that it is about:\n{known}\n\nWhat happened to it, the newest first:\n");
            foreach (var e in await db.Events.AsNoTracking().Where(e => e.DeviceId == device).OrderByDescending(e => e.At).Take(15).ToListAsync(ct))
                text.Append($"- {Labels.Time(e.At)} {LanguageModel.Line(e.Text, 300)}\n");
        }
        return new(alert.Title, "The problem, what Nexus knows about the device, and what happened to it lately.", alert.Link(user), text.ToString());
    }

    private async Task<Subject?> ConfigurationAsync(Guid id, CancellationToken ct)
    {
        if (await ConfigDifference.ReadAsync(db, vault, id, ct) is not { Before: { } before } difference)
            return null;
        var (source, copy) = (difference.Source, difference.Copy);
        var text = new StringBuilder($"The configuration of {LanguageModel.Line(source.Name)} ({source.Kind.Label()}) changed between {Labels.Time(before.CheckedAt)} and {Labels.Time(copy.TakenAt)} UTC.\n{ConfigText.Hidden} stands for a password or key that Nexus hides. A line that changed but looks the same has a hidden part that changed.\n");
        if (copy.Note is { } note)
            text.Append($"What the device says about its last change: {LanguageModel.Line(note, 300)}\n");
        foreach (var change in difference.Changes)
            text.Append($"Changed through Nexus: {LanguageModel.Line(change.Summary)}\n");
        foreach (var hunk in difference.Hunks)
        {
            text.Append($"\nIn {(hunk.Path == "" ? "the whole" : LanguageModel.Line(hunk.Path))}:\n");
            foreach (var (change, line) in hunk.Lines)
                text.Append($"{change switch { LineChange.Removed => "-", LineChange.Added => "+", _ => " " }} {LanguageModel.Line(line, 300)}\n");
        }
        return new($"What changed in {source.Name}", "The lines that changed and a few around them, as that page shows them. What looks like a password or key is hidden, but Nexus can't know every one.", $"/sources/{source.Id}/backups/{copy.Id}", text.ToString());
    }

    private async Task<Subject?> JobAsync(Guid id, CancellationToken ct)
    {
        if (await db.SoftwareJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id && !(j.State == JobState.Asked || j.State == JobState.Planned || j.State == JobState.Confirmed || j.State == JobState.Running), ct) is not { } job)
            return null;
        var log = await db.SoftwareLogs.AsNoTracking().Where(l => l.JobId == id).Select(l => l.Lines).FirstOrDefaultAsync(ct) ?? [];
        var system = await db.Machines.AsNoTracking().Where(m => m.SourceId == job.SourceId).Select(m => m.System + " " + m.Release).FirstOrDefaultAsync(ct);
        var text = new StringBuilder($"A change of software through Nexus.\nWhat: {LanguageModel.Line(job.Summary)}\nMachine: {LanguageModel.Line(job.Machine)}{(system is null ? "" : $", {LanguageModel.Line(system)}")}\nHow it ended: {job.State.Label()}\nMessage: {LanguageModel.Line(job.Message ?? "none", 1000)}\n");
        if (job.Changes.Count > 0)
            text.Append($"Planned: {string.Join(", ", job.Changes.Take(30).Select(c => LanguageModel.Line($"{c.Name} {c.From ?? "new"} to {c.To ?? "removed"}", 120)))}\n");
        if (log.Count > 0)
            text.Append($"The last lines that the machine said:\n{string.Join('\n', log.TakeLast(MaxLog).Select(l => LanguageModel.Line(l, 250)))}\n");
        return new($"{job.Summary}: {job.State.Label().ToLowerInvariant()}", "What was planned, how it ended, and the last lines that the machine said.", $"/software/jobs/{job.Id}", text.ToString());
    }

    private async Task<Subject?> AdvisoryAsync(string url, CancellationToken ct)
    {
        if (await db.Advisories.AsNoTracking().FirstOrDefaultAsync(a => a.Url == url, ct) is not { } advisory)
            return null;
        var text = new StringBuilder($"An advisory of {advisory.Publisher}, published {advisory.PublishedAt:yyyy-MM-dd}.\nTitle: {LanguageModel.Line(advisory.Title, 300)}\nSummary: {LanguageModel.Line(advisory.Summary, 3000)}\nVulnerabilities in it: {(advisory.Cves.Count == 0 ? "none named" : string.Join(", ", advisory.Cves.Take(40)))}\n\nWhat Nexus found here itself:\n");
        var here = await db.Findings.AsNoTracking().Where(f => advisory.Cves.Contains(f.Cve)).Join(db.Sources, f => f.SourceId, s => s.Id, (f, s) => new { f.Cve, f.Package, s.Name }).Take(40).ToListAsync(ct);
        foreach (var found in here)
            text.Append($"- {found.Name} has {found.Cve} in {found.Package}\n");
        var images = (await db.ImageScans.AsNoTracking().ToListAsync(ct)).Where(s => s.Facts.Findings.Exists(f => advisory.Cves.Contains(f.Id))).ToList();
        foreach (var image in images.Take(20))
            text.Append($"- The container image {LanguageModel.Line(image.Facts.Name ?? "without a name")} has one of them\n");
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).Where(d => d.Status != DeviceStatus.Retired).ToListAsync(ct);
        var makers = Advisories.MakersOf(devices.Select(d => d.Manufacturer)).Where(m => Advisories.Names(advisory.Title, m)).ToList();
        foreach (var device in devices.Where(d => makers.Exists(m => d.Manufacturer!= null && Advisories.Names(d.Manufacturer, m))).Take(20))
            text.Append($"- A device of a maker in the title: {LanguageModel.Line($"{device.Name}, {device.KindName}, {device.Manufacturer} {device.Model}, software {device.Software ?? "not known"}", 300)}\n");
        if (here.Count + images.Count + makers.Count == 0)
            text.Append("- Nothing. That doesn't mean that nothing here is affected.\n");
        return new(advisory.Title, "The advisory, and which machines, images and devices here may have to do with it.", "/software/advisories", text.ToString());
    }
}
