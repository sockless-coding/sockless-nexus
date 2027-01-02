using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>What a person asks of one machine.</summary>
public sealed record SoftwareRequest(Guid SourceId, WorkAction Action)
{
    public IReadOnlyCollection<WorkTarget> Targets { get; init; } = [];
    public bool SecurityOnly { get; init; }
    public bool MayRestart { get; init; }
}

/// <summary>How a device can be woken: a machine with an agent in the same network sends the packet.</summary>
/// <param name="IsSure">The device has an address in that network. Otherwise its address isn't known, and this is worth a try.</param>
public sealed record WakeWay(Guid SourceId, string Sender, WakeTarget Target, bool IsSure)
{
    /// <summary>For a form.</summary>
    public string Value => $"{SourceId}|{Target.Mac}|{Target.Network}";
}

/// <summary>
/// The only way in which Nexus changes the software of a machine, shuts it down, or has it wake another device. It takes the same steps as <see cref="DeviceChanger"/>, but Nexus
/// can't reach the machine: its worker comes to ask. So the machine works out the preview, and compares it again before it starts.
/// </summary>
public sealed partial class SoftwareChanger(NexusDbContext db, TopologyReader topology, OutageReader outages, IOptions<NexusOptions> options)
{
    private const int MaxTargets = 200;

    /// <summary>In one change. The confirmation names each of them in an address, which can't be endless.</summary>
    public const int MaxMachines = 50;

    /// <summary>It asks every minute or two.</summary>
    public static readonly TimeSpan Reachable = TimeSpan.FromMinutes(10);

    /// <summary>
    /// For a UPS that runs on its battery. What it said longer ago doesn't count, a machine gets some time to go off before the one that
    /// it depends on follows, and nobody waits for the others forever.
    /// </summary>
    private static readonly TimeSpan BatteryFresh = TimeSpan.FromMinutes(5), GoingOff = TimeSpan.FromMinutes(1), WaitForOthers = TimeSpan.FromMinutes(5);
    private const int BatteryTries = 3;

    private static readonly TimeSpan MaxClockError = TimeSpan.FromMinutes(10), LookingAt = TimeSpan.FromMinutes(10), Kept = TimeSpan.FromDays(365);

