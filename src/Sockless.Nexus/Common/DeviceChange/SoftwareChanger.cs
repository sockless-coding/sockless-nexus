using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>
/// The only way in which Nexus changes the software of a machine. It takes the same steps as <see cref="DeviceChanger"/>, but Nexus
/// can't reach the machine: its worker comes to ask. So the machine works out the preview, and compares it again before it starts.
/// </summary>
public sealed partial class SoftwareChanger(NexusDbContext db, TopologyReader topology)
{
    private const int MaxTargets = 200;

    /// <summary>It asks every minute or two.</summary>
    public static readonly TimeSpan Reachable = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan MaxClockError = TimeSpan.FromMinutes(10), LookingAt = TimeSpan.FromMinutes(10), Kept = TimeSpan.FromDays(365);

    /// <summary>Has the machine work out a preview. Nothing is changed.</summary>
    /// <exception cref="ChangeRefusedException" />
    public async Task<SoftwareJob> AskAsync(ClaimsPrincipal user, Guid sourceId, WorkAction action, IReadOnlyCollection<WorkTarget> targets, bool securityOnly, bool mayRestart, CancellationToken ct)
    {
        await ChangeRules.CheckAccountAsync(db, user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        var source = await SourceAsync(sourceId, ct);
        if (await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.SourceId == sourceId, ct) is not { WorkAskedAt: { } asked } || DateTimeOffset.UtcNow - asked > Reachable)
            throw new ChangeRefusedException($"{source.Name} didn't ask for work lately. It may be off.");
        if ((await OpenAsync(sourceId, ct)).FirstOrDefault() is { } other)
        {
            // Somebody walked away from a preview. That must not block the machine.
            if (other.State != JobState.Planned || (other.By != user.Identity!.Name && DateTimeOffset.UtcNow - other.PlannedAt < LookingAt))
                throw new ChangeRefusedException($"Something else is going on there already: {other.Summary}, by {other.By}.");
            End(other, JobState.Cancelled, "Another preview was asked for.");
        }
        if (action is WorkAction.Install or WorkAction.Update or WorkAction.Remove)
            await CheckTargetsAsync(sourceId, action, targets, ct);
        var (device, notes) = await AboutAsync(sourceId, stops: action == WorkAction.Restart || mayRestart, ct);
        var job = new SoftwareJob
        {
            SourceId = sourceId, DeviceId = device?.Id, Machine = device?.Name ?? source.Name, By = user.Identity!.Name!, Action = action, SecurityOnly = securityOnly, MayRestart = mayRestart,
            Targets = action is WorkAction.UpdateAll or WorkAction.Restart ? [] : [.. targets], Notes = notes,
        };
        db.SoftwareJobs.Add(job);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return job;
    }

    private async Task CheckTargetsAsync(Guid sourceId, WorkAction action, IReadOnlyCollection<WorkTarget> targets, CancellationToken ct)
    {
        if (targets.Count is 0 or > MaxTargets)
            throw new ChangeRefusedException(targets.Count == 0 ? "Choose something first." : $"Choose at most {MaxTargets} at once.");
        var ids = targets.Select(t => t.Id).ToList();
        var known = await db.Software.AsNoTracking().Where(i => i.SourceId == sourceId && ids.Contains(i.ItemId)).ToListAsync(ct);
        foreach (var target in targets)
        {
            var item = known.Find(i => i.ItemId == target.Id && i.Form == target.Form);
            if (action == WorkAction.Install && (!ItemId().IsMatch(target.Id) || target.Form == SoftwareForm.SystemUpdate))
                throw new ChangeRefusedException("That is not the name of a package, or an id of winget.");
            if (action == WorkAction.Install && item is not null)
                throw new ChangeRefusedException($"{target.Id} is installed already.");
            if (action != WorkAction.Install && item is not { IsManaged: true })
                throw new ChangeRefusedException($"The machine can't change {item?.Name ?? target.Id} by itself.");
        }
    }

