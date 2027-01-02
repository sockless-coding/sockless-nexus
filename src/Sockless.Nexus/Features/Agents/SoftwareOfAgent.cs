using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>What an agent says about software. It is input from a stranger: cleaned here, and never used to decide what is protected.</summary>
internal static class SoftwareOfAgent
{
    private const int MaxItems = 10_000, MaxChanges = 2_000, MaxTroubles = 200, MaxOwners = 50;

    /// <summary>Stores a whole list. Expects a transaction that holds <see cref="NexusLock.Inventory"/>, and saves.</summary>
    public static async Task SaveAsync(NexusDbContext db, Guid sourceId, SoftwareReport report, string? hash, CancellationToken ct)
    {
        var items = report.Items.OfType<SoftwareItemReport>().Take(MaxItems).Where(i => Enum.IsDefined(i.Form)).Select(i => (Id: AgentRequest.Clean(i.Id), Item: i)).Where(x => x.Id is not null).DistinctBy(x => (x.Item.Form, x.Id)).ToList();
        var machine = await db.Machines.FirstOrDefaultAsync(m => m.SourceId == sourceId, ct);
        var isFirst = machine is null;
        if (machine is null)
            db.Machines.Add(machine = new() { SourceId = sourceId });
        (machine.Hash, machine.System, machine.Release, machine.IsServer) = (AgentRequest.Clean(hash) ?? "", AgentRequest.Clean(report.System) ?? "", AgentRequest.Clean(report.Release) ?? "", report.IsServer);
        (machine.CheckedAt, machine.RestartNeeded, machine.ReadAt) = (report.CheckedAt?.ToUniversalTime(), report.RestartNeeded, DateTimeOffset.UtcNow);
        machine.Troubles = report.Troubles?.OfType<SoftwareTrouble>().Where(t => Enum.IsDefined(t.Kind)).Take(MaxTroubles).Select(t => new SoftwareTrouble(t.Kind, AgentRequest.Clean(t.Subject) ?? "?")
        {
            Detail = AgentRequest.Clean(t.Detail), User = AgentRequest.Clean(t.User), Code = AgentRequest.Clean(t.Code), LastAt = t.LastAt?.ToUniversalTime(), Times = Math.Max(1, t.Times),
        }).ToList();

        var before = await db.Software.Where(i => i.SourceId == sourceId).ToDictionaryAsync(i => (i.Form, i.ItemId), ct);
        // An agent that is new enough to list them didn't see them being installed.
        var knewStore = before.Keys.Any(k => k.Form == SoftwareForm.StoreApp);
        List<string> added = [], updated = [];
        foreach (var (id, item) in items)
        {
            var (name, version) = (AgentRequest.Clean(item.Name) ?? id!, AgentRequest.Clean(item.Version));
            if (!before.Remove((item.Form, id!), out var row))
            {
                db.Software.Add(row = new() { SourceId = sourceId, Form = item.Form, ItemId = id! });
                if (version is not null && !IsPrivate(item.Form) && (knewStore || item.Form != SoftwareForm.StoreApp))
                    added.Add(name);
            }
            else if (row.Version != version && !IsPrivate(item.Form))
                updated.Add($"{name} to {version}");
            (row.Name, row.Version, row.Source, row.SourceVersion) = (name, version, AgentRequest.Clean(item.Source), AgentRequest.Clean(item.SourceVersion));
            (row.Available, row.IsSecurity, row.IsManaged) = (AgentRequest.Clean(item.Available), item.IsSecurity, item.IsManaged);
            row.User = AgentRequest.Clean(item.User);
            var owners = item.Form != SoftwareForm.StoreApp ? null : item.Owners?.OfType<SoftwareOwner>().Take(MaxOwners).Select(o => (Sid: AgentRequest.Clean(o.Sid), Account: AgentRequest.Clean(o.Account))).Where(o => o.Sid is not null).Select(o => new SoftwareOwner(o.Sid!, o.Account ?? o.Sid!)).ToList();
            if (!(row.Owners ?? []).SequenceEqual(owners ?? []) || row.Owners is null != owners is null)
                row.Owners = owners;
        }
        db.Software.RemoveRange(before.Values);

        var removed = before.Values.Where(i => i.Version is not null && !IsPrivate(i.Form)).Select(i => i.Name).ToList();
        if (!isFirst && added.Count + updated.Count + removed.Count > 0)
        {
            var device = await db.Records.Where(r => r.SourceId == sourceId && r.Key == "host").Join(db.Devices, r => r.DeviceId, d => (Guid?)d.Id, (r, d) => d).FirstOrDefaultAsync(ct);
            string[] parts = [Some("Updated", updated), Some("Installed", added), Some("Removed", removed)];
            db.Events.Add(new() { Kind = EventKind.Software, DeviceId = device?.Id, Subject = device?.Name ?? "", Text = string.Join(". ", parts.Where(p => p != "")) });
        }
        await db.SaveChangesAsync(ct);
        await VulnerabilityMatcher.MatchAsync(db, sourceId, ct);

        // Viewers can read the history, but not what one user has.
        static bool IsPrivate(SoftwareForm form) => form == SoftwareForm.UserApplication;
        static string Some(string what, List<string> names) => names.Count == 0 ? "" : $"{what}: {string.Join(", ", names.Take(4))}{(names.Count > 4 ? $" and {names.Count - 4} more" : "")}";
    }

    public static WorkResult? Clean(WorkResult? result) => result is null || !Enum.IsDefined(result.Outcome) ? null : new(result.Id, result.Outcome)
    {
        Message = AgentRequest.Clean(result.Message), Restarting = result.Restarting, ShuttingDown = result.ShuttingDown,
        Changes = [.. result.Changes.OfType<PlannedChange>().Take(MaxChanges).Where(c => Enum.IsDefined(c.Form)).Select(c =>
            new PlannedChange(AgentRequest.Clean(c.Id) ?? "?", AgentRequest.Clean(c.Name) ?? "?", c.Form, AgentRequest.Clean(c.From), AgentRequest.Clean(c.To)) { IsSecurity = c.IsSecurity, User = AgentRequest.Clean(c.User) })],
    };
}