    /// <summary>Has the machine work out a preview. Nothing is changed.</summary>
    /// <exception cref="ChangeRefusedException" />
    public async Task<SoftwareJob> AskAsync(ClaimsPrincipal user, Guid sourceId, WorkAction action, IReadOnlyCollection<WorkTarget> targets, bool securityOnly, bool mayRestart, CancellationToken ct)
    {
        await ChangeRules.CheckAccountAsync(db, options.Value, user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        var job = await AddAsync(user, new(sourceId, action) { Targets = targets, SecurityOnly = securityOnly, MayRestart = mayRestart }, await WaysAsync(ct), null, [], ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return job;
    }

    /// <summary>
    /// The same for several machines at once. Each works out its own preview. One that can't take part is left out and says why, so that
    /// it doesn't stop the others.
    /// </summary>
    /// <returns>The id that their jobs share.</returns>
    /// <exception cref="ChangeRefusedException" />
    public async Task<Guid> AskAsync(ClaimsPrincipal user, IReadOnlyCollection<SoftwareRequest> requests, CancellationToken ct)
    {
        await ChangeRules.CheckAccountAsync(db, options.Value, user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        var ids = requests.Select(r => r.SourceId).ToList();
        var names = await db.Sources.Where(s => s.Kind == SourceKind.Agent && ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var known = requests.Where(r => names.ContainsKey(r.SourceId)).DistinctBy(r => r.SourceId).ToList();
        if (known.Count is 0 or > MaxMachines)
            throw new ChangeRefusedException(known.Count == 0 ? "Choose at least one machine first." : $"Choose at most {MaxMachines} machines at once.");
        var (batch, ways) = (Guid.CreateVersion7(), await WaysAsync(ct));
        var chosen = known.Select(r => DeviceOf(r.SourceId, ways.All)).OfType<Device>().ToList();
        foreach (var request in known)
            try
            {
                await AddAsync(user, request, ways, batch, chosen, ct);
            }
            catch (ChangeRefusedException e)
            {
                var device = DeviceOf(request.SourceId, ways.All);
                var job = new SoftwareJob
                {
                    SourceId = request.SourceId, DeviceId = device?.Id, BatchId = batch, Machine = device?.Name ?? names[request.SourceId], By = user.Identity!.Name!, Action = request.Action,
                    SecurityOnly = request.SecurityOnly, Targets = [.. request.Targets.Take(MaxTargets)],
                };
                End(job, JobState.Cancelled, $"Left out. {e.Message}");
                db.SoftwareJobs.Add(job);
            }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return batch;
    }

    /// <param name="batch">Null for one machine alone. Then a restart that isn't possible refuses all of it, because that is what was asked for.</param>
    /// <param name="chosen">All devices in the batch.</param>
    private async Task<SoftwareJob> AddAsync(ClaimsPrincipal user, SoftwareRequest request, Ways ways, Guid? batch, List<Device> chosen, CancellationToken ct)
    {
        var (sourceId, action, targets, mayRestart) = (request.SourceId, request.Action, request.Targets, request.MayRestart);
        var source = await SourceAsync(sourceId, ct);
        var other = await CheckFreeAsync(user, source, action, ct);
        if (action is WorkAction.Install or WorkAction.Update or WorkAction.Remove)
            await CheckTargetsAsync(sourceId, action, targets, ct);
        Device? device;
        List<string> notes;
        if (batch is null || SoftwareJob.IsPowerOff(action))
        {
            if (SoftwareJob.IsPowerOff(action))
                CheckInside(DeviceOf(sourceId, ways.All), chosen, ways.All, action);
            (device, notes) = About(sourceId, stops: SoftwareJob.IsPowerOff(action) || mayRestart, ways, isShort: action != WorkAction.ShutDown);
            if (action == WorkAction.ShutDown && device is not null)
                notes.Add(await BackOnAsync(device, ct));
            if (action == WorkAction.Check)
                notes = []; // it changes nothing, so nobody is affected
        }
        else
            (mayRestart, device, notes) = AboutUpdate(sourceId, mayRestart, chosen, ways);
        if (other is not null)
            End(other, JobState.Cancelled, "Another preview was asked for.");
        var job = new SoftwareJob
        {
            SourceId = sourceId, DeviceId = device?.Id, BatchId = batch, Machine = device?.Name ?? source.Name, By = user.Identity!.Name!, Action = action, SecurityOnly = request.SecurityOnly, MayRestart = mayRestart,
            Targets = action == WorkAction.UpdateAll || SoftwareJob.IsPowerOff(action) ? [] : [.. targets], Notes = notes,
        };
        db.SoftwareJobs.Add(job);
        return job;
    }

    /// <summary>Whether the machine is there and has nothing else to do.</summary>
    /// <returns>A preview that nobody confirmed, which has to end when another one takes its place.</returns>
    /// <exception cref="ChangeRefusedException" />
    private async Task<SoftwareJob?> CheckFreeAsync(ClaimsPrincipal user, Source source, WorkAction action, CancellationToken ct)
    {
        if (await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.SourceId == source.Id, ct) is not { WorkAskedAt: { } asked } agent || DateTimeOffset.UtcNow - asked > Reachable)
            throw new ChangeRefusedException($"{source.Name} didn't ask for work lately. It may be off.");
        if ((action is WorkAction.ShutDown or WorkAction.Wake && !agent.KnowsPower) || (action == WorkAction.Check && !agent.KnowsCheck))
            throw new ChangeRefusedException($"The agent on {source.Name} is too old for this. Update it first.");
        var other = (await OpenAsync(source.Id, ct)).FirstOrDefault();
        // Somebody walked away from a preview. That must not block the machine.
        if (other is not null && (other.State != JobState.Planned || (other.By != user.Identity!.Name && DateTimeOffset.UtcNow - other.PlannedAt < LookingAt)))
            throw new ChangeRefusedException($"Something else is going on there already: {other.Summary}, by {other.By}.");
        return other;
    }

    /// <summary>Whether this is a device that could be woken. A virtual machine is started by its host instead.</summary>
    public static bool CanBeWoken(Device device) => device is { HostId: null, Status: not DeviceStatus.Retired } && CardsOf(device).Any();

    /// <summary>With an address that was made up by software, it is a phone that hides itself.</summary>
    private static IEnumerable<PhysicalAddress> CardsOf(Device device) =>
        device.Interfaces.Where(i => i is { Kind: InterfaceKind.Physical, Mac: { } mac } && !MacAddress.IsShared(mac) && !MacAddress.IsLocal(mac)).Select(i => i.Mac!).Distinct();

    /// <summary>
    /// Through which machines a device can be woken, the best first. It goes by the networks that agents say they are in: when one is
    /// wrong, the packet goes nowhere.
    /// </summary>
    public async Task<List<WakeWay>> WaysToWakeAsync(Device device, CancellationToken ct)
    {
        if (!CanBeWoken(device))
            return [];
        var since = DateTimeOffset.UtcNow - Reachable;
        var senders = await db.Agents.AsNoTracking().Where(a => a.KnowsPower && a.WorkAskedAt > since && !db.Records.Any(r => r.SourceId == a.SourceId && r.Key == "host" && r.DeviceId == device.Id))
            .Join(db.Sources.Where(s => s.Enabled && s.ChangesEnabled), a => a.SourceId, s => s.Id, (a, s) => new { s.Id, s.Name, a.Networks }).ToListAsync(ct);
        List<WakeWay> ways = [];
        foreach (var mac in CardsOf(device))
        {
            // A bridge has the address of the card below it, and then the IP addresses too.
            var addresses = device.Interfaces.Where(i => mac.Equals(i.Mac)).SelectMany(i => i.Addresses).Select(a => a.Ip).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
            foreach (var sender in senders)
                foreach (var text in sender.Networks)
                    if (IPNetwork.TryParse(text, out var network) && (addresses.Count == 0 || addresses.Exists(network.Contains)))
                        ways.Add(new(sender.Id, sender.Name, new(MacAddress.Format(mac), text), addresses.Count > 0));
        }
        return [.. ways.OrderByDescending(w => w.IsSure).ThenBy(w => w.Sender, StringComparer.CurrentCultureIgnoreCase).ThenBy(w => w.Value, StringComparer.Ordinal)];
    }

    /// <summary>A preview of waking a device. There is nothing to read first, so it can be confirmed right away.</summary>
    /// <param name="way">The <see cref="WakeWay.Value"/> of the one that was chosen.</param>
    /// <exception cref="ChangeRefusedException" />
    public async Task<SoftwareJob> WakeAsync(ClaimsPrincipal user, Guid deviceId, string? way, CancellationToken ct)
    {
        await ChangeRules.CheckAccountAsync(db, options.Value, user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        if (await ToWakeAsync(deviceId, ct) is not { } device || (await WaysToWakeAsync(device, ct)).Find(w => w.Value == way) is not { } chosen)
            throw new ChangeRefusedException("It can't be woken like that now. Choose another way.");
        if (await CheckFreeAsync(user, await SourceAsync(chosen.SourceId, ct), WorkAction.Wake, ct) is { } other)
            End(other, JobState.Cancelled, "Another preview was asked for.");
        var job = new SoftwareJob
        {
            SourceId = chosen.SourceId, DeviceId = device.Id, Machine = chosen.Sender, By = user.Identity!.Name!, Action = WorkAction.Wake, Wake = chosen.Target, State = JobState.Planned, PlannedAt = DateTimeOffset.UtcNow,
            Changes = [new("wake", device.Name, SoftwareForm.SystemUpdate, "off or asleep", "woken")],
        };
        db.SoftwareJobs.Add(job);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return job;
    }

    /// <summary>For the preview of shutting a machine down: how it comes back.</summary>
    private async Task<string> BackOnAsync(Device device, CancellationToken ct) =>
        device.HostId is not null ? "To start it again, use what it runs in."
        : (await WaysToWakeAsync(device, ct)).Find(w => w.IsSure) is { } way ? $"Nexus can try to wake it again through {way.Sender}. That only works when Wake-on-LAN is turned on in {device.Name}, which Nexus can't see."
        : "Nexus has no way to wake it again. Somebody has to turn it on by hand.";

    private Task<Device?> ToWakeAsync(Guid? id, CancellationToken ct) => db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).FirstOrDefaultAsync(d => d.Id == id, ct);

    /// <summary>A machine that goes off would cut off the others that run in it, maybe in the middle of an update.</summary>
    private static void CheckInside(Device? device, List<Device> chosen, TopologyReader.Result all, WorkAction action = WorkAction.Restart)
    {
        if (device is null)
            return;
        var inside = chosen.Where(d => d.Id != device.Id && IsInside(d, device, all)).Select(d => d.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        if (inside.Count > 0)
            throw new ChangeRefusedException($"{string.Join(", ", inside)} {(inside.Count == 1 ? "runs" : "run")} in {device.Name} and {(inside.Count == 1 ? "was" : "were")} chosen too. {(action == WorkAction.ShutDown ? "Shut down" : "Restart")} {device.Name} by itself, when the others are done.");
    }

    private static bool IsInside(Device at, Device host, TopologyReader.Result all)
    {
        for (var i = 0; i < 10 && at.HostId is { } id && all.Devices.GetValueOrDefault(id) is { } next; i++)
            if ((at = next).Id == host.Id)
                return true;
        return false;
    }

    private async Task CheckTargetsAsync(Guid sourceId, WorkAction action, IReadOnlyCollection<WorkTarget> targets, CancellationToken ct)
    {
        if (targets.Count is 0 or > MaxTargets)
            throw new ChangeRefusedException(targets.Count == 0 ? "Choose something first." : $"Choose at most {MaxTargets} at once.");
        // An app from the Store is removed for one user, so that target names both.
        string ItemOf(WorkTarget t) => action == WorkAction.Remove && t.Form == SoftwareForm.StoreApp && SoftwareOwner.Read(t.Id) is var (_, app) ? app : t.Id;
        var ids = targets.Select(ItemOf).ToList();
        var known = await db.Software.AsNoTracking().Where(i => i.SourceId == sourceId && ids.Contains(i.ItemId)).ToListAsync(ct);
        foreach (var target in targets)
        {
            var item = known.Find(i => i.ItemId == ItemOf(target) && i.Form == target.Form);
            if (action == WorkAction.Install && (!ItemId().IsMatch(target.Id) || target.Form is not (SoftwareForm.Package or SoftwareForm.Application)))
                throw new ChangeRefusedException("That is not the name of a package, or an id of winget.");
            if (action == WorkAction.Install && item is not null)
                throw new ChangeRefusedException($"{target.Id} is installed already.");
            if (action == WorkAction.Remove && (target.Form == SoftwareForm.SystemUpdate || (target.Form == SoftwareForm.StoreApp && item?.Owners?.Exists(o => SoftwareOwner.Read(target.Id)?.Sid == o.Sid) != true)))
                throw new ChangeRefusedException($"Nexus can't remove {item?.Name ?? "this"} for this user.");
            if (action is WorkAction.Update or WorkAction.Remove && item is { Form: SoftwareForm.UserApplication, IsManaged: false })
                throw new ChangeRefusedException($"{item.Name} can only be {(action == WorkAction.Remove ? "removed" : "updated")} while {item.User ?? "its user"} is signed in, and when winget knows it.");
            if (action != WorkAction.Install && item is not { IsManaged: true })
                throw new ChangeRefusedException($"The machine can't change {item?.Name ?? target.Id} by itself.");
        }
    }

    /// <summary>A person confirmed the preview. The machine does it when it asks again.</summary>
    /// <exception cref="ChangeRefusedException" />
    public async Task ConfirmAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (await ConfirmAsync(user, [id], ct) is [var (_, why)])
            throw new ChangeRefusedException(why);
    }

    /// <summary>The same for the previews of several machines. One that is refused doesn't stop the others.</summary>
    /// <param name="ids">Exactly those that the person saw.</param>
    /// <returns>Those that were refused.</returns>
    /// <exception cref="ChangeRefusedException" />
    public async Task<List<(string Machine, string Why)>> ConfirmAsync(ClaimsPrincipal user, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await ChangeRules.CheckAccountAsync(db, options.Value, user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        var ways = await WaysAsync(ct);
        List<(string, string)> refused = [];
        foreach (var id in ids.Distinct())
        {
            var job = await db.SoftwareJobs.FirstOrDefaultAsync(j => j.Id == id, ct);
            try
            {
                await ConfirmAsync(user, job, ways, ct);
            }
            catch (ChangeRefusedException e)
            {
                refused.Add((job?.Machine ?? "", e.Message));
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return refused;
    }

    private async Task ConfirmAsync(ClaimsPrincipal user, SoftwareJob? job, Ways ways, CancellationToken ct)
    {
        if (job is not { SourceId: { } sourceId, State: JobState.Planned })
            throw new ChangeRefusedException("This doesn't wait for a confirmation any more.");
        if (job.By != user.Identity!.Name)
            throw new ChangeRefusedException($"{job.By} made this preview. Make your own.");
        if (DateTimeOffset.UtcNow - job.PlannedAt > SoftwareJob.Lifetime)
            throw new ChangeRefusedException("This preview is too old. Make a new one.");
        await SourceAsync(sourceId, ct);
        if (job.Action != WorkAction.Wake)
            About(sourceId, job.StopsMachine, ways);
        else if (await ToWakeAsync(job.DeviceId, ct) is not { } device || !(await WaysToWakeAsync(device, ct)).Exists(w => w.SourceId == sourceId && w.Target == job.Wake))
            throw new ChangeRefusedException("It can't be woken like that any more. Make a new preview.");
        (job.State, job.ConfirmedAt, job.Until) = (JobState.Confirmed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow + SoftwareJob.Lifetime);
        db.Record(user, "software.confirmed", job.Subject, null, new { job.Summary, Changes = job.Changes.Count });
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
        db.Record(user, "software.cancelled", job.Subject, null, new { job.Summary });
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

        if (result is { Restarting: true } or { ShuttingDown: true }) // it is about to go off, so an order would get lost
            return new(null, null);
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == agent.SourceId, ct) is not { Enabled: true, ChangesEnabled: true } source)
            return new(null, null);
        // Before anything else: an update must not start on a machine that is about to lose its power.
        var (off, waits) = await ByBatteryAsync(source, agent, open, now, ct);
        if (off is not null || waits)
            return new(off is null ? null : Order(off, WorkStep.Apply), waits ? 10 : null);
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

    /// <summary>What a machine says while it is at work. Only shown: nothing is decided by it. Saves.</summary>
    /// <param name="lines">Cleaned: they come from the machine.</param>
    /// <returns>False when this is not what the machine is at.</returns>
    public async Task<bool> HearAsync(Guid sourceId, Guid id, IReadOnlyCollection<string> lines, CancellationToken ct)
    {
        if (!await db.SoftwareJobs.AnyAsync(j => j.Id == id && j.SourceId == sourceId && (j.State == JobState.Asked || j.State == JobState.Running), ct))
            return false;
        if (await db.SoftwareLogs.FirstOrDefaultAsync(l => l.JobId == id, ct) is not { } log)
            db.SoftwareLogs.Add(log = new() { JobId = id });
        log.Add(lines);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Why this machine can't be restarted or shut down from here, to say it before somebody asks. Null when it can.</summary>
    public async Task<string?> WhyNoRestartAsync(Guid sourceId, CancellationToken ct)
    {
        try
        {
            About(sourceId, stops: true, await WaysAsync(ct));
            return null;
        }
        catch (ChangeRefusedException e)
        {
            return e.Message;
        }
    }

    private static WorkOrder Order(SoftwareJob job, WorkStep step) => new(job.Id, step, job.Action)
    {
        Targets = job.Targets, SecurityOnly = job.SecurityOnly, MayRestart = job.MayRestart, Expected = step == WorkStep.Apply && job.RuleId is null ? job.Changes : null, Until = job.Until, Wake = job.Wake,
    };

    /// <summary>
    /// Shuts a machine down because the battery of its UPS runs low. Nobody confirms that at the moment itself: an Admin did when they
    /// turned the rule on. Everything else that can stop a shutdown still does. Expects <see cref="NexusLock.Changes"/>.
    /// </summary>
    /// <returns>Waits: others have to go first.</returns>
    private async Task<(SoftwareJob? Started, bool Waits)> ByBatteryAsync(Source source, Agent agent, List<SoftwareJob> open, DateTimeOffset now, CancellationToken ct)
    {
        var since = now - BatteryFresh;
        foreach (var rule in await db.BatteryRules.Where(r => r.ConfirmedAt != null && r.Machines.Contains(source.Id) && db.Sources.Any(s => s.Id == r.SourceId && s.Enabled)).OrderBy(r => r.Id).ToListAsync(ct))
        {
            var said = (await db.Records.AsNoTracking().Where(r => r.SourceId == rule.SourceId && r.DeviceId == rule.DeviceId && r.MissingSince == null && r.LastSeenAt > since).ToListAsync(ct)).Find(r => r.Facts.Ups is not null)?.Facts.Ups;
            if (said is null or { IsLost: true })
                continue; // nobody knows how it is now
            if (!said.IsOnBattery)
            {
                if (said.Power is PowerFrom.Mains or PowerFrom.Bypass)
                    rule.StartedAt = null;
                continue;
            }
            // Once it started it goes on: with less to feed, the battery seems to last longer again.
            if (rule.StartedAt is null && !rule.IsReached(said))
                continue;
            rule.StartedAt ??= now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)); // as precise as the database keeps it
            var jobs = await db.SoftwareJobs.AsNoTracking().Where(j => j.BatteryRuleId == rule.Id && j.WindowStart == rule.StartedAt).ToListAsync(ct);
            // Once in each power cut. Somebody who turns it on again wants it on. Failed means that it certainly did nothing.
            var own = jobs.Where(j => j.SourceId == source.Id).ToList();
            if (!agent.KnowsPower || own.Count >= BatteryTries || own.Exists(j => j.State != JobState.Failed))
                continue;

            var ways = await WaysAsync(ct);
            var ups = ways.All.Devices.GetValueOrDefault(rule.DeviceId)?.Name ?? "UPS";
            var by = $"{rule.ConfirmedBy}, with the rule for the battery of {ups}";
            Device? device;
            List<string> notes;
            try
            {
                (device, notes) = About(source.Id, stops: true, ways, isShort: false);
            }
            catch (ChangeRefusedException e)
            {
                device = DeviceOf(source.Id, ways.All);
                var refused = new SoftwareJob { SourceId = source.Id, DeviceId = device?.Id, Machine = device?.Name ?? source.Name, By = by, Action = WorkAction.ShutDown, BatteryRuleId = rule.Id, WindowStart = rule.StartedAt };
                db.SoftwareJobs.Add(refused);
                Finish(refused, JobState.Cancelled, $"It stays on. {e.Message}");
                continue;
            }
            if (!said.IsBatteryLow && now - rule.StartedAt < WaitForOthers && await HasToWaitAsync(rule, source.Id, device!, jobs, ways.All, now, ct))
            {
                await db.SaveChangesAsync(ct);
                return (null, true);
            }
            foreach (var other in open.Where(j => j.IsOpen))
                End(other, JobState.Cancelled, $"The battery of {ups} ran low, so the machine shuts down.");
            var job = new SoftwareJob
            {
                SourceId = source.Id, DeviceId = device!.Id, Machine = device.Name, By = by, Action = WorkAction.ShutDown, BatteryRuleId = rule.Id, WindowStart = rule.StartedAt, State = JobState.Running, StartedAt = now, Notes = notes,
            };
            db.SoftwareJobs.Add(job);
            await db.SaveChangesAsync(ct);
            return (job, false);
        }
        await db.SaveChangesAsync(ct);
        return (null, false);
    }

    /// <summary>
    /// What runs in a machine goes before it. The machine that reads the UPS goes last, because without it nobody knows how the battery
    /// is, unless it runs in one of the others.
    /// </summary>
    private async Task<bool> HasToWaitAsync(BatteryRule rule, Guid sourceId, Device device, List<SoftwareJob> jobs, TopologyReader.Result all, DateTimeOffset now, CancellationToken ct)
    {
        var since = now - Reachable;
        var others = await db.Agents.AsNoTracking().Where(a => a.SourceId != sourceId && rule.Machines.Contains(a.SourceId) && a.KnowsPower && a.WorkAskedAt > since && db.Sources.Any(s => s.Id == a.SourceId && s.Enabled && s.ChangesEnabled)).Select(a => a.SourceId).ToListAsync(ct);
        return others.Exists(id => DeviceOf(id, all) is { } other && (IsInside(other, device, all) || (sourceId == rule.SourceId && !IsInside(device, other, all)))
            && !jobs.Exists(j => j.SourceId == id && (j.State == JobState.Cancelled || (j.State == JobState.Applied && now - j.EndedAt > GoingOff))));
    }

    /// <summary>A machine with an agent that could shut down with a UPS.</summary>
    /// <param name="Why">Why it wouldn't, as things are now. Null when it would.</param>
    /// <param name="Notes">Who is affected.</param>
    /// <param name="IsBehind">It gets its power from the UPS, as far as the cables were entered.</param>
    public sealed record BatteryMachine(Source Source, Device? Device, string? Why, List<string> Notes, bool IsBehind);

    /// <summary>The preview for the rule of a UPS.</summary>
    public async Task<List<BatteryMachine>> ForBatteryAsync(Device ups, CancellationToken ct)
    {
        var ways = await WaysAsync(ct);
        var behind = ways.Needs.Without(ups).Off.Select(l => l.Device.Id).ToHashSet();
        var agents = await db.Agents.AsNoTracking().Where(a => a.WorkAskedAt != null).Join(db.Sources.AsNoTracking(), a => a.SourceId, s => s.Id, (a, s) => new { Agent = a, Source = s }).ToListAsync(ct);
        return [.. agents.Select(x =>
        {
            var device = DeviceOf(x.Source.Id, ways.All);
            var isBehind = device is not null && behind.Contains(device.Id);
            try
            {
                if (x.Source is not { Enabled: true, ChangesEnabled: true })
                    throw new ChangeRefusedException("Changes are not allowed for this machine. An Admin can allow them on its page under Software.");
                if (!x.Agent.KnowsPower)
                    throw new ChangeRefusedException("Its agent is too old for this. Update it first.");
                return new BatteryMachine(x.Source, device, null, About(x.Source.Id, stops: true, ways, isShort: false).Notes, isBehind);
            }
            catch (ChangeRefusedException e)
            {
                return new BatteryMachine(x.Source, device, e.Message, [], isBehind);
            }
        }).OrderBy(m => m.Source.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The other change without a person at that moment. One confirmed the rule before, and it only brings updates.</summary>
    private async Task<SoftwareJob?> ByRuleAsync(Source source, DateTimeOffset localTime, DateTimeOffset now, CancellationToken ct)
    {
        if ((localTime - now).Duration() > MaxClockError) // it can't say what time it is
            return null;
        foreach (var rule in await db.UpdateRules.AsNoTracking().Where(r => r.ConfirmedAt != null && r.Machines.Contains(source.Id)).OrderBy(r => r.Id).ToListAsync(ct))
        {
            if (rule.WindowAt(localTime) is not { } window || await db.SoftwareJobs.AnyAsync(j => j.SourceId == source.Id && j.RuleId == rule.Id && j.WindowStart == window, ct))
                continue;
            var (mayRestart, device, notes) = AboutUpdate(source.Id, rule.MayRestart, [], await WaysAsync(ct));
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
            else if (job.Action == WorkAction.Check)
                End(job, JobState.Applied, null); // what it found came along as its software
            else if (result.Changes.Count == 0)
                End(job, JobState.Cancelled, $"There is nothing to do. {result.Message}".TrimEnd());
            else
                (job.State, job.PlannedAt, job.Changes, job.Message) = (JobState.Planned, now, result.Changes, result.Message);
            return;
        }
        if (result.Outcome != WorkOutcome.Refused && job.Action != WorkAction.Wake) // what it says about another device doesn't count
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
        db.Audit.Add(AuditEntry.For(job.By, $"software.{state.ToString().ToLowerInvariant()}", job.Subject, null, new { job.Summary, Changes = job.Changes.Take(200).Select(c => $"{c.Name} {c.From ?? "–"} → {c.To ?? "–"}").ToArray(), job.Message, job.Restarted }));
        db.Events.Add(new() { Kind = EventKind.Changed, DeviceId = job.DeviceId, Subject = job.Subject, Text = $"{job.PublicSummary}, by {job.By}: {state.Label().ToLowerInvariant()}" });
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

    private sealed record Ways(TopologyReader.Result All, ProtectedPaths Paths, OutageReader.Result Needs);

    private async Task<Ways> WaysAsync(CancellationToken ct)
    {
        var needs = await outages.ReadAsync(ct);
        return new(needs.Network, await topology.ProtectAsync(needs.Network, ct), needs);
    }

    private static Device? DeviceOf(Guid sourceId, TopologyReader.Result all) =>
        all.Records.Find(r => r.SourceId == sourceId && r.Key == "host")?.DeviceId is { } id ? all.Devices.GetValueOrDefault(id) : null;

    /// <summary>Updates still go on where a restart is not possible. Then somebody has to restart it later.</summary>
    private static (bool MayRestart, Device?, List<string> Notes) AboutUpdate(Guid sourceId, bool mayRestart, List<Device> chosen, Ways ways)
    {
        try
        {
            if (mayRestart)
                CheckInside(DeviceOf(sourceId, ways.All), chosen, ways.All);
            var (device, notes) = About(sourceId, mayRestart, ways);
            return (mayRestart, device, notes);
        }
        catch (ChangeRefusedException e)
        {
            var (device, notes) = About(sourceId, stops: false, ways);
            return (false, device, [.. notes, $"It doesn't restart by itself. {e.Message}"]);
        }
    }

    /// <param name="stops">It may restart, so nothing that Nexus or an Admin needs may be in it.</param>
    /// <param name="isShort">It comes back by itself.</param>
    private static (Device?, List<string> Notes) About(Guid sourceId, bool stops, Ways ways, bool isShort = true)
    {
        var (all, paths, needs) = ways;
        var device = DeviceOf(sourceId, all);
        if (device is null)
            return stops ? throw new ChangeRefusedException("Nexus doesn't know which device this is, so it can't say who needs it. Look in the review list.") : (null, []);
        if (stops)
            return (device, [.. ChangeRules.CheckStop(device, all, paths), .. OutageLines.Stop(device, needs, isShort)]);
        return (device, paths.Devices.TryGetValue(device.Id, out var reason) ? [$"Take care: {device.Name} is protected. {reason} An update can restart services there."]
            : paths.Between.TryGetValue(device.Id, out var way) ? [$"Take care: {device.Name} is {way}. An update can restart services there."] : []);
    }

    /// <summary>A package of Debian, or an id of winget. The machine checks it again, and looks whether it exists.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}\z")]
    private static partial Regex ItemId();
}