    /// <summary>A person confirmed the preview. The machine does it when it asks again.</summary>
    /// <exception cref="ChangeRefusedException" />
    public async Task ConfirmAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        await ChangeRules.CheckAccountAsync(db, user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        if (await db.SoftwareJobs.FirstOrDefaultAsync(j => j.Id == id, ct) is not { SourceId: { } sourceId } job || job.State != JobState.Planned)
            throw new ChangeRefusedException("This doesn't wait for a confirmation any more.");
        if (job.By != user.Identity!.Name)
            throw new ChangeRefusedException($"{job.By} made this preview. Make your own.");
        if (DateTimeOffset.UtcNow - job.PlannedAt > SoftwareJob.Lifetime)
            throw new ChangeRefusedException("This preview is too old. Make a new one.");
        await SourceAsync(sourceId, ct);
        await AboutAsync(sourceId, stops: job.Action == WorkAction.Restart || job.MayRestart, ct);
        (job.State, job.ConfirmedAt, job.Until) = (JobState.Confirmed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + SoftwareJob.Lifetime);
        db.Record(user, "software.confirmed", job.Machine, null, new { job.Summary, Changes = job.Changes.Count });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Works as long as the machine hasn't started.</summary>
    /// <exception cref="ChangeRefusedException" />
    public async Task CancelAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        if (!user.Can(Capabilities.ChangeDevices) || await db.SoftwareJobs.FirstOrDefaultAsync(j => j.Id == id, ct) is not { State: JobState.Asked or JobState.Planned or JobState.Confirmed } job)
            throw new ChangeRefusedException("It has started already, or is over.");
        End(job, JobState.Cancelled, $"Cancelled by {user.Identity!.Name}.");
        db.Record(user, "software.cancelled", job.Machine, null, new { job.Summary });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>The worker of a machine says what became of the last order, and asks for the next one. Expects a transaction, and saves.</summary>
    /// <param name="result">Cleaned: it comes from the machine.</param>
    public async Task<WorkResponse> NextAsync(Agent agent, DateTimeOffset localTime, WorkResult? result, CancellationToken ct)
    {
        await db.LockAsync(NexusLock.Changes, ct);
        var now = DateTimeOffset.UtcNow;
        agent.WorkAskedAt = now;
        var open = await OpenAsync(agent.SourceId, ct);
        foreach (var job in open.Where(j => j.State is JobState.Running or JobState.Asked))
            if (result?.Id == job.Id)
                Take(job, result);
            else if (job.State == JobState.Running)
                // The worker does one thing at a time, and remembers what it started, also through a power cut.
                Finish(job, JobState.Failed, "It never arrived at the machine. Nothing was changed.");
        await db.SaveChangesAsync(ct);

        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == agent.SourceId, ct) is not { Enabled: true, ChangesEnabled: true } source)
            return new(null, null);
        if (open.Find(j => j.State == JobState.Confirmed) is { } confirmed)
        {
            (confirmed.State, confirmed.StartedAt) = (JobState.Running, now);
            await db.SaveChangesAsync(ct);
            return new(Order(confirmed, WorkStep.Apply), null);
        }
        if (open.Find(j => j.State == JobState.Asked) is { } asked)
            return new(Order(asked, WorkStep.Plan), null);
        if (open.Find(j => j.State == JobState.Planned) is { } planned)
            return new(null, now - planned.PlannedAt < LookingAt ? 3 : null);
        return await ByRuleAsync(source, localTime, now, ct) is { } started ? new(Order(started, WorkStep.Apply), null) : new(null, null);
    }

    private static WorkOrder Order(SoftwareJob job, WorkStep step) => new(job.Id, step, job.Action)
    {
        Targets = job.Targets, SecurityOnly = job.SecurityOnly, MayRestart = job.MayRestart, Expected = step == WorkStep.Apply && job.RuleId is null ? job.Changes : null, Until = job.Until,
    };

    /// <summary>The one change without a person at that moment. One confirmed the rule before, and it only brings updates.</summary>
    private async Task<SoftwareJob?> ByRuleAsync(Source source, DateTimeOffset localTime, DateTimeOffset now, CancellationToken ct)
    {
        if ((localTime - now).Duration() > MaxClockError) // it can't say what time it is
            return null;
        foreach (var rule in await db.UpdateRules.AsNoTracking().Where(r => r.ConfirmedAt != null && r.Machines.Contains(source.Id)).OrderBy(r => r.Id).ToListAsync(ct))
        {
            if (rule.WindowAt(localTime) is not { } window || await db.SoftwareJobs.AnyAsync(j => j.SourceId == source.Id && j.RuleId == rule.Id && j.WindowStart == window, ct))
                continue;
            var (mayRestart, device, notes) = (rule.MayRestart, (Device?)null, new List<string>());
            try
            {
                (device, notes) = await AboutAsync(source.Id, mayRestart, ct);
            }
            catch (ChangeRefusedException e)
            {
                (device, notes) = await AboutAsync(source.Id, stops: false, ct);
                (mayRestart, notes) = (false, [.. notes, $"It doesn't restart by itself. {e.Message}"]);
            }
            var job = new SoftwareJob
            {
                SourceId = source.Id, DeviceId = device?.Id, Machine = device?.Name ?? source.Name, By = $"{rule.ConfirmedBy}, with the rule {rule.Name}", Action = WorkAction.UpdateAll,
                SecurityOnly = rule.SecurityOnly, MayRestart = mayRestart, RuleId = rule.Id, WindowStart = window, Until = window.AddHours(rule.Hours), State = JobState.Running, StartedAt = now, Notes = notes,
            };
            db.SoftwareJobs.Add(job);
            await db.SaveChangesAsync(ct);
            return job;
        }
        return null;
    }

    private void Take(SoftwareJob job, WorkResult result)
    {
        var now = DateTimeOffset.UtcNow;
        if (job.State == JobState.Asked)
        {
            if (result.Outcome != WorkOutcome.Planned)
                End(job, JobState.Failed, $"Nothing was changed. {result.Message}");
            else if (result.Changes.Count == 0)
                End(job, JobState.Cancelled, "There is nothing to do.");
            else
                (job.State, job.PlannedAt, job.Changes) = (JobState.Planned, now, result.Changes);
            return;
        }
        if (result.Outcome != WorkOutcome.Refused)
            job.Changes = result.Changes;
        job.Restarted = result.Restarting;
        var (state, message) = result.Outcome switch
        {
            WorkOutcome.Applied => (JobState.Applied, result.Message),
            WorkOutcome.Partial => (JobState.Partial, result.Message),
            WorkOutcome.Refused => (JobState.Failed, $"Nothing was changed. {result.Message}"),
            _ => (JobState.Unknown, $"{result.Message} Nexus doesn't try it again by itself. The list of software shows what is there now."),
        };
        Finish(job, state, message);
    }

    /// <summary>It was confirmed, so what became of it is written down.</summary>
    private void Finish(SoftwareJob job, JobState state, string? message)
    {
        End(job, state, message);
        if (state == JobState.Applied && job.Changes.Count == 0)
            return; // a rule that found nothing to do
        db.Audit.Add(AuditEntry.For(job.By, $"software.{state.ToString().ToLowerInvariant()}", job.Machine, null, new { job.Summary, Changes = job.Changes.Take(200).Select(c => $"{c.Name} {c.From ?? "–"} → {c.To ?? "–"}").ToArray(), job.Message, job.Restarted }));
        db.Events.Add(new() { Kind = EventKind.Changed, DeviceId = job.DeviceId, Subject = job.Machine, Text = $"{job.Summary}, by {job.By}: {state.Label().ToLowerInvariant()}" });
    }

    private static void End(SoftwareJob job, JobState state, string? message) => (job.State, job.Message, job.EndedAt) = (state, message, DateTimeOffset.UtcNow);

    /// <summary>Without those that nobody waits for any more.</summary>
    private async Task<List<SoftwareJob>> OpenAsync(Guid sourceId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var old = now - Kept;
        await db.SoftwareJobs.Where(j => j.SourceId == sourceId && j.AskedAt < old).ExecuteDeleteAsync(ct);
        var open = await db.SoftwareJobs.Where(j => j.SourceId == sourceId && (j.State == JobState.Asked || j.State == JobState.Planned || j.State == JobState.Confirmed || j.State == JobState.Running)).OrderBy(j => j.AskedAt).ToListAsync(ct);
        foreach (var job in open)
            if (job.State == JobState.Asked && now - job.AskedAt > SoftwareJob.Lifetime)
                End(job, JobState.Failed, "The machine didn't ask in time. Nothing was changed.");
            else if (job.State == JobState.Planned && now - job.PlannedAt > SoftwareJob.Lifetime)
                End(job, JobState.Cancelled, "Nobody confirmed it.");
            else if (job.State == JobState.Confirmed && now > job.Until)
                Finish(job, JobState.Failed, "The machine didn't ask in time. Nothing was changed.");
        return [.. open.Where(j => j.IsOpen)];
    }

    private async Task<Source> SourceAsync(Guid sourceId, CancellationToken ct) =>
        await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId && s.Kind == SourceKind.Agent, ct) is { Enabled: true, ChangesEnabled: true } source ? source
            : throw new ChangeRefusedException("Changing software is not turned on for this machine.");

    /// <param name="stops">It may restart, so nothing that Nexus or an Admin needs may be in it.</param>
    private async Task<(Device?, List<string> Notes)> AboutAsync(Guid sourceId, bool stops, CancellationToken ct)
    {
        var all = await topology.ReadAsync(ct);
        var device = all.Records.Find(r => r.SourceId == sourceId && r.Key == "host")?.DeviceId is { } id ? all.Devices.GetValueOrDefault(id) : null;
        if (device is null)
            return stops ? throw new ChangeRefusedException("Nexus doesn't know which device this is, so it can't say who needs it. Look in the review list.") : (null, []);
        var paths = await topology.ProtectAsync(all, ct);
        if (stops)
            return (device, ChangeRules.CheckStop(device, all, paths));
        return (device, paths.Devices.TryGetValue(device.Id, out var reason) ? [$"Take care: {device.Name} is protected. {reason} An update can restart services there."]
            : paths.Between.TryGetValue(device.Id, out var way) ? [$"Take care: {device.Name} is {way}. An update can restart services there."] : []);
    }

    /// <summary>A package of Debian, or an id of winget. The machine checks it again, and looks whether it exists.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}\z")]
    private static partial Regex ItemId();
}
