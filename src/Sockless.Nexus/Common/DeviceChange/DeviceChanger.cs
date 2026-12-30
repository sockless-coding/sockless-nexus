using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>
/// The only way in which Nexus changes a device: check, preview, confirm, read again, apply, verify, record. When it can't tell what
/// happened, it says so, and reads again later. It never repeats a change by itself. Lights and plugs on which nothing depends are
/// the exception: a press of a button is enough for those. See <see cref="SwitchAsync"/>.
/// </summary>
public sealed class DeviceChanger(IServiceScopeFactory scopes, DatabaseStartup database, IEnumerable<IChanger> changers, SecretVault vault, CollectionRunner collections, IOptions<NexusOptions> options, ILogger<DeviceChanger> logger) : BackgroundService
{
    /// <summary>Shorter than the time after which a switch takes an unconfirmed change back.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan ReadLimit = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, Task> _running = [];

    public IChanger? For(SourceKind kind) => changers.SingleOrDefault(c => c.Kind == kind);

    /// <summary>The sources through which this could be changed, whether or not that is turned on.</summary>
    public IEnumerable<Source> Able(IEnumerable<Source> sources, ChangeRequest request) => sources.Where(s => s is { Enabled: true, ChangesEnabled: true } && For(s.Kind)?.Can(request) == true);

    /// <summary>Through which source a device can be changed like this, and what that source calls it.</summary>
    public (Source Source, string Key)? Find(IEnumerable<Source> sources, IEnumerable<SourceRecord> records, Guid device, Func<string, ChangeRequest> request)
    {
        var all = sources.ToDictionary(s => s.Id);
        foreach (var record in records.Where(r => r.DeviceId == device && r is { MissingSince: null, Facts.IsWhole: true }))
            if (all.GetValueOrDefault(record.SourceId) is { } source && Able([source], request(record.Key)).Any())
                return (source, record.Key);
        return null;
    }

    /// <summary>Steps 2 and 3: checks it, reads the live state and stores a preview. Nothing is changed yet.</summary>
    /// <param name="port">For the change of a port: which one of the device.</param>
    /// <exception cref="ChangeRefusedException" />
    /// <exception cref="SourceException">The live state can't be read.</exception>
    public async Task<Change> ProposeAsync(ClaimsPrincipal user, Guid sourceId, Guid deviceId, ChangeRequest request, Guid? undoOf, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        var (source, changer, device, affected) = await CheckAsync(scope.ServiceProvider, user, sourceId, deviceId, request, undoOf is not null, ct);
        affected.AddRange(OutageLines.For(request, device, source, await scope.ServiceProvider.GetRequiredService<OutageReader>().ReadAsync(ct)));
        var plan = await ReadAsync(changer, source, request, ct);
        if (plan.IsDone)
            throw new ChangeRefusedException("It is like that already. There is nothing to change.");
        var change = new Change
        {
            Request = request, Undo = plan.Undo, Summary = request.Describe(device), By = user.Identity!.Name!, SourceId = sourceId, DeviceId = deviceId, DeviceName = device.Name,
            Values = plan.Values, Notes = plan.Notes, Affected = affected, UndoOf = undoOf,
        };
        var old = DateTimeOffset.UtcNow.AddDays(-1);
        await db.Changes.Where(c => c.Outcome == ChangeOutcome.Proposed && c.ProposedAt < old).ExecuteDeleteAsync(ct);
        db.Changes.Add(change);
        await db.SaveChangesAsync(ct);
        return change;
    }

    /// <summary>Step 4: a person confirmed it. The rest goes on even when their browser is gone.</summary>
    /// <returns>When it is finished. Waiting for it is up to the caller.</returns>
    /// <exception cref="ChangeRefusedException" />
    public async Task<Task> ConfirmAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        if (await db.Changes.FirstOrDefaultAsync(c => c.Id == id, ct) is not { Outcome: ChangeOutcome.Proposed, SourceId: { } sourceId, DeviceId: { } deviceId } change)
            throw new ChangeRefusedException("This was already confirmed.");
        if (change.By != user.Identity!.Name)
            throw new ChangeRefusedException($"{change.By} made this preview. Make your own.");
        // Lamps of one Home Assistant have nothing to do with each other.
        var isSwitch = change.Request is SwitchPower;
        var open = await db.Changes.Where(c => c.SourceId == sourceId && (!isSwitch || c.DeviceId == deviceId) && (c.Outcome == ChangeOutcome.Running || c.Outcome == ChangeOutcome.Unknown)).ToListAsync(ct);
        if (open.Find(c => c.Outcome == ChangeOutcome.Running || !c.Request.IsAction) is { } other)
            throw new ChangeRefusedException(other.Outcome == ChangeOutcome.Running ? "Another change to the same system is being made. Wait for it." : $"What became of an earlier change is not known yet: {other.Summary}. Nexus reads it again as soon as it can.");
        var (source, changer, _, _) = await CheckAsync(scope.ServiceProvider, user, sourceId, deviceId, change.Request, change.UndoOf is not null, ct);

