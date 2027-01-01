using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Notifications;

namespace Sockless.Nexus.Features.Alerts;

/// <summary>
/// Sends one message when a problem has lasted long enough, and one when it is solved. It also notes since when it hears nothing from
/// an agent, from which Nexus learns which machines come and go.
/// </summary>
public sealed class WatchForProblems(IServiceScopeFactory scopes, DatabaseStartup database, ILogger<WatchForProblems> logger) : BackgroundService
{
    /// <summary>A problem that comes and goes is one problem. It is solved when it stayed away this long.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);

    private const int MaxLines = 20;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>Why the last message didn't reach someone, or null.</summary>
    public string? DeliveryProblem { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await database.Ready.WaitAsync(ct);
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(ct)) // not at once, because everything may still be starting
        {
            try
            {
                await CheckAsync(DateTimeOffset.UtcNow, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Looking for problems failed; trying again in a minute");
            }
        }
    }

    public async Task CheckAsync(DateTimeOffset now, CancellationToken ct)
    {
        await NoteSilenceAsync(now, ct);
        await using var looking = scopes.CreateAsyncScope();
        var finder = looking.ServiceProvider.GetRequiredService<FindProblems>();
        var problems = await finder.LookAsync(now, ct);

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        var settings = await db.AlertSettings.AsNoTracking().SingleOrDefaultAsync(ct) ?? new();
        var known = await db.Alerts.ToDictionaryAsync(a => a.Key, ct);

        List<Alert> started = [], solved = [];
        foreach (var problem in problems)
        {
            if (!known.Remove(problem.Key, out var alert))
                db.Alerts.Add(alert = new() { Key = problem.Key, Kind = problem.Kind, SubjectId = problem.SubjectId, Title = problem.Title, FirstSeen = now, Stage = problem.Stage });
            if (problem.Stage > alert.Stage)
                alert.AnnouncedAt = null;
            (alert.Title, alert.Message, alert.Stage, alert.LastSeen) = (problem.Title, problem.Message.Trim(), problem.Stage, now);
            if (alert.OpenedAt is null && now - alert.FirstSeen >= problem.Patience)
            {
                alert.OpenedAt = now;
                Remember(EventKind.Problem, alert);
            }
            if (alert is { OpenedAt: not null, AnnouncedAt: null } && !settings.Muted.Contains(alert.Kind))
                started.Add(alert);
        }

        foreach (var alert in known.Values) // what is left wasn't found this time
            if (alert.OpenedAt is null || !await finder.IsSolvedAsync(alert, now, ct))
                db.Alerts.Remove(alert);
            else if (now - alert.LastSeen < Quiet)
                continue;
            else if (settings.HasReceiver && alert.AnnouncedAt is not null && !settings.Muted.Contains(alert.Kind))
                solved.Add(alert);
            else
                Close(alert);

        await db.SaveChangesAsync(ct);
        var old = now - HistoryEvent.Kept;
        await db.Events.Where(e => e.At < old).ExecuteDeleteAsync(ct);

        if (!settings.HasReceiver)
            DeliveryProblem = null;
        if (!settings.HasReceiver || started.Count + solved.Count == 0)
            return;

        var (title, text) = Write(started, solved);
        var delivery = await scope.ServiceProvider.GetRequiredService<Notifier>().SendAsync(settings, title, text, ct);
        DeliveryProblem = delivery.Problems.Count == 0 ? null : string.Join(" ", delivery.Problems);
        if (!delivery.Arrived)
            return; // the same again in a minute

        started.ForEach(a => a.AnnouncedAt = now);
        solved.ForEach(Close);
        await db.SaveChangesAsync(ct);

        void Close(Alert alert)
        {
            Remember(EventKind.Solved, alert);
            db.Alerts.Remove(alert);
        }

        // Devices that come and go, and changes, are in the history already.
        void Remember(EventKind kind, Alert alert)
        {
            if (alert.Kind is AlertKind.Source or AlertKind.Agent or AlertKind.Identity or AlertKind.AddressConflict or AlertKind.Storage or AlertKind.HomeAssistant or AlertKind.HomeAssistantUpdate or AlertKind.ZigbeeOffline or AlertKind.ZigbeeBattery or AlertKind.Ups or AlertKind.BackupServer or AlertKind.OldBackup or AlertKind.DeviceUpdate)
                db.Events.Add(new() { At = now, Kind = kind, DeviceId = null, Subject = "", Text = kind == EventKind.Solved ? $"Solved: {alert.Title}" : alert.Title });
        }
    }

    /// <summary>For every silence, also one that gives no alert: otherwise a machine that is known to come and go would be forgotten.</summary>
    private async Task NoteSilenceAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        foreach (var x in await db.Agents.AsNoTracking().Where(a => a.SilenceSeenAt == null).Join(db.Sources.AsNoTracking(), a => a.SourceId, s => s.Id, (a, s) => new { Agent = a, Source = s }).ToListAsync(ct))
            if (x.Agent.IsSilent(x.Source, now)) // unless it reports at this very moment
                await db.Agents.Where(a => a.SourceId == x.Source.Id && a.LastContactAt == x.Agent.LastContactAt).ExecuteUpdateAsync(a => a.SetProperty(y => y.SilenceSeenAt, now), ct);
    }

    public static (string Title, string Text) Write(List<Alert> started, List<Alert> solved)
    {
        var title = (started, solved) switch
        {
            ([var one], []) => one.Title,
            ([], [var one]) => $"Solved: {one.Title}",
            ([], _) => $"{solved.Count} problems are solved",
            _ when started.All(a => a.Kind is AlertKind.NewDevice or AlertKind.NewPrivateDevice) => $"{started.Count} new device{(started.Count == 1 ? "" : "s")}",
            ([var one], _) => one.Title,
            _ => $"{started.Count} problems",
        };
        var lines = started.Select(a => $"{a.Title}. {a.Message}".TrimEnd()).Concat(solved.Select(a => $"Solved: {a.Title}.")).ToList();
        if (lines.Count > MaxLines)
            lines = [.. lines.Take(MaxLines), $"And {lines.Count - MaxLines} more. Nexus shows all of them."];
        return ($"Sockless Nexus: {title}", string.Join("\n\n", lines));
    }
}