        (change.Outcome, change.StartedAt) = (ChangeOutcome.Running, DateTimeOffset.UtcNow);
        db.Record(user, "change.confirmed", change.DeviceName, null, new { change.Summary });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var start = new TaskCompletionSource();
        var task = _running[id] = FinishAsync(start.Task, change, source, changer);
        start.SetResult();
        return task;
    }

    /// <summary>
    /// Turns a light or plug on or off, without a preview: a person pressed the button for just that. Everything after it is the same,
    /// and it is recorded like any other change. Never call this from a schedule or a collector.
    /// </summary>
    /// <returns>The change, and when it is finished. Null when it is like that already.</returns>
    /// <exception cref="ChangeRefusedException">Also when it needs a preview, see <see cref="ChangeRules.NeedsConfirmation"/>.</exception>
    /// <exception cref="SourceException">The live state can't be read.</exception>
    public async Task<(Guid Id, Task Finished)?> SwitchAsync(ClaimsPrincipal user, Guid linkId, bool on, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        var name = user.Identity!.Name;
        if (!user.Can(Capabilities.SwitchDevices) || !await db.Users.AnyAsync(u => u.UserName == name, ct))
            throw new ChangeRefusedException("You may not switch devices.");
        if (await db.SwitchLinks.AsNoTracking().FirstOrDefaultAsync(l => l.Id == linkId, ct) is not { } link)
            throw new ChangeRefusedException("This can't be switched from here any more.");
        var request = link.To(on);
        var (source, changer, device) = await FindSwitchAsync(db, link.SourceId, link.DeviceId, request, ct);
        if (ChangeRules.NeedsConfirmation(link, await scope.ServiceProvider.GetRequiredService<OutageReader>().ReadAsync(ct)))
            throw new ChangeRefusedException($"Something depends on {device.Name}, so an Admin has to confirm this.");
        var plan = await ReadAsync(changer, source, request, ct);
        if (plan.IsDone)
            return null;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Changes, ct);
        if (await db.Changes.AnyAsync(c => c.DeviceId == device.Id && c.Outcome == ChangeOutcome.Running, ct))
            throw new ChangeRefusedException($"{device.Name} is being switched already.");
        var change = new Change
        {
            Request = request, Undo = plan.Undo, Summary = request.Describe(device), By = name!, SourceId = source.Id, DeviceId = device.Id, DeviceName = device.Name,
            Values = plan.Values, Notes = plan.Notes, Affected = [$"{device.Name}."], Outcome = ChangeOutcome.Running, StartedAt = DateTimeOffset.UtcNow,
        };
        db.Changes.Add(change);
        db.Record(user, "change.switched", change.DeviceName, null, new { change.Summary });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var start = new TaskCompletionSource();
        var task = _running[change.Id] = FinishAsync(start.Task, change, source, changer);
        start.SetResult();
        return (change.Id, task);
    }

    /// <summary>What has to be right for every way to switch something.</summary>
    private async Task<(Source, IChanger, Device)> FindSwitchAsync(NexusDbContext db, Guid sourceId, Guid deviceId, SwitchPower request, CancellationToken ct)
    {
        if (!await db.SwitchLinks.AnyAsync(l => l.SourceId == sourceId && l.DeviceId == deviceId && l.Entity == request.Entity && l.HomeDevice == request.HomeDevice, ct)
            || await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct) is not { } source || For(source.Kind) is not { } changer || !changer.Can(request))
            throw new ChangeRefusedException("This can't be switched from here any more.");
        if (source is not { Enabled: true, ChangesEnabled: true })
            throw new ChangeRefusedException($"Changes are not turned on for {source.Name}.");
        // Home Assistant can switch ports of a network switch too. Those have rules of their own.
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == deviceId, ct) is not { Status: not DeviceStatus.Retired, IsSmartHome: true } device)
            throw new ChangeRefusedException("Only what belongs to the smart home can be switched like this.");
        return (source, changer, device);
    }

    private async Task<(Source, IChanger, Device, List<string> Affected)> CheckAsync(IServiceProvider services, ClaimsPrincipal user, Guid sourceId, Guid deviceId, ChangeRequest request, bool isUndo, CancellationToken ct)
    {
        var db = services.GetRequiredService<NexusDbContext>();
        await ChangeRules.CheckAccountAsync(db, options.Value, user, ct);
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct) is not { } source || For(source.Kind) is not { } changer || !changer.Can(request))
            throw new ChangeRefusedException("Nexus can't change this here.");
        if (source is not { Enabled: true, ChangesEnabled: true })
            throw new ChangeRefusedException($"Changes are not turned on for {source.Name}.");

        var reader = services.GetRequiredService<TopologyReader>();
        var all = await reader.ReadAsync(ct);
        if (!all.Devices.TryGetValue(deviceId, out var device))
            throw new ChangeRefusedException("This device is gone.");
        if (request.Key is { } key && !all.Records.Exists(r => r.SourceId == sourceId && r.Key == key && r.DeviceId == deviceId && r.MissingSince is null))
            throw new ChangeRefusedException($"{source.Name} doesn't list {device.Name} any more.");
        var paths = await reader.ProtectAsync(all, ct);
        if (request is SwitchPower change)
        {
            await FindSwitchAsync(db, sourceId, deviceId, change, ct);
            return (source, changer, device, ChangeRules.CheckSwitch(change, device, await services.GetRequiredService<OutageReader>().ReadAsync(ct), paths));
        }
        var last = await db.Runs.AsNoTracking().Where(r => r.SourceId == sourceId).OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
        return (source, changer, device, ChangeRules.Check(request, device, source, last, all, paths, isUndo, DateTimeOffset.UtcNow));
    }

    private async Task<ChangePlan> ReadAsync(IChanger changer, Source source, ChangeRequest request, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ReadLimit);
        try
        {
            return await changer.PlanAsync(Connection(source), request, limit.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new SourceException("It did not answer within a minute.", e);
        }
        catch (Exception e) when (e is not (SourceException or OperationCanceledException))
        {
            logger.LogError(e, "Reading the state before or after a change failed");
            throw new SourceException("Its answer could not be understood. The details are in the log of Nexus.", e);
        }
    }

    private SourceConnection Connection(Source source) => new(source.Address, vault.Reveal(source.Fields), source.Pin);

    private async Task FinishAsync(Task start, Change change, Source source, IChanger changer)
    {
        await start;
        try
        {
            var (outcome, message) = await MakeAsync(change, source, changer);
            await RecordAsync(change.Id, outcome, message, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e, "The outcome of a change could not be saved"); // it stays Running, which counts as unknown at the next start
        }
        finally
        {
            _running.TryRemove(change.Id, out _);
        }
    }

    /// <summary>Steps 5 to 7.</summary>
    private async Task<(ChangeOutcome, string?)> MakeAsync(Change change, Source source, IChanger changer)
    {
        using var limit = new CancellationTokenSource(Limit);
        IAppliedChange applied;
        try
        {
            var plan = await ReadAsync(changer, source, change.Request, limit.Token);
            if (!plan.IsSameAs(change.Values))
                return (ChangeOutcome.Failed, "The settings on the device are no longer what the preview showed. Nothing was changed. Make a new preview.");
            try
            {
                applied = await changer.ApplyAsync(Connection(source), change.Request, plan, limit.Token);
            }
            catch (Exception e) when (e is not ChangeRefusedException)
            {
                Log(e, "Making a change failed");
                return (ChangeOutcome.Unknown, change.Request.IsAction ? $"Contact was lost while asking for it. {Explain(e)}" : $"Contact was lost while the change was being made. {Explain(e)}");
            }
        }
        catch (Exception e)
        {
            Log(e, "A change could not be started");
            return (ChangeOutcome.Failed, $"Nothing was changed. {Explain(e)}");
        }

        await using (applied)
        {
            if (change.Request.IsAction)
                return (ChangeOutcome.Applied, null);
            var problem = applied.Problem;
            if (problem is null)
                try
                {
                    if ((await ReadAsync(changer, source, change.Request, limit.Token)).IsDone)
                    {
                        try
                        {
                            await applied.KeepAsync(limit.Token);
                            return (ChangeOutcome.Applied, null);
                        }
                        catch (Exception e)
                        {
                            Log(e, "A change could not be made permanent");
                            return (ChangeOutcome.Unknown, $"The change was made, but the last step failed. {Explain(e)}");
                        }
                    }
                    problem = "The device accepted the change, but reading it back showed something else.";
                }
                catch (Exception e)
                {
                    Log(e, "A change could not be read back");
                    problem = $"The change could not be read back. {Explain(e)}";
                }

            try
            {
                await applied.UndoAsync(limit.Token);
                if ((await ReadAsync(changer, source, change.Request, limit.Token)).IsSameAs(change.Values))
                    return (ChangeOutcome.Undone, problem + " The old settings are back.");
                return (ChangeOutcome.Unknown, problem + " Undoing it did not bring back the old settings. Look at the device yourself.");
            }
            catch (Exception e)
            {
                Log(e, "A change could not be undone");
                return (ChangeOutcome.Unknown, $"{problem} Undoing it failed too. {Explain(e)}");
            }
        }

        void Log(Exception e, string what)
        {
            if (e is not (SourceException or OperationCanceledException))
                logger.LogError(e, "{What}", what);
        }
    }

    private static string Explain(Exception e) => e switch
    {
        SourceException => e.Message,
        OperationCanceledException => "It took too long.",
        _ => "The details are in the log of Nexus.",
    };

    /// <summary>Step 8.</summary>
    private async Task RecordAsync(Guid id, ChangeOutcome outcome, string? message, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        if (await db.Changes.FirstOrDefaultAsync(c => c.Id == id, ct) is not { } change)
            return;
        (change.Outcome, change.Message, change.EndedAt) = (outcome, message, DateTimeOffset.UtcNow);
        db.Audit.Add(AuditEntry.For(change.By, $"change.{outcome.ToString().ToLowerInvariant()}", change.DeviceName, change.Values.ToDictionary(v => v.What, v => v.Now),
            new { change.Summary, Values = change.Values.ToDictionary(v => v.What, v => v.After), change.Message }));
        db.Events.Add(new() { Kind = EventKind.Changed, DeviceId = change.DeviceId, Subject = change.DeviceName, Text = $"{change.Summary}, by {change.By}: {outcome.Label().ToLowerInvariant()}" });
        if (outcome != ChangeOutcome.Unknown && change.Request is not SwitchPower && change.SourceId is { } sourceId && await db.Sources.FirstOrDefaultAsync(s => s.Id == sourceId, ct) is { } source)
            source.NextRunAt = DateTimeOffset.UtcNow; // so that the inventory shows it
        await db.SaveChangesAsync(ct);
        collections.Wake();
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await database.Ready.WaitAsync(ct);
        await FollowAsync(ChangeOutcome.Running, ct);
        while (!ct.IsCancellationRequested)
        {
            await FollowAsync(ChangeOutcome.Unknown, ct);
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    /// <summary>Finds out what became of changes with which contact was lost. This only reads.</summary>
    public async Task FollowAsync(ChangeOutcome outcome, CancellationToken ct, DateTimeOffset? at = null)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            foreach (var change in await db.Changes.AsNoTracking().Where(c => c.Outcome == outcome).ToListAsync(ct))
            {
                if (_running.ContainsKey(change.Id) || (outcome == ChangeOutcome.Unknown && change.Request.IsAction)) // an action leaves nothing to read
                    continue;
                if (outcome == ChangeOutcome.Running)
                    await RecordAsync(change.Id, ChangeOutcome.Unknown, "Nexus was stopped while the change was being made.", ct);
                else if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == change.SourceId, ct) is { } source && For(source.Kind) is { } changer && (at ?? DateTimeOffset.UtcNow) > change.EndedAt + changer.Settles)
                    await ResolveAsync(change, source, changer, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Following up on changes failed");
        }
    }

    private async Task ResolveAsync(Change change, Source source, IChanger changer, CancellationToken ct)
    {
        ChangePlan plan;
        try
        {
            plan = await ReadAsync(changer, source, change.Request, ct);
        }
        catch (SourceException)
        {
            return; // still out of reach, or not ready
        }
        var (outcome, message) = plan.IsDone ? (ChangeOutcome.Applied, "Read again later: the change is in place.")
            : plan.IsSameAs(change.Values) ? (ChangeOutcome.Undone, "Read again later: the old settings are in place.")
            : (ChangeOutcome.Failed, "Read again later: the settings are neither the old nor the new ones. Look at the device yourself.");
        await RecordAsync(change.Id, outcome, message, ct);
    }

    /// <summary>A change that is being made gets the chance to finish before Nexus stops.</summary>
    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        await Task.WhenAny(Task.WhenAll(_running.Values), Task.Delay(Timeout.Infinite, ct));
    }
}
